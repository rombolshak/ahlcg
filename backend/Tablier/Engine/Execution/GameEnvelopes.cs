using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;
using Json.Patch;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Tablier.Contract;
using Tablier.Data;
using Tablier.Engine.Execution.Contracts;
using Tablier.Engine.History;
using Tablier.Games;
using Tablier.Games.Sessions;
using Tablier.Games.State;

namespace Tablier.Engine.Execution;

internal sealed partial class GameEnvelopes<TConfiguration, TState, TView>(
    GameRules<TConfiguration, TState, TView> rules,
    IGameHistory<TState> history,
    IGameStateCache<TState> cache,
    ApplicationDbContext db,
    IHubContext<GameHub, IGameClient> hub,
    IOptions<JsonHubProtocolOptions> hubOptions,
    GameSessions sessions,
    ILogger logger
)
    where TState : ISchemaVersioned
{
    private const int MaxAttempts = 3;
    private readonly JsonSerializerOptions _wireOptions = hubOptions.Value.PayloadSerializerOptions;
    private static readonly ConcurrentDictionary<Guid, byte> InvalidEnvelopes = new();
    private static readonly ConcurrentDictionary<Guid, Guid> PendingRebuilds = new();

    internal async Task<GameEnvelope<TState>> Load(Guid gameId, KnownState? knownState, CancellationToken ct)
    {
        GameEnvelope<TState>? envelope = null;
        var reason = "miss";
        try
        {
            if (!InvalidEnvelopes.ContainsKey(gameId))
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
            )
                return envelope;

            InvalidEnvelopes[gameId] = 0;
            reason = "stale_hint";
        }

        return await RebuildEnvelope(gameId, await ReadCapacity(gameId, ct), reason, ct);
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
            var envelope = await TryRebuildEnvelope(gameId, capacity, ct);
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

    private async Task<GameEnvelope<TState>?> TryRebuildEnvelope(Guid gameId, int? capacity, CancellationToken ct)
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
        if (capacity is null)
            throw new InvalidOperationException("The game capacity is inconsistent with its members.");
        var effectiveCapacity = GetEffectiveCapacity(gameId, capacity.Value, members.Count);
        var session = sessions.SyncInviteCode(gameId, members.Count, effectiveCapacity);
        var slots = members
            .Select(member => new MemberSlot(member, session?.Connections.ContainsKey(member) ?? false))
            .Concat(Enumerable.Repeat(new MemberSlot(UserId: null, IsOnline: false), effectiveCapacity - members.Count))
            .ToList();
        var envelope = new GameEnvelope<TState>(
            Guid.CreateVersion7(),
            0,
            new EngineState(stored.Version, session?.InviteCode, slots, summary),
            stored.State
        );
        if (db.Database.CurrentTransaction is null)
        {
            if (await WriteEnvelope(gameId, envelope))
                ClearInvalidation(gameId);
        }
        else if (InvalidEnvelopes.ContainsKey(gameId))
            PendingRebuilds[gameId] = envelope.SyncId;
        return envelope;
    }

    internal static StoredState<TState> ToStoredState(GameEnvelope<TState> envelope) =>
        new(envelope.Engine.GameVersion, envelope.Game);

    internal GameEnvelope<TState> ApplyRoster(GameEnvelope<TState> envelope, Game game)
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

    internal GameEnvelope<TState> ApplyRoster(
        GameEnvelope<TState> envelope,
        Guid gameId,
        int capacity,
        IEnumerable<string> members
    )
    {
        var session = sessions.Find(gameId);
        var roster = members.ToList();
        var effectiveCapacity = GetEffectiveCapacity(gameId, capacity, roster.Count);
        var slots = roster
            .Select(member => new MemberSlot(member, session?.Connections.ContainsKey(member) ?? false))
            .Concat(Enumerable.Repeat(new MemberSlot(UserId: null, IsOnline: false), effectiveCapacity - roster.Count))
            .ToList();
        return envelope with { Engine = envelope.Engine with { InviteCode = session?.InviteCode, Members = slots } };
    }

    internal int GetEffectiveCapacity(Guid gameId, int capacity, int memberCount)
    {
        var limits = rules.Configurator.MemberCountLimits;
        if (memberCount > limits.Maximum)
        {
            LogCapacityResolution(logger, gameId, "roster_above_maximum");
            throw new InvalidOperationException("The game has more members than its rules permit.");
        }
        var effectiveCapacity = Math.Max(memberCount, Math.Clamp(capacity, limits.Minimum, limits.Maximum));
        if (effectiveCapacity != capacity)
            LogCapacityResolution(logger, gameId, "legacy_capacity_adjusted");
        return effectiveCapacity;
    }

    internal GameEnvelope<TState> ApplySession(GameEnvelope<TState> envelope, Guid gameId)
    {
        var session = sessions.Find(gameId);
        var members = envelope
            .Engine.Members.Select(slot =>
                slot with
                {
                    IsOnline = slot.UserId is not null && (session?.Connections.ContainsKey(slot.UserId) ?? false),
                }
            )
            .ToList();
        return envelope with { Engine = envelope.Engine with { InviteCode = session?.InviteCode, Members = members } };
    }

    internal static GameEnvelope<TState> ApplyStep(
        GameEnvelope<TState> envelope,
        StepResult<TState> step,
        PlayerChoice? choice,
        int gameVersion
    ) =>
        envelope with
        {
            Game = step.State,
            Engine = envelope.Engine with
            {
                GameVersion = gameVersion,
                Rewind = envelope.Engine.Rewind.ApplyStep(step, choice),
            },
        };

    private async Task<bool> WriteEnvelope(Guid gameId, GameEnvelope<TState> envelope)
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
                InvalidEnvelopes[gameId] = 0;
            }
            return false;
        }
    }

    internal static void Invalidate(Guid gameId) => InvalidEnvelopes[gameId] = 0;

    private static void ClearInvalidation(Guid gameId)
    {
        InvalidEnvelopes.TryRemove(gameId, out _);
        PendingRebuilds.TryRemove(gameId, out _);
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

    internal async Task<GameEnvelope<TState>> SaveAndPublish(
        Guid gameId,
        GameEnvelope<TState> before,
        GameEnvelope<TState> after
    )
    {
        var stamped = after with { Version = before.Version + 1 };
        if (
            await WriteEnvelope(gameId, stamped)
            && PendingRebuilds.TryGetValue(gameId, out var generation)
            && generation == stamped.SyncId
        )
            ClearInvalidation(gameId);
        try
        {
            var previousMembers = rules.Processor.GetMembers(before.Game);
            var gameChanged = before.Engine.GameVersion != stamped.Engine.GameVersion;
            var beforeEngine = ProjectEngine(before.Engine);
            var afterEngine = ProjectEngine(stamped.Engine);
            foreach (var member in rules.Processor.GetMembers(stamped.Game))
            {
                try
                {
                    var client = hub.Clients.Group(GameHub.GetMemberGroupName(gameId, member));
                    if (!previousMembers.Contains(member))
                    {
                        await client.ResetRequired();
                        continue;
                    }
                    var beforeView = ProjectView(before.Game, member);
                    var afterView = ProjectView(stamped.Game, member);
                    await client.EnvelopeChanged(
                        new EnvelopeDelta(
                            stamped.SyncId,
                            stamped.Version,
                            beforeEngine.CreatePatch(afterEngine),
                            beforeView.CreatePatch(afterView),
                            gameChanged ? ComputeActionPatches(stamped.Game, member, afterView) : null
                        )
                    );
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

    internal static EngineView ProjectEngineView(EngineState engine) =>
        new(engine.GameVersion, engine.InviteCode, engine.Members, engine.Rewind.GetTargets());

    private JsonNode ProjectEngine(EngineState engine) =>
        JsonSerializer.SerializeToNode(ProjectEngineView(engine), _wireOptions)
        ?? throw new InvalidOperationException("An engine view cannot be null.");

    internal Dictionary<string, JsonPatch> ComputeActionPatches(TState state, string member, JsonNode view)
    {
        var offered = rules.Processor.GetMembersActions(state).GetValueOrDefault(member) ?? new HashSet<string>();
        return offered.ToDictionary(
            action => action,
            action => view.CreatePatch(ProjectView(rules.Processor.Execute(state, member, action).State, member)),
            StringComparer.Ordinal
        );
    }

    internal JsonNode ProjectView(TState state, string member) =>
        JsonSerializer.SerializeToNode(rules.Projector.GetMemberView(state, member), _wireOptions)
        ?? throw new InvalidOperationException("A view cannot be null.");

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
