using System.Diagnostics.CodeAnalysis;
using System.Security.Cryptography;
using System.Text.Json;
using Tablier.Contract;
using Tablier.Engine.Execution.Contracts;
using Tablier.Engine.Execution.Envelopes;
using Tablier.Engine.History;
using Tablier.Games.State;

namespace Tablier.Engine.Execution;

internal sealed partial class GameGameplay<TConfiguration, TState, TView>(
    GameRules<TConfiguration, TState, TView> rules,
    IGameHistory<TState> history,
    GameMutationGate mutationGate,
    GameEnvelopeCoordinator<TConfiguration, TState, TView> envelopes,
    MemberViewProjection<TState, TView> projection,
    ILogger<GameGameplay<TConfiguration, TState, TView>> logger
)
    where TState : ISchemaVersioned
{
    private readonly JsonSerializerOptions _configurationOptions = JsonSerializerOptions.Default;

    public Task<MemberSnapshot?> GetSnapshot(
        GameConnection connection,
        KnownState? knownState,
        CancellationToken ct = default
    ) =>
        mutationGate.RunIfAdmitted(
            connection,
            () => GetSnapshotCore(connection.GameId, connection.UserId, knownState, ct),
            refusal: null,
            ct
        );

    public Task<int> Execute(
        GameConnection connection,
        string action,
        KnownState knownState,
        CancellationToken ct = default
    ) =>
        mutationGate.RunIfAdmitted(
            connection,
            () => ExecuteCore(connection.GameId, connection.UserId, action, knownState, ct),
            refusal: IGameEngine.ActionRejected,
            ct
        );

    public async Task Begin(Guid gameId, JsonElement configuration, string owner, CancellationToken ct = default)
    {
        if (!TryRead(configuration, out var read))
        {
            LogBeginRefusedUnreadableConfiguration(logger, gameId);
            throw new ArgumentException("Configuration is not readable.", nameof(configuration));
        }

        var seed = BitConverter.ToUInt64(RandomNumberGenerator.GetBytes(sizeof(ulong)));
        var initial = rules.Configurator.InitializeGame(read, [owner], seed);

        await history.Begin(gameId, initial, ct);
    }

    public async Task<GameEnvelope<TState>?> AdvanceNonPlayerSteps(
        Guid gameId,
        GameEnvelope<TState> envelope,
        CancellationToken ct = default
    )
    {
        try
        {
            return await AdvanceNonPlayerStepsCore(gameId, envelope, ct);
        }
        catch (Exception error)
        {
            envelopes.Invalidate(gameId);
            LogAdvanceFailed(logger, gameId, envelope.Engine.GameVersion, error);
            await envelopes.RequestReset(gameId);
            return null;
        }
    }

    public bool TryRead(JsonElement configuration, [NotNullWhen(true)] out TConfiguration? value)
    {
        try
        {
            value = configuration.Deserialize<TConfiguration>(_configurationOptions);
            return value is not null;
        }
        catch (JsonException)
        {
            value = default;
            return false;
        }
    }

    private async Task<MemberSnapshot?> GetSnapshotCore(
        Guid gameId,
        string member,
        KnownState? knownState,
        CancellationToken ct
    )
    {
        var envelope = await envelopes.Load(gameId, knownState, ct);
        if (!rules.Processor.GetMembers(envelope.Game).Contains(member))
        {
            LogStateRefusedNotAMember(logger, gameId, member);
            return null;
        }
        try
        {
            envelope = await AdvanceNonPlayerStepsCore(gameId, envelope, ct)
                ?? throw new InvalidOperationException("Automatic advancement conflicted while serving a snapshot.");
        }
        catch (Exception error)
        {
            envelopes.Invalidate(gameId);
            LogAdvanceFailed(logger, gameId, envelope.Engine.GameVersion, error);
            await envelopes.RequestReset(gameId);
            throw;
        }
        var snapshot = projection.ProjectSnapshot(envelope, member);
        LogStateServed(logger, gameId, member, envelope.Engine.GameVersion, snapshot.Actions.Count);
        return snapshot;
    }

    private async Task<int> ExecuteCore(
        Guid gameId,
        string member,
        string action,
        KnownState? knownState,
        CancellationToken ct
    )
    {
        var envelope = await envelopes.Load(gameId, knownState, ct);
        if (!IsActionValid(envelope.Game, member, action))
        {
            LogActionRejectedNotOffered(logger, gameId, member, action);
            return IGameEngine.ActionRejected;
        }

        var result = rules.Processor.Execute(envelope.Game, member, action);
        var choice = new PlayerChoice(member, action);
        var next = await AppendAndPublish(gameId, envelope, result, choice, ct);
        if (next is null)
            return IGameEngine.ActionRejected;
        await AdvanceNonPlayerSteps(gameId, next, CancellationToken.None);
        return next.Engine.GameVersion;
    }

    private bool IsActionValid(TState state, string member, string action) =>
        rules.Processor.GetMembersActions(state).TryGetValue(member, out var offered) && offered.Contains(action);

    private bool HoldsActions(TState state) =>
        rules.Processor.GetMembersActions(state).Values.Any(actions => actions.Count > 0);

    private async Task<GameEnvelope<TState>?> AdvanceNonPlayerStepsCore(
        Guid gameId,
        GameEnvelope<TState> envelope,
        CancellationToken ct
    )
    {
        var current = envelope;
        while (!HoldsActions(current.Game))
        {
            var step = rules.Processor.Advance(current.Game);
            var next = await AppendAndPublish(gameId, current, step, choice: null, ct);
            if (next is null)
                return null;
            current = next;
        }
        return current;
    }

    private async Task<GameEnvelope<TState>?> AppendAndPublish(
        Guid gameId,
        GameEnvelope<TState> envelope,
        StepResult<TState> step,
        PlayerChoice? choice,
        CancellationToken ct
    )
    {
        StoredState<TState>? committed;
        try
        {
            committed = await history.Append(gameId, envelope.Engine.GameVersion, envelope.Game, step, choice, ct);
        }
        catch (Exception error) when (choice is not null)
        {
            envelopes.Invalidate(gameId);
            LogAppendOutcomeUnknown(logger, gameId, choice.Value.Member, error);
            throw;
        }

        if (committed is null)
        {
            if (choice is null)
                LogAdvanceConflict(logger, gameId, envelope.Engine.GameVersion);
            else
                LogAppendConflict(logger, gameId, envelope.Engine.GameVersion);
            envelopes.Invalidate(gameId);
            await envelopes.RequestReset(gameId);
            return null;
        }

        if (choice is null)
            LogAdvanced(logger, gameId, committed.Version);
        else
            LogStepCommitted(logger, gameId, choice.Value.Member, committed.Version);
        return await envelopes.SaveAndPublish(gameId, envelope, envelope.ApplyStep(step, choice, committed.Version));
    }

    [LoggerMessage(LogLevel.Information, "Begin refused for game {GameId}: configuration is not readable")]
    private static partial void LogBeginRefusedUnreadableConfiguration(ILogger logger, Guid gameId);

    [LoggerMessage(LogLevel.Information, "State of game {GameId} was not served to user {UserId}: they are not in it")]
    private static partial void LogStateRefusedNotAMember(ILogger logger, Guid gameId, string userId);

    [LoggerMessage(
        LogLevel.Debug,
        "Version {Version} of game {GameId} was served to user {UserId} with {ActionCount} actions"
    )]
    private static partial void LogStateServed(
        ILogger logger,
        Guid gameId,
        string userId,
        int version,
        int actionCount
    );

    [LoggerMessage(LogLevel.Information, "User {UserId} action {Action} was rejected in game {GameId}: not offered")]
    private static partial void LogActionRejectedNotOffered(ILogger logger, Guid gameId, string userId, string action);

    [LoggerMessage(LogLevel.Debug, "Append after version {Version} of game {GameId} conflicted")]
    private static partial void LogAppendConflict(ILogger logger, Guid gameId, int version);

    [LoggerMessage(LogLevel.Warning, "Append outcome is unknown for user {UserId} in game {GameId}")]
    private static partial void LogAppendOutcomeUnknown(ILogger logger, Guid gameId, string userId, Exception error);

    [LoggerMessage(LogLevel.Information, "User {UserId} committed version {Version} of game {GameId}")]
    private static partial void LogStepCommitted(ILogger logger, Guid gameId, string userId, int version);

    [LoggerMessage(LogLevel.Information, "Game {GameId} advanced to version {Version}")]
    private static partial void LogAdvanced(ILogger logger, Guid gameId, int version);

    [LoggerMessage(LogLevel.Debug, "Game {GameId} advance after version {Version} was refused; another writer won")]
    private static partial void LogAdvanceConflict(ILogger logger, Guid gameId, int version);

    [LoggerMessage(LogLevel.Warning, "Automatic step after version {Version} failed for game {GameId}")]
    private static partial void LogAdvanceFailed(ILogger logger, Guid gameId, int version, Exception error);
}
