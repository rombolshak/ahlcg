using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.SignalR;
using Tablier.Contract;
using Tablier.Engine.Execution.Contracts;
using Tablier.Engine.History;
using Tablier.Games;
using Tablier.Games.Sessions;
using Tablier.Games.State;

namespace Tablier.Engine.Execution;

internal sealed partial class GameGameplay<TConfiguration, TState, TView>(
    GameRules<TConfiguration, TState, TView> rules,
    IGameHistory<TState> history,
    GameMutationGate mutationGate,
    IHubContext<GameHub, IGameClient> hub,
    GameSessions sessions,
    GameEnvelopes<TConfiguration, TState, TView> envelopes,
    ILogger logger
)
    where TState : ISchemaVersioned
{
    public Task<MemberSnapshot?> GetSnapshot(
        GameConnection connection,
        KnownState? knownState,
        CancellationToken ct = default
    ) =>
        RunIfAdmitted(
            connection,
            () => GetSnapshotCore(connection.GameId, connection.UserId, knownState, ct),
            refusal: null,
            ct
        );

    public Task<bool> Execute(
        GameConnection connection,
        string action,
        KnownState knownState,
        CancellationToken ct = default
    ) =>
        RunIfAdmitted(
            connection,
            async () =>
            {
                return await ExecuteCore(connection.GameId, connection.UserId, action, knownState, ct) is not null;
            },
            refusal: false,
            ct
        );

    internal Task<T> RunIfAdmitted<T>(
        GameConnection connection,
        Func<Task<T>> operation,
        T refusal,
        CancellationToken ct = default
    ) =>
        mutationGate.Run(
            connection.GameId,
            async () =>
            {
                if (sessions.IsAdmitted(connection))
                    return await operation();
                LogCommandRefusedNotAdmitted(logger, connection.GameId, connection.UserId);
                return refusal;
            },
            ct
        );

    internal async Task Begin(Guid gameId, JsonElement configuration, string owner, CancellationToken ct = default)
    {
        var read = TryRead(configuration);
        if (read is null)
        {
            LogBeginRefusedUnreadableConfiguration(logger, gameId);
            throw new ArgumentException("Configuration is not readable.", nameof(configuration));
        }

        var seed = BitConverter.ToUInt64(RandomNumberGenerator.GetBytes(sizeof(ulong)));
        var initial = rules.Configurator.InitializeGame(read, [owner], seed);

        await history.Begin(gameId, initial, ct);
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
        var view = envelopes.ProjectView(envelope.Game, member);
        var engine = GameEnvelopes<TConfiguration, TState, TView>.ProjectEngineView(envelope.Engine);
        var actions = envelopes.ComputeActionPatches(envelope.Game, member, view);
        LogStateServed(logger, gameId, member, envelope.Engine.GameVersion, actions.Count);
        return new MemberSnapshot(new MemberEnvelope(envelope.SyncId, envelope.Version, engine, view), actions);
    }

    private async Task<int?> ExecuteCore(
        Guid gameId,
        string member,
        string action,
        KnownState? knownState,
        CancellationToken ct
    )
    {
        var envelope = await envelopes.Load(gameId, knownState, ct);
        var stored = GameEnvelopes<TConfiguration, TState, TView>.ToStoredState(envelope);

        if (!IsOffered(stored.State, member, action))
        {
            LogActionRejectedNotOffered(logger, gameId, member, action);
            return null;
        }

        var result = rules.Processor.Execute(stored.State, member, action);
        StoredState<TState>? committed;
        try
        {
            committed = await history.Append(gameId, stored, result, new PlayerChoice(member, action), ct);
        }
        catch (Exception error)
        {
            GameEnvelopes<TConfiguration, TState, TView>.Invalidate(gameId);
            LogAppendOutcomeUnknown(logger, gameId, member, error);
            throw;
        }
        if (committed is null)
        {
            LogAppendConflict(logger, gameId, stored.Version);
            GameEnvelopes<TConfiguration, TState, TView>.Invalidate(gameId);
            await RequestReset(gameId);
            return null;
        }

        LogStepCommitted(logger, gameId, member, committed.Version);
        var next = await envelopes.SaveAndPublish(
            gameId,
            envelope,
            GameEnvelopes<TConfiguration, TState, TView>.ApplyStep(
                envelope,
                result,
                new PlayerChoice(member, action),
                gameVersion: committed.Version
            )
        );
        await AdvanceNonPlayerSteps(gameId, next, CancellationToken.None);
        return committed.Version;
    }

    private bool IsOffered(TState state, string member, string action) =>
        rules.Processor.GetMembersActions(state).TryGetValue(member, out var offered) && offered.Contains(action);

    private bool HoldsActions(TState state) =>
        rules.Processor.GetMembersActions(state).Values.Any(actions => actions.Count > 0);

    internal async Task AdvanceNonPlayerSteps(
        Guid gameId,
        GameEnvelope<TState> envelope,
        CancellationToken ct = default
    )
    {
        try
        {
            await AdvanceNonPlayerStepsCore(gameId, envelope, ct);
        }
        catch (Exception error)
        {
            GameEnvelopes<TConfiguration, TState, TView>.Invalidate(gameId);
            LogAdvanceFailed(logger, gameId, envelope.Engine.GameVersion, error);
            await RequestReset(gameId);
        }
    }

    private async Task AdvanceNonPlayerStepsCore(Guid gameId, GameEnvelope<TState> envelope, CancellationToken ct)
    {
        var current = envelope;
        while (!HoldsActions(current.Game))
        {
            var step = rules.Processor.Advance(current.Game);
            var next = await history.Append(
                gameId,
                GameEnvelopes<TConfiguration, TState, TView>.ToStoredState(current),
                step,
                choice: null,
                ct
            );
            if (next is null)
            {
                LogAdvanceConflict(logger, gameId, current.Engine.GameVersion);
                GameEnvelopes<TConfiguration, TState, TView>.Invalidate(gameId);
                await RequestReset(gameId);
                return;
            }

            LogAdvanced(logger, gameId, next.Version);
            current = await envelopes.SaveAndPublish(
                gameId,
                current,
                GameEnvelopes<TConfiguration, TState, TView>.ApplyStep(
                    current,
                    step,
                    choice: null,
                    gameVersion: next.Version
                )
            );
        }
    }

    private async Task RequestReset(Guid gameId)
    {
        try
        {
            await hub.Clients.Group(gameId.ToString()).ResetRequired();
        }
        catch (Exception error)
        {
            LogResetFailed(logger, gameId, error);
        }
    }

    internal static TConfiguration? TryRead(JsonElement configuration)
    {
        try
        {
            return configuration.Deserialize<TConfiguration>();
        }
        catch (JsonException)
        {
            return default;
        }
    }

    [LoggerMessage(LogLevel.Warning, "Game {GameId} user {UserId}: NotAdmitted")]
    private static partial void LogCommandRefusedNotAdmitted(ILogger logger, Guid gameId, string userId);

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

    [LoggerMessage(LogLevel.Warning, "Reset request failed for game {GameId}")]
    private static partial void LogResetFailed(ILogger logger, Guid gameId, Exception error);
}
