using Microsoft.EntityFrameworkCore;
using Tablier.Contract;
using Tablier.Data;
using Tablier.Engine.History;
using Tablier.Games.State;

namespace Tablier.Engine.Execution;

internal sealed partial class GameEngine<TConfiguration, TState, TView>
{
    private async Task<GameState<TState>> LoadRequiredEnvelope(Guid gameId, CancellationToken ct)
    {
        GameState<TState>? envelope = null;
        var reason = "miss";
        try
        {
            envelope = await cache.Read(gameId, ct);
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            reason = "read_failure";
            LogCacheFailure(logger, gameId, "read", error);
        }

        var head = await history.GetHead(gameId, ct);
        var capacity = await ReadCapacity(gameId, ct);
        if (envelope is null || envelope.Engine.GameVersion != head || envelope.Engine.Slots.Count != capacity)
        {
            if (envelope is not null)
                reason = envelope.Engine.GameVersion != head ? "stale_head" : "stale_capacity";
            return await RebuildEnvelope(gameId, capacity, reason, ct);
        }

        var live = sessions.Find(gameId);
        var liveSlots = envelope
            .Engine.Slots.Select(slot =>
                slot with
                {
                    IsOnline = slot.UserId is not null && (live?.Connections.ContainsKey(slot.UserId) ?? false),
                }
            )
            .ToList();
        if (envelope.Engine.InviteCode != live?.InviteCode || !envelope.Engine.Slots.SequenceEqual(liveSlots))
        {
            envelope = envelope with
            {
                Version = envelope.Version + 1,
                Engine = envelope.Engine with { InviteCode = live?.InviteCode, Slots = liveSlots },
            };
            LogEnvelopeRefresh(logger, gameId, "changed");
            await WriteEnvelopeIfOutsideTransaction(gameId, envelope);
        }
        else
            LogEnvelopeRefresh(logger, gameId, "unchanged");
        return envelope;
    }

    private async Task<GameState<TState>> RebuildEnvelope(
        Guid gameId,
        int? capacity,
        string reason,
        CancellationToken ct
    )
    {
        var started = timeProvider.GetTimestamp();
        var outcome = "failed";
        try
        {
            for (var attempt = 0; attempt < MaxAttempts; attempt++)
            {
                var envelope = await TryRebuildEnvelope(gameId, capacity, ct);
                if (envelope is not null)
                {
                    outcome = "success";
                    LogEnvelopeRebuilt(logger, gameId, envelope.Engine.GameVersion, reason);
                    return envelope;
                }
                capacity = await ReadCapacity(gameId, ct);
            }
            throw new InvalidOperationException("The game changed while rebuilding its state.");
        }
        finally
        {
            metrics.RebuildDuration.Record(
                timeProvider.GetElapsedTime(started).TotalSeconds,
                new KeyValuePair<string, object?>("outcome", outcome),
                new KeyValuePair<string, object?>("reason", reason)
            );
        }
    }

    private Task<int?> ReadCapacity(Guid gameId, CancellationToken ct) =>
        db
            .Games.AsNoTracking()
            .Where(g => g.Id == gameId)
            .Select(g => (int?)g.IntendedPlayersCount)
            .SingleOrDefaultAsync(ct);

    private async Task<GameState<TState>?> TryRebuildEnvelope(Guid gameId, int? capacity, CancellationToken ct)
    {
        var stored = await LoadRequiredHistory(gameId, ct);
        var summary = await history.GetHistorySummary(gameId, stored.Version, ct);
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
        if (capacity is null || members.Count > capacity)
            throw new InvalidOperationException("The game capacity is inconsistent with its members.");
        var session = sessions.Find(gameId);
        var slots = members
            .Select(member => new MemberSlot(member, session?.Connections.ContainsKey(member) ?? false))
            .Concat(Enumerable.Repeat(new MemberSlot(UserId: null, IsOnline: false), capacity.Value - members.Count))
            .ToList();
        var envelope = new GameState<TState>(
            Guid.CreateVersion7(),
            0,
            new EngineState(stored.Version, session?.InviteCode, slots, summary),
            stored.State
        );
        await WriteEnvelopeIfOutsideTransaction(gameId, envelope);
        return envelope;
    }

    private static StoredState<TState> ToStoredState(GameState<TState> envelope) =>
        new(envelope.Engine.GameVersion, envelope.Game);

    private GameState<TState> ApplyRoster(GameState<TState> envelope, Game game)
    {
        return ApplyRoster(
            envelope,
            game.Id,
            game.IntendedPlayersCount,
            game.Members.OrderBy(member => member.JoinedAt)
                .ThenBy(member => member.UserId)
                .Select(member => member.UserId)
        );
    }

    private GameState<TState> ApplyRoster(
        GameState<TState> envelope,
        Guid gameId,
        int capacity,
        IEnumerable<string> members
    )
    {
        var session = sessions.Find(gameId);
        var roster = members.ToList();
        var slots = roster
            .Select(member => new MemberSlot(member, session?.Connections.ContainsKey(member) ?? false))
            .Concat(Enumerable.Repeat(new MemberSlot(UserId: null, IsOnline: false), capacity - roster.Count))
            .ToList();
        return envelope with { Engine = envelope.Engine with { InviteCode = session?.InviteCode, Slots = slots } };
    }

    private async Task SyncCachedSession(Guid gameId, Game? game = null)
    {
        GameState<TState>? envelope;
        try
        {
            envelope = await cache.Read(gameId, CancellationToken.None);
        }
        catch (Exception error)
        {
            LogCacheFailure(logger, gameId, "read", error);
            return;
        }
        if (envelope is null)
        {
            LogEnvelopeRefresh(logger, gameId, "missing");
            return;
        }
        var session = sessions.Find(gameId);
        var updated = game is not null
            ? ApplyRoster(envelope, game)
            : envelope with
            {
                Engine = envelope.Engine with
                {
                    InviteCode = session?.InviteCode,
                    Slots = envelope
                        .Engine.Slots.Select(slot =>
                            slot with
                            {
                                IsOnline =
                                    slot.UserId is not null && (session?.Connections.ContainsKey(slot.UserId) ?? false),
                            }
                        )
                        .ToList(),
                },
            };
        if (
            updated.Engine.InviteCode != envelope.Engine.InviteCode
            || !updated.Engine.Slots.SequenceEqual(envelope.Engine.Slots)
        )
        {
            LogEnvelopeRefresh(logger, gameId, "changed");
            await WriteEnvelope(gameId, updated with { Version = envelope.Version + 1 });
        }
        else
            LogEnvelopeRefresh(logger, gameId, "unchanged");
    }

    private static GameState<TState> ApplyStep(
        GameState<TState> envelope,
        StepResult<TState> step,
        PlayerChoice? choice
    ) =>
        envelope with
        {
            Version = envelope.Version + 1,
            Game = step.State,
            Engine = envelope.Engine with
            {
                GameVersion = envelope.Engine.GameVersion + 1,
                History = envelope.Engine.History.ApplyStep(step, choice),
            },
        };

    private async Task WriteEnvelope(Guid gameId, GameState<TState> envelope)
    {
        try
        {
            await cache.Write(gameId, envelope, CancellationToken.None);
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
            }
        }
    }

    private Task WriteEnvelopeIfOutsideTransaction(Guid gameId, GameState<TState> envelope) =>
        db.Database.CurrentTransaction is null ? WriteEnvelope(gameId, envelope) : Task.CompletedTask;

    [LoggerMessage(LogLevel.Debug, "Envelope rebuilt for game {GameId} at version {Version}: {Reason}")]
    private static partial void LogEnvelopeRebuilt(ILogger logger, Guid gameId, int version, string reason);

    [LoggerMessage(LogLevel.Warning, "Cache operation {Operation} failed for game {GameId}")]
    private static partial void LogCacheFailure(ILogger logger, Guid gameId, string operation, Exception error);

    [LoggerMessage(LogLevel.Debug, "Envelope refresh for game {GameId}: {Reason}")]
    private static partial void LogEnvelopeRefresh(ILogger logger, Guid gameId, string reason);
}
