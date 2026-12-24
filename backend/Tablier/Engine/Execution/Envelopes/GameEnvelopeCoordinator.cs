using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using Tablier.Contract;
using Tablier.Data;
using Tablier.Engine.Execution.Contracts;
using Tablier.Engine.History;
using Tablier.Games;
using Tablier.Games.Sessions;
using Tablier.Games.State;
using Tablier.Telemetry;

namespace Tablier.Engine.Execution.Envelopes;

internal sealed partial class GameEnvelopeCoordinator<TConfiguration, TState, TView>(
    GameRules<TConfiguration, TState, TView> rules,
    IGameHistory<TState> history,
    IGameStateCache<TState> cache,
    ApplicationDbContext db,
    IHubContext<GameHub, IGameClient> hub,
    MemberViewProjection<TState, TView> projection,
    GameSessions sessions,
    GameEnvelopeRecovery recovery,
    TablierMetrics metrics,
    TimeProvider time,
    ILogger<GameEnvelopeCoordinator<TConfiguration, TState, TView>> logger
)
    where TState : ISchemaVersioned
{
    private const int MaxAttempts = 3;

    public async Task<GameEnvelope<TState>> Load(Guid gameId, KnownState? knownState, CancellationToken ct)
    {
        GameEnvelope<TState>? envelope = null;
        var reason = "miss";
        try
        {
            if (!recovery.IsInvalid(gameId))
                envelope = await cache.Read(gameId, ct);
            else
                reason = "invalidated";
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            reason = "read_failure";
            LogCacheFailure(logger, gameId, "read", error);
        }

        if (envelope is not null)
        {
            if (
                knownState is null
                || (
                    (knownState.SyncId != envelope.SyncId || knownState.Version <= envelope.Version)
                    && knownState.GameVersion <= envelope.Engine.GameVersion
                )
                || !await IsCacheStale(gameId, envelope, ct)
            )
            {
                LogCacheHit(logger, gameId);
                return envelope;
            }

            recovery.Invalidate(gameId);
            reason = "stale_hint";
        }

        return await RebuildEnvelope(gameId, await ReadCapacity(gameId, ct), reason, ct);
    }

    public void Invalidate(Guid gameId)
    {
        recovery.Invalidate(gameId);
        LogEnvelopeInvalidated(logger, gameId);
    }

    public async Task RequestReset(Guid gameId)
    {
        try
        {
            await hub.Clients.Group(gameId.ToString()).ResetRequired();
            LogResetRequested(logger, gameId);
        }
        catch (Exception error)
        {
            LogResetFailed(logger, gameId, error);
        }
    }

    public async Task<GameEnvelope<TState>> SaveAndPublish(
        Guid gameId,
        GameEnvelope<TState> before,
        GameEnvelope<TState> after,
        bool requireCache = false
    )
    {
        var stamped = after with { Version = before.Version + 1 };
        var written = await TryWriteEnvelope(gameId, stamped);
        if (!written && requireCache)
        {
            recovery.Invalidate(gameId);
            await RequestReset(gameId);
            throw new InvalidOperationException("The game envelope could not be stored.");
        }
        if (
            before.Engine.Proposal is { Status: "pending" } pending
            && stamped.Engine.Proposal is { } terminal
            && terminal.Id == pending.Id
            && terminal.Status is "rewound" or "rejected" or "invalidated"
        )
        {
            metrics.RewindProposalDuration.Record(
                (time.GetUtcNow() - pending.OpenedAt).TotalSeconds,
                new KeyValuePair<string, object?>("status", terminal.Status)
            );
            if (terminal.Status == "invalidated")
                LogRewindProposalInvalidated(logger, gameId, terminal.Id);
        }
        if (written && recovery.TryGetPendingRebuild(gameId, out var generation) && generation == stamped.SyncId)
            recovery.Clear(gameId);
        try
        {
            var previousMembers = rules.Processor.GetMembers(before.Game);
            foreach (var member in rules.Processor.GetMembers(stamped.Game))
            {
                try
                {
                    var client = hub.Clients.Group(GameHub.GetMemberGroupName(gameId, member));
                    if (!previousMembers.Contains(member))
                    {
                        await client.ResetRequired();
                        LogMemberResetRequested(logger, gameId, member);
                        continue;
                    }
                    await client.EnvelopeChanged(projection.ProjectDelta(before, stamped, member));
                }
                catch (Exception error)
                {
                    LogMemberPublicationFailed(logger, gameId, member, stamped.Version, error);
                }
            }
        }
        catch (Exception error)
        {
            LogPublicationFailed(logger, gameId, stamped.Version, error);
        }
        return stamped;
    }

    private async Task<GameEnvelope<TState>> RebuildEnvelope(
        Guid gameId,
        int? capacity,
        string reason,
        CancellationToken ct
    )
    {
        for (var attempt = 0; attempt < MaxAttempts; attempt++)
        {
            var envelope = await RebuildIfCurrent(gameId, capacity, ct);
            if (envelope is not null)
            {
                LogEnvelopeRebuilt(logger, gameId, envelope.Engine.GameVersion, reason);
                return envelope;
            }
            capacity = await ReadCapacity(gameId, ct);
        }
        throw new InvalidOperationException("The game changed while rebuilding its state.");
    }

    private Task<int?> ReadCapacity(Guid gameId, CancellationToken ct) =>
        db
            .Games.AsNoTracking()
            .Where(g => g.Id == gameId)
            .Select(g => (int?)g.IntendedPlayersCount)
            .SingleOrDefaultAsync(ct);

    private async Task<bool> IsCacheStale(Guid gameId, GameEnvelope<TState> envelope, CancellationToken ct)
    {
        if (await history.GetHead(gameId, ct) != envelope.Engine.GameVersion)
            return true;
        var game = await db.Games.AsNoTracking().Include(g => g.Members).SingleOrDefaultAsync(g => g.Id == gameId, ct);
        var limits = rules.Configurator.MemberCountLimits;
        if (
            game is null
            || game.IntendedPlayersCount < limits.Minimum
            || game.IntendedPlayersCount > limits.Maximum
            || game.IntendedPlayersCount < game.Members.Count
        )
            return true;
        var actual = envelope.ApplyRoster(game, sessions.Find(gameId));
        return actual.Engine.InviteCode != envelope.Engine.InviteCode
            || !actual.Engine.Members.SequenceEqual(envelope.Engine.Members);
    }

    private async Task<GameEnvelope<TState>?> RebuildIfCurrent(Guid gameId, int? capacity, CancellationToken ct)
    {
        var stored = await LoadRequiredHistory(gameId, ct);
        var summary = await history.GetRewindSummary(gameId, stored.Version, ct);
        var members = await db
            .GameMembers.AsNoTracking()
            .Where(m => m.GameId == gameId)
            .OrderBy(m => m.JoinedAt)
            .ThenBy(m => m.UserId)
            .Select(m => m.UserId)
            .ToListAsync(ct);
        if (await history.GetHead(gameId, ct) != stored.Version || await ReadCapacity(gameId, ct) != capacity)
            return null;
        if (summary.GameVersion != stored.Version)
            throw new InvalidOperationException("The history summary does not match the stored state.");
        var limits = rules.Configurator.MemberCountLimits;
        if (
            capacity is null
            || capacity.Value < limits.Minimum
            || capacity.Value > limits.Maximum
            || members.Count > capacity.Value
        )
        {
            LogCapacityResolution(logger, gameId, "invalid_capacity");
            throw new InvalidOperationException("The game capacity is inconsistent with its rules or members.");
        }
        var session = sessions.SyncInviteCode(gameId, members.Count, capacity.Value);
        var envelope = new GameEnvelope<TState>(
            Guid.CreateVersion7(),
            0,
            new EngineState(stored.Version, InviteCode: null, [], summary),
            stored.State
        ).ApplyRoster(capacity.Value, members, session: session);
        if (db.Database.CurrentTransaction is null)
        {
            if (await TryWriteEnvelope(gameId, envelope))
                recovery.Clear(gameId);
        }
        else if (recovery.IsInvalid(gameId))
            recovery.SetPendingRebuild(gameId, envelope.SyncId);
        return envelope;
    }

    private async Task<bool> TryWriteEnvelope(Guid gameId, GameEnvelope<TState> envelope)
    {
        try
        {
            await cache.Write(gameId, envelope, CancellationToken.None);
            return true;
        }
        catch (Exception error)
        {
            LogCacheFailure(logger, gameId, "write", error);
            try
            {
                await cache.Remove(gameId, CancellationToken.None);
            }
            catch (Exception removeError)
            {
                LogCacheFailure(logger, gameId, "remove", removeError);
                recovery.Invalidate(gameId);
            }
            return false;
        }
    }

    private async Task<StoredState<TState>> LoadRequiredHistory(Guid gameId, CancellationToken ct)
    {
        var stored = await history.LoadCurrent(gameId, ct);
        if (stored is null)
        {
            LogStateRefusedNoHistory(logger, gameId);
            throw new InvalidOperationException("The game engine requires initialized history.");
        }
        return stored;
    }

    [LoggerMessage(LogLevel.Debug, "Requested resynchronization for game {GameId}")]
    private static partial void LogResetRequested(ILogger logger, Guid gameId);

    [LoggerMessage(LogLevel.Debug, "Cached envelope served for game {GameId}")]
    private static partial void LogCacheHit(ILogger logger, Guid gameId);

    [LoggerMessage(LogLevel.Debug, "Requested resynchronization for game {GameId} user {UserId}")]
    private static partial void LogMemberResetRequested(ILogger logger, Guid gameId, string userId);

    [LoggerMessage(LogLevel.Debug, "Cached envelope invalidated for game {GameId}")]
    private static partial void LogEnvelopeInvalidated(ILogger logger, Guid gameId);

    [LoggerMessage(LogLevel.Information, "Rewind proposal {ProposalId} invalidated for game {GameId}")]
    private static partial void LogRewindProposalInvalidated(ILogger logger, Guid gameId, Guid proposalId);

    [LoggerMessage(LogLevel.Warning, "Reset request failed for game {GameId}")]
    private static partial void LogResetFailed(ILogger logger, Guid gameId, Exception error);

    [LoggerMessage(LogLevel.Warning, "Publication failed for game {GameId} version {Version}")]
    private static partial void LogPublicationFailed(ILogger logger, Guid gameId, int version, Exception error);

    [LoggerMessage(LogLevel.Warning, "Publication failed for user {UserId} in game {GameId} version {Version}")]
    private static partial void LogMemberPublicationFailed(
        ILogger logger,
        Guid gameId,
        string userId,
        int version,
        Exception error
    );

    [LoggerMessage(LogLevel.Warning, "Game {GameId} has no history")]
    private static partial void LogStateRefusedNoHistory(ILogger logger, Guid gameId);

    [LoggerMessage(LogLevel.Information, "Capacity resolution for game {GameId}: {Reason}")]
    private static partial void LogCapacityResolution(ILogger logger, Guid gameId, string reason);

    [LoggerMessage(LogLevel.Debug, "Envelope rebuilt for game {GameId} at version {Version}: {Reason}")]
    private static partial void LogEnvelopeRebuilt(ILogger logger, Guid gameId, int version, string reason);

    [LoggerMessage(LogLevel.Warning, "Cache operation {Operation} failed for game {GameId}")]
    private static partial void LogCacheFailure(ILogger logger, Guid gameId, string operation, Exception error);
}
