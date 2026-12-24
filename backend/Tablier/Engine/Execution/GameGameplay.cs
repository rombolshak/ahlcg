using System.Data;
using System.Diagnostics.CodeAnalysis;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Tablier.Contract;
using Tablier.Data;
using Tablier.Engine.Execution.Contracts;
using Tablier.Engine.Execution.Envelopes;
using Tablier.Engine.History;
using Tablier.Games.State;
using Tablier.Telemetry;

namespace Tablier.Engine.Execution;

internal sealed partial class GameGameplay<TConfiguration, TState, TView>(
    GameRules<TConfiguration, TState, TView> rules,
    IGameHistory<TState> history,
    GameMutationGate mutationGate,
    GameEnvelopeCoordinator<TConfiguration, TState, TView> envelopes,
    MemberViewProjection<TState, TView> projection,
    ApplicationDbContext db,
    TimeProvider time,
    TablierMetrics metrics,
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

    public Task<bool> RequestRewind(
        GameConnection connection,
        string checkpointId,
        KnownState knownState,
        CancellationToken ct = default
    ) =>
        mutationGate.RunIfAdmitted(
            connection,
            () => RequestRewindCore(connection, checkpointId, knownState, ct),
            refusal: false,
            ct
        );

    public Task<bool> AnswerRewind(
        GameConnection connection,
        Guid proposalId,
        bool approve,
        KnownState knownState,
        CancellationToken ct = default
    ) =>
        mutationGate.RunIfAdmitted(
            connection,
            () => AnswerRewindCore(connection, proposalId, approve, knownState, ct),
            refusal: false,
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

    private async Task<bool> RequestRewindCore(
        GameConnection connection,
        string checkpointId,
        KnownState knownState,
        CancellationToken ct
    )
    {
        if (checkpointId is null || knownState is null)
            return RefuseRewind(connection, "input");
        var gameId = connection.GameId;
        var envelope = await envelopes.Load(gameId, knownState, ct);
        if (envelope.Engine.Proposal is { Status: "pending" } pending)
            return RefuseRewind(connection, "pending", pending.Id);
        if (!await HasCurrentSource(connection, envelope, knownState, proposalId: null, ct))
            return false;
        if (!envelope.Engine.Rewind.GetTargets().TryGetValue(checkpointId, out var targetVersion))
            return RefuseRewind(connection, "target");
        var destination = await history.LoadAt(gameId, targetVersion, ct);
        var roster = await ReadRoster(gameId, ct);
        if (!RosterMatches(envelope.Game, destination.State, roster) || !roster.Contains(connection.UserId))
            return RefuseRewind(connection, "roster");
        var actors = await history.GetActorsForRange(gameId, targetVersion, envelope.Engine.GameVersion, ct);
        if (actors.Any(actor => !roster.Contains(actor)))
            return RefuseRewind(connection, "roster");
        var proposal = new RewindProposal(
            Guid.NewGuid(),
            envelope.Engine.GameVersion,
            connection.UserId,
            new RewindDestination(checkpointId, targetVersion),
            actors.Where(actor => actor != connection.UserId).ToList(),
            [],
            "pending",
            RejectedByUserId: null,
            time.GetUtcNow()
        );
        if (proposal.HasAllApprovals())
            return await CommitRewind(connection, envelope, proposal, destination, roster, ct);
        await envelopes.SaveAndPublish(
            gameId,
            envelope,
            envelope with
            {
                Engine = envelope.Engine with { Proposal = proposal },
            },
            requireCache: true
        );
        LogRewindDecision(logger, gameId, connection.UserId, proposal.Id, "proposed");
        return true;
    }

    private async Task<bool> AnswerRewindCore(
        GameConnection connection,
        Guid proposalId,
        bool approve,
        KnownState knownState,
        CancellationToken ct
    )
    {
        if (knownState is null)
            return RefuseRewind(connection, "input", proposalId);
        var envelope = await envelopes.Load(connection.GameId, knownState, ct);
        if (envelope.Engine.Proposal is not { } proposal || proposal.Id != proposalId)
            return RefuseRewind(connection, "proposal", proposalId);
        if (!await HasCurrentSource(connection, envelope, knownState, proposalId, ct))
            return false;
        if (proposal.SourceGameVersion != envelope.Engine.GameVersion)
            return RefuseRewind(connection, "source", proposal.Id);
        var currentRoster = await ReadRoster(connection.GameId, ct);
        if (
            !currentRoster.SetEquals(rules.Processor.GetMembers(envelope.Game))
            || !currentRoster.Contains(proposal.RequesterId)
            || proposal.RequiredVoterIds.Any(id => !currentRoster.Contains(id))
        )
            return RefuseRewind(connection, "roster", proposal.Id);
        var answer = proposal.Answer(connection.UserId, approve);
        if (answer.Change == ProposalChange.Refused)
            return RefuseRewind(connection, "answer", proposal.Id);
        if (answer.Change == ProposalChange.Unchanged)
        {
            LogRewindApprovalUnchanged(logger, connection.GameId, connection.UserId, proposal.Id);
            return true;
        }
        proposal = answer.Proposal;
        if (proposal.Status == "pending" && proposal.HasAllApprovals())
            return await CommitApprovedRewind(connection, envelope, proposal, ct);
        await envelopes.SaveAndPublish(
            connection.GameId,
            envelope,
            envelope with
            {
                Engine = envelope.Engine with { Proposal = proposal },
            },
            requireCache: true
        );
        LogRewindDecision(
            logger,
            connection.GameId,
            connection.UserId,
            proposal.Id,
            proposal.Status == "rejected" ? "rejected" : "approved"
        );
        return true;
    }

    private async Task<bool> CommitApprovedRewind(
        GameConnection connection,
        GameEnvelope<TState> envelope,
        RewindProposal proposal,
        CancellationToken ct
    )
    {
        if (
            !envelope.Engine.Rewind.GetTargets().TryGetValue(proposal.Destination.CheckpointId, out var version)
            || version != proposal.Destination.Version
        )
            return RefuseRewind(connection, "target", proposal.Id);
        var destination = await history.LoadAt(connection.GameId, version, ct);
        var roster = await ReadRoster(connection.GameId, ct);
        if (
            !RosterMatches(envelope.Game, destination.State, roster)
            || !roster.Contains(connection.UserId)
            || !roster.Contains(proposal.RequesterId)
            || proposal.RequiredVoterIds.Any(id => !roster.Contains(id))
        )
            return RefuseRewind(connection, "roster", proposal.Id);
        return await CommitRewind(connection, envelope, proposal, destination, roster, ct);
    }

    private async Task<bool> HasCurrentSource(
        GameConnection connection,
        GameEnvelope<TState> envelope,
        KnownState known,
        Guid? proposalId,
        CancellationToken ct
    )
    {
        if (known.GameVersion != envelope.Engine.GameVersion)
            return RefuseRewind(connection, "source", proposalId);
        if (await history.GetHead(connection.GameId, ct) != envelope.Engine.GameVersion)
        {
            envelopes.Invalidate(connection.GameId);
            await envelopes.RequestReset(connection.GameId);
            return RefuseRewind(connection, "source", proposalId);
        }
        return true;
    }

    private async Task<HashSet<string>> ReadRoster(Guid gameId, CancellationToken ct) =>
        (
            await db
                .GameMembers.AsNoTracking()
                .Where(member => member.GameId == gameId)
                .Select(member => member.UserId)
                .ToListAsync(ct)
        ).ToHashSet(StringComparer.Ordinal);

    private bool RosterMatches(TState source, TState destination, HashSet<string> roster) =>
        roster.SetEquals(rules.Processor.GetMembers(source))
        && roster.SetEquals(rules.Processor.GetMembers(destination));

    private bool RefuseRewind(GameConnection connection, string reason, Guid? proposalId = null)
    {
        LogRewindDecision(logger, connection.GameId, connection.UserId, proposalId, reason);
        return false;
    }

    private async Task<bool> CommitRewind(
        GameConnection connection,
        GameEnvelope<TState> envelope,
        RewindProposal proposal,
        StoredState<TState> destination,
        HashSet<string> roster,
        CancellationToken ct
    )
    {
        var gameId = connection.GameId;
        var summary = await history.GetRewindSummary(gameId, destination.Version, ct);
        var started = time.GetTimestamp();
        StoredState<TState>? committed = null;
        var attempted = false;
        try
        {
            committed = await db
                .Database.CreateExecutionStrategy()
                .ExecuteAsync(async () =>
                {
                    if (attempted)
                        throw new InvalidOperationException(
                            "A rewind commit outcome must be verified before another attempt."
                        );
                    attempted = true;
                    return await AppendRewind(gameId, envelope, destination, roster, ct);
                });
        }
        catch (GameHistoryRewindConflictException)
        {
            envelopes.Invalidate(gameId);
            await envelopes.RequestReset(gameId);
            return RefuseRewind(connection, "conflict", proposal.Id);
        }
        catch
        {
            if (!await VerifyRewind(gameId, envelope, destination, attempted))
                throw;
            committed = new StoredState<TState>(envelope.Engine.GameVersion + 1, destination.State);
        }
        if (committed is null)
            return RefuseRewind(connection, "roster", proposal.Id);
        metrics.RewindCount.Add(1);
        metrics.RewindDuration.Record(time.GetElapsedTime(started).TotalSeconds);
        var confirmed = proposal.ConfirmRewind().Proposal;
        var after = envelope with
        {
            Game = committed.State,
            Engine = envelope.Engine with
            {
                GameVersion = committed.Version,
                Rewind = envelope.Engine.Rewind.ApplyRewind(summary),
                Proposal = confirmed,
            },
        };
        var published = await envelopes.SaveAndPublish(gameId, envelope, after);
        LogRewindDecision(logger, gameId, connection.UserId, proposal.Id, "rewound");
        await AdvanceNonPlayerSteps(gameId, published, CancellationToken.None);
        return true;
    }

    private async Task<StoredState<TState>?> AppendRewind(
        Guid gameId,
        GameEnvelope<TState> envelope,
        StoredState<TState> destination,
        HashSet<string> roster,
        CancellationToken ct
    )
    {
        await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct);
        var persisted = await db
            .GameMembers.FromSql($"SELECT * FROM \"GameMembers\" WHERE \"GameId\" = {gameId} FOR KEY SHARE")
            .AsNoTracking()
            .ToListAsync(ct);
        var lockedRoster = persisted.Select(member => member.UserId).ToHashSet(StringComparer.Ordinal);
        if (!roster.SetEquals(lockedRoster) || !RosterMatches(envelope.Game, destination.State, lockedRoster))
            return null;
        var result = await history.Rewind(gameId, envelope.Engine.GameVersion, destination.Version, ct);
        await transaction.CommitAsync(CancellationToken.None);
        return result;
    }

    private async Task<bool> VerifyRewind(
        Guid gameId,
        GameEnvelope<TState> envelope,
        StoredState<TState> destination,
        bool attempted
    )
    {
        var verified = false;
        try
        {
            verified =
                attempted
                && await history.IsRewindCommitted(
                    gameId,
                    envelope.Engine.GameVersion,
                    destination.Version,
                    envelope.Game,
                    destination.State,
                    CancellationToken.None
                );
            return verified;
        }
        finally
        {
            if (!verified)
            {
                envelopes.Invalidate(gameId);
                await envelopes.RequestReset(gameId);
            }
        }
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

    [LoggerMessage(
        LogLevel.Information,
        "Rewind decision for game {GameId} user {UserId} proposal {ProposalId}: {Reason}"
    )]
    private static partial void LogRewindDecision(
        ILogger logger,
        Guid gameId,
        string userId,
        Guid? proposalId,
        string reason
    );

    [LoggerMessage(LogLevel.Debug, "Rewind approval unchanged for game {GameId} user {UserId} proposal {ProposalId}")]
    private static partial void LogRewindApprovalUnchanged(ILogger logger, Guid gameId, string userId, Guid proposalId);
}
