using System.Data;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Tablier.Data;
using Tablier.Engine.Execution.Contracts;
using Tablier.Engine.History;
using Tablier.Games;
using Tablier.Games.Sessions;

namespace Tablier.Engine.Execution;

#pragma warning disable S2436
internal sealed partial class GameEngine<TConfiguration, TState, TView>
#pragma warning restore S2436
{
    public async Task<CreateGameResult> Create(
        string owner,
        string idempotencyKey,
        JsonElement configuration,
        CancellationToken ct = default
    )
    {
        var missing = configuration.ValueKind == JsonValueKind.Undefined;
        if (missing || TryRead(configuration) is null)
        {
            LogConfigurationRefusedUnreadable(logger);
            return new CreateGameResult.InvalidConfiguration(IsMissing: missing);
        }

        var now = timeProvider.GetUtcNow();
        var game = new Game
        {
            OwnerId = owner,
            IdempotencyKey = idempotencyKey,
            Configuration = JsonDocument.Parse(configuration.GetRawText()),
            CreatedAt = now,
            LastPlayedAt = now,
        };
        var member = new GameMember
        {
            UserId = owner,
            JoinedAt = now,
            LastPlayedAt = now,
        };
        game.Members.Add(member);
        game = await SaveOrFindReplayed(game, member, ct);
        await mutationGate.Run(
            game.Id,
            async () =>
            {
                try
                {
                    await Begin(game.Id, game.Configuration.RootElement, owner, ct);
                }
                catch (GameHistoryConflictException error) when (error.GameId == game.Id)
                {
                    LogHistoryAlreadyAdvanced(logger, game.Id, error.Version);
                }
                return true;
            },
            ct
        );
        return new CreateGameResult.Created(game);
    }

    public async Task<JoinGameResult> Join(string member, string code, CancellationToken ct = default)
    {
        var normalizedCode = code?.ToUpperInvariant();
        var gameId = string.IsNullOrEmpty(normalizedCode) ? null : sessions.FindByInviteCode(normalizedCode);
        if (gameId is null)
        {
            LogJoinRefusedUnknownCode(logger, member);
            return new JoinGameResult.UnusableInvite();
        }

        return await mutationGate.Run(gameId.Value, () => JoinCore(gameId.Value, normalizedCode!, member, ct), ct);
    }

    public Task<bool> Connect(GameConnection connection, Action abort, CancellationToken ct = default) =>
        mutationGate.Run(
            connection.GameId,
            async () =>
            {
                var game = await db
                    .Games.AsNoTracking()
                    .Where(g => g.Id == connection.GameId && g.Members.Any(m => m.UserId == connection.UserId))
                    .Select(g => new { g.IntendedPlayersCount, MemberCount = g.Members.Count })
                    .SingleOrDefaultAsync(ct);
                if (game is null)
                {
                    LogAdmissionRefused(logger, connection.GameId, connection.UserId);
                    return false;
                }
                if (!sessions.Admit(connection, abort))
                {
                    LogAlreadyConnected(logger, connection.GameId, connection.UserId);
                    return true;
                }
                var change = sessions.Join(
                    connection.GameId,
                    connection.UserId,
                    connection.ConnectionId,
                    timeProvider.GetUtcNow()
                );
                try
                {
                    await hub.Groups.AddToGroupAsync(connection.ConnectionId, connection.GameId.ToString(), ct);
                    await hub.Groups.AddToGroupAsync(
                        connection.ConnectionId,
                        GameHub.GetMemberGroupName(connection.GameId, connection.UserId),
                        ct
                    );
                    var session = sessions.SyncInviteCode(
                        connection.GameId,
                        game.MemberCount,
                        game.IntendedPlayersCount
                    );
                    await GameHub.SendInviteCode(hub.Clients, connection.GameId, session);
                    if (change.MemberPresenceChanged)
                        await hub.Clients.Group(connection.GameId.ToString()).MemberConnected(connection.UserId);
                }
                catch
                {
                    sessions.Revoke(connection, out _);
                    sessions.Leave(
                        connection.GameId,
                        connection.UserId,
                        connection.ConnectionId,
                        timeProvider.GetUtcNow()
                    );
                    abort();
                    throw;
                }
                LogMemberConnected(logger, connection.GameId, connection.UserId);
                return true;
            },
            ct
        );

    public Task Disconnect(GameConnection connection) => mutationGate.Run(connection.GameId, async () =>
        {
            if (!sessions.Revoke(connection, out _))
            {
                LogAlreadyDisconnected(logger, connection.GameId, connection.UserId);
                return false;
            }
            var now = timeProvider.GetUtcNow();
            var change = sessions.Leave(connection.GameId, connection.UserId, connection.ConnectionId, now);
            LogMemberDisconnected(logger, connection.GameId, connection.UserId);
            try
            {
                var member = await db.GameMembers.FirstOrDefaultAsync(m =>
                    m.GameId == connection.GameId && m.UserId == connection.UserId
                );
                if (member is not null)
                {
                    member.LastPlayedAt = now;
                    await db.SaveChangesAsync();
                }
            }
            catch
            {
                if (change.MemberPresenceChanged)
                {
                    try
                    {
                        await PublishDisconnect(connection);
                    }
                    catch (Exception error)
                    {
                        LogTransportFailure(logger, connection.GameId, connection.UserId, "MemberDisconnected", error);
                    }
                }
                throw;
            }
            if (change.MemberPresenceChanged)
                await PublishDisconnect(connection);
            return true;
        });

    public Task<IReadOnlyList<MemberDto>?> GetMembers(GameConnection connection, CancellationToken ct = default) =>
        mutationGate.Run(
            connection.GameId,
            async () =>
            {
                if (!sessions.IsAdmitted(connection))
                {
                    LogCommandRefusedNotAdmitted(logger, connection.GameId, connection.UserId);
                    return null;
                }
                var members = await db
                    .GameMembers.AsNoTracking()
                    .Where(m => m.GameId == connection.GameId)
                    .Include(m => m.User)
                    .OrderBy(m => m.JoinedAt)
                    .ToListAsync(ct);
                if (!members.Exists(m => m.UserId == connection.UserId))
                {
                    LogCommandRefusedNotMember(logger, connection.GameId, connection.UserId);
                    return null;
                }
                var session = sessions.Find(connection.GameId);
                IReadOnlyList<MemberDto> result = members
                    .Select(m => new MemberDto(
                        m.UserId,
                        m.User!.UserName,
                        m.User.IsAnonymous,
                        session?.Connections.ContainsKey(m.UserId) ?? false
                    ))
                    .ToList();
                LogMembersServed(logger, connection.GameId, connection.UserId);
                return result;
            },
            ct
        );

    public Task<MemberCommandRefusal?> SetMemberCount(
        GameConnection connection,
        int count,
        CancellationToken ct = default
    ) =>
        mutationGate.Run<MemberCommandRefusal?>(
            connection.GameId,
            async () =>
            {
                if (!sessions.IsAdmitted(connection))
                {
                    LogCommandRefusedNotAdmitted(logger, connection.GameId, connection.UserId);
                    return MemberCommandRefusal.NotAMember;
                }
                var game = await db
                    .Games.Include(g => g.Members)
                    .SingleOrDefaultAsync(g => g.Id == connection.GameId, ct);
                if (game is null || game.Members.All(m => m.UserId != connection.UserId))
                {
                    LogCommandRefusedNotMember(logger, connection.GameId, connection.UserId);
                    return MemberCommandRefusal.NotAMember;
                }
                if (count < game.Members.Count)
                {
                    LogMemberCountRefused(logger, connection.GameId, connection.UserId);
                    return MemberCommandRefusal.BelowMemberCount;
                }
                game.IntendedPlayersCount = count;
                await db.SaveChangesAsync(ct);
                var session = sessions.SyncInviteCode(connection.GameId, game.Members.Count, count);
                LogMemberCountChanged(logger, connection.GameId, connection.UserId);
                await GameHub.SendInviteCode(hub.Clients, connection.GameId, session);
                return null;
            },
            ct
        );

    public Task<MemberCommandRefusal?> RemoveMember(
        GameConnection connection,
        string member,
        CancellationToken ct = default
    ) => mutationGate.Run(connection.GameId, () => RemoveMemberCore(connection, member, ct), ct);

    private Task PublishDisconnect(GameConnection connection) =>
        hub.Clients.Group(connection.GameId.ToString()).MemberDisconnected(connection.UserId);

    private async Task<JoinGameResult> JoinCore(Guid gameId, string code, string member, CancellationToken ct = default)
    {
        var outcome = await db
            .Database.CreateExecutionStrategy()
            .ExecuteAsync(() => CommitJoin(gameId, code, member, ct));
        LogJoinOutcome(gameId, member, outcome);

        if (outcome.Result is JoinGameResult.Joined joined)
        {
            var game = joined.Membership.Game!;
            var session = sessions.SyncInviteCode(game.Id, game.Members.Count, game.IntendedPlayersCount);
            await GameHub.SendInviteCode(hub.Clients, game.Id, session);
            if (outcome.Committed is not null)
            {
                await SendStateChanged(game.Id, outcome.Previous!, outcome.Committed);
                await AdvanceNonPlayerSteps(game.Id, outcome.Committed, ct);
            }
        }
        return outcome.Result;
    }

    private void LogJoinOutcome(Guid gameId, string member, JoinOutcome outcome)
    {
        switch (outcome.Decision)
        {
            case JoinDecision.UnknownInvite:
                LogJoinRefusedUnknownCode(logger, member);
                break;
            case JoinDecision.MissingGame:
                LogJoinRefusedGameMissing(logger, gameId, member);
                break;
            case JoinDecision.AlreadyMember:
                LogJoinedAlreadyMember(logger, gameId, member);
                break;
            case JoinDecision.FullGame:
                LogJoinRefusedGameFull(logger, gameId, member, outcome.IntendedPlayersCount);
                break;
            case JoinDecision.Joined:
                LogMemberJoined(logger, gameId, member);
                break;
        }
    }

    private enum JoinDecision
    {
        UnknownInvite,
        MissingGame,
        AlreadyMember,
        FullGame,
        Joined,
    }

    private sealed record JoinOutcome(
        JoinGameResult Result,
        JoinDecision Decision,
        StoredState<TState>? Previous = null,
        StoredState<TState>? Committed = null,
        int IntendedPlayersCount = 0
    );

    private async Task<JoinOutcome> CommitJoin(Guid gameId, string code, string member, CancellationToken ct = default)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct);
        if (sessions.FindByInviteCode(code) != gameId)
        {
            return new JoinOutcome(new JoinGameResult.UnusableInvite(), JoinDecision.UnknownInvite);
        }
        var game = await db.Games.Include(g => g.Members).SingleOrDefaultAsync(g => g.Id == gameId, ct);
        if (game is null)
        {
            return new JoinOutcome(new JoinGameResult.UnusableInvite(), JoinDecision.MissingGame);
        }
        var existing = game.Members.SingleOrDefault(m => m.UserId == member);
        if (existing is not null)
        {
            return new JoinOutcome(new JoinGameResult.Joined(existing), JoinDecision.AlreadyMember);
        }
        if (game.Members.Count >= game.IntendedPlayersCount)
        {
            return new JoinOutcome(
                new JoinGameResult.GameFull(),
                JoinDecision.FullGame,
                IntendedPlayersCount: game.IntendedPlayersCount
            );
        }
        try
        {
            var outcome = await AppendJoinedMember(game, member, ct);
            await transaction.CommitAsync(ct);
            return outcome;
        }
        catch
        {
            foreach (var membership in game.Members.ToList())
                db.Entry(membership).State = EntityState.Detached;
            db.Entry(game).State = EntityState.Detached;
            throw;
        }
    }

    private async Task<JoinOutcome> AppendJoinedMember(Game game, string member, CancellationToken ct = default)
    {
        var stored = await LoadRequiredHistory(game.Id, ct);
        var now = timeProvider.GetUtcNow();
        var membership = new GameMember
        {
            Game = game,
            GameId = game.Id,
            UserId = member,
            JoinedAt = now,
            LastPlayedAt = now,
        };
        game.Members.Add(membership);
        var step = rules.Processor.AddMember(stored.State, member) with { IsIrreversible = true };
        var committed = await history.Append(game.Id, stored, step, choice: null, ct);
        if (committed is null)
            throw new InvalidOperationException("Joining requires the current history head.");
        return new JoinOutcome(new JoinGameResult.Joined(membership), JoinDecision.Joined, stored, committed);
    }

    private async Task<Game> SaveOrFindReplayed(Game game, GameMember member, CancellationToken ct = default)
    {
        db.Games.Add(game);
        try
        {
            await db.SaveChangesAsync(ct);
            LogGameCreated(logger, game.Id, game.OwnerId);
            return game;
        }
        catch (DbUpdateException)
        {
            db.Entry(member).State = EntityState.Detached;
            db.Entry(game).State = EntityState.Detached;
            var existing = await db.Games.FirstOrDefaultAsync(
                g => g.OwnerId == game.OwnerId && g.IdempotencyKey == game.IdempotencyKey,
                ct
            );
            if (existing is null)
                throw;
            LogGameCreationReplayed(logger, existing.Id, game.OwnerId);
            return existing;
        }
    }

    private async Task<MemberCommandRefusal?> RemoveMemberCore(
        GameConnection connection,
        string member,
        CancellationToken ct
    )
    {
        if (!sessions.IsAdmitted(connection))
        {
            LogCommandRefusedNotAdmitted(logger, connection.GameId, connection.UserId);
            return MemberCommandRefusal.NotAMember;
        }
        var attempt = new RemovalAttempt();
        var outcome = await db
            .Database.CreateExecutionStrategy()
            .ExecuteAsync(
                attempt,
                (_, state, _) => CommitRemoval(connection, member, state, ct),
                async (_, state, _) =>
                    new ExecutionResult<RemovalOutcome>(
                        await RemovalWasCommitted(connection.GameId, member, state),
                        state.Outcome!
                    ),
                CancellationToken.None
            );
        if (outcome.Reason is not null)
        {
            if (outcome.Reason == MemberCommandRefusal.NotAMember)
                LogCommandRefusedNotMember(logger, connection.GameId, connection.UserId);
            else
                LogRemovalRefusedLastMember(logger, connection.GameId, connection.UserId);
            return outcome.Reason;
        }
        if (outcome.Game is null)
        {
            LogRemovalTargetMissing(logger, connection.GameId, member);
            return null;
        }

        var game = outcome.Game;
        var wasPresent = await RevokeMember(connection.GameId, member);
        var session = sessions.RotateInviteCode(
            connection.GameId,
            outcome.VerifiedMemberCount ?? game.Members.Count,
            game.IntendedPlayersCount
        );
        LogMemberRemoved(logger, connection.GameId, member);
        await PublishRemoval(connection.GameId, member, session, wasPresent);
        await SendStateChanged(connection.GameId, outcome.Previous!, outcome.Committed!);
        await AdvanceNonPlayerSteps(connection.GameId, outcome.Committed!, CancellationToken.None);
        return null;
    }

    private async Task PublishRemoval(Guid gameId, string member, GameSession? session, bool wasPresent)
    {
        try
        {
            await GameHub.SendInviteCode(hub.Clients, gameId, session);
        }
        catch (Exception error)
        {
            LogTransportFailure(logger, gameId, member, "InviteCodeChanged", error);
        }
        if (wasPresent)
        {
            try
            {
                await hub.Clients.Group(gameId.ToString()).MemberDisconnected(member);
            }
            catch (Exception error)
            {
                LogTransportFailure(logger, gameId, member, "MemberDisconnected", error);
            }
        }
    }

    private sealed record RemovalOutcome(
        MemberCommandRefusal? Reason = null,
        Game? Game = null,
        StoredState<TState>? Previous = null,
        StoredState<TState>? Committed = null,
        int? VerifiedMemberCount = null
    );

    private sealed class RemovalAttempt
    {
        public RemovalOutcome? Outcome { get; set; }
    }

    private async Task<RemovalOutcome> CommitRemoval(
        GameConnection connection,
        string member,
        RemovalAttempt attempt,
        CancellationToken ct
    )
    {
        attempt.Outcome = null;
        await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct);
        var game = await db.Games.Include(g => g.Members).SingleOrDefaultAsync(g => g.Id == connection.GameId, ct);
        if (game is null || game.Members.All(m => m.UserId != connection.UserId))
            return new RemovalOutcome(Reason: MemberCommandRefusal.NotAMember);
        var target = game.Members.SingleOrDefault(m => m.UserId == member);
        if (target is null)
            return new RemovalOutcome();
        if (game.Members.Count == 1)
            return new RemovalOutcome(Reason: MemberCommandRefusal.LastMember);
        try
        {
            var previous = await LoadRequiredHistory(connection.GameId, ct);
            game.Members.Remove(target);
            db.GameMembers.Remove(target);
            game.IntendedPlayersCount--;
            var step = rules.Processor.RemoveMember(previous.State, member) with { IsIrreversible = true };
            var committed = await history.Append(connection.GameId, previous, step, choice: null, ct)
                ?? throw new InvalidOperationException("Removing a member requires the current history head.");
            attempt.Outcome = new RemovalOutcome(Game: game, Previous: previous, Committed: committed);
            await transaction.CommitAsync(CancellationToken.None);
            return attempt.Outcome;
        }
        catch
        {
            db.ChangeTracker.Clear();
            throw;
        }
    }

    private async Task<bool> RemovalWasCommitted(Guid gameId, string member, RemovalAttempt attempt)
    {
        var outcome = attempt.Outcome;
        if (outcome?.Game is null || outcome.Committed is null)
            return false;
        var game = await db
            .Games.AsNoTracking()
            .Where(g => g.Id == gameId)
            .Select(g => new
            {
                g.IntendedPlayersCount,
                MemberCount = g.Members.Count,
                HasTarget = g.Members.Any(m => m.UserId == member),
            })
            .SingleOrDefaultAsync(CancellationToken.None);
        var verified =
            game is not null
            && !game.HasTarget
            && game.IntendedPlayersCount == outcome.Game.IntendedPlayersCount
            && await db
                .GameSteps.AsNoTracking()
                .AnyAsync(
                    s =>
                        s.GameId == gameId
                        && s.Version == outcome.Committed.Version
                        && s.IsIrreversible
                        && s.Actor == null
                        && s.Action == null,
                    CancellationToken.None
                );
        if (verified)
            attempt.Outcome = outcome with { VerifiedMemberCount = game!.MemberCount };
        return verified;
    }

    private async Task<bool> RevokeMember(Guid gameId, string member)
    {
        var session = sessions.Find(gameId);
        if (session is null || !session.Connections.TryGetValue(member, out var ids))
            return false;
        try
        {
            await hub.Clients.Group(GameHub.GetMemberGroupName(gameId, member)).Exit(ExitReason.NotAMember);
        }
        catch (Exception error)
        {
            LogTransportFailure(logger, gameId, member, "Exit", error);
        }
        foreach (var id in ids)
            await RevokeConnection(new GameConnection(gameId, member, id));
        return true;
    }

    private async Task RevokeConnection(GameConnection connection)
    {
        sessions.Revoke(connection, out var abort);
        sessions.Leave(connection.GameId, connection.UserId, connection.ConnectionId, timeProvider.GetUtcNow());
        var gameRemoved = await RemoveFromGroup(connection, connection.GameId.ToString());
        var memberRemoved = await RemoveFromGroup(
            connection,
            GameHub.GetMemberGroupName(connection.GameId, connection.UserId)
        );
        if (!gameRemoved || !memberRemoved)
            abort?.Invoke();
    }

    private async Task<bool> RemoveFromGroup(GameConnection connection, string group)
    {
        try
        {
            await hub.Groups.RemoveFromGroupAsync(connection.ConnectionId, group);
            return true;
        }
        catch (Exception error)
        {
            LogTransportFailure(logger, connection.GameId, connection.UserId, "RemoveGroup", error);
            return false;
        }
    }

    [LoggerMessage(LogLevel.Warning, "Game {GameId} user {UserId}: NotAMember")]
    private static partial void LogAdmissionRefused(ILogger logger, Guid gameId, string userId);

    [LoggerMessage(LogLevel.Debug, "Game {GameId} user {UserId}: AlreadyAdmitted")]
    private static partial void LogAlreadyConnected(ILogger logger, Guid gameId, string userId);

    [LoggerMessage(LogLevel.Information, "Game {GameId} user {UserId}: Connected")]
    private static partial void LogMemberConnected(ILogger logger, Guid gameId, string userId);

    [LoggerMessage(LogLevel.Debug, "Game {GameId} user {UserId}: AlreadyDisconnected")]
    private static partial void LogAlreadyDisconnected(ILogger logger, Guid gameId, string userId);

    [LoggerMessage(LogLevel.Information, "Game {GameId} user {UserId}: Disconnected")]
    private static partial void LogMemberDisconnected(ILogger logger, Guid gameId, string userId);

    [LoggerMessage(LogLevel.Warning, "Game {GameId} user {UserId}: NotAdmitted")]
    private static partial void LogCommandRefusedNotAdmitted(ILogger logger, Guid gameId, string userId);

    [LoggerMessage(LogLevel.Warning, "User {UserId} is no longer a member of game {GameId}")]
    private static partial void LogCommandRefusedNotMember(ILogger logger, Guid gameId, string userId);

    [LoggerMessage(LogLevel.Debug, "Game {GameId} user {UserId}: MembersServed")]
    private static partial void LogMembersServed(ILogger logger, Guid gameId, string userId);

    [LoggerMessage(LogLevel.Information, "Game {GameId} user {UserId}: MemberCountChanged")]
    private static partial void LogMemberCountChanged(ILogger logger, Guid gameId, string userId);

    [LoggerMessage(LogLevel.Debug, "Game {GameId} user {UserId}: TargetMissing")]
    private static partial void LogRemovalTargetMissing(ILogger logger, Guid gameId, string userId);

    [LoggerMessage(LogLevel.Information, "Game {GameId} user {UserId}: Removed")]
    private static partial void LogMemberRemoved(ILogger logger, Guid gameId, string userId);

    [LoggerMessage(LogLevel.Information, "Game {GameId} user {UserId}: BelowMemberCount")]
    private static partial void LogMemberCountRefused(ILogger logger, Guid gameId, string userId);

    [LoggerMessage(LogLevel.Information, "Game {GameId} user {UserId}: LastMember")]
    private static partial void LogRemovalRefusedLastMember(ILogger logger, Guid gameId, string userId);

    [LoggerMessage(LogLevel.Warning, "Transport operation {Operation} failed for user {UserId} in game {GameId}")]
    private static partial void LogTransportFailure(
        ILogger logger,
        Guid gameId,
        string userId,
        string operation,
        Exception error
    );

    [LoggerMessage(LogLevel.Debug, "Creation replay for game {GameId} preserved history at version {Version}")]
    private static partial void LogHistoryAlreadyAdvanced(ILogger logger, Guid gameId, int version);

    [LoggerMessage(LogLevel.Information, "User {UserId} created game {GameId}")]
    private static partial void LogGameCreated(ILogger logger, Guid gameId, string userId);

    [LoggerMessage(LogLevel.Debug, "User {UserId} repeated an idempotency key; returned existing game {GameId}")]
    private static partial void LogGameCreationReplayed(ILogger logger, Guid gameId, string userId);

    [LoggerMessage(LogLevel.Information, "User {UserId} could not join: invite code matches no live session")]
    private static partial void LogJoinRefusedUnknownCode(ILogger logger, string userId);

    [LoggerMessage(
        LogLevel.Warning,
        "User {UserId} could not join game {GameId}: the session is live but the game is gone"
    )]
    private static partial void LogJoinRefusedGameMissing(ILogger logger, Guid gameId, string userId);

    [LoggerMessage(
        LogLevel.Information,
        "User {UserId} could not join game {GameId}: all {IntendedPlayersCount} seats are taken"
    )]
    private static partial void LogJoinRefusedGameFull(
        ILogger logger,
        Guid gameId,
        string userId,
        int intendedPlayersCount
    );

    [LoggerMessage(LogLevel.Debug, "User {UserId} redeemed a code for game {GameId} they already belong to")]
    private static partial void LogJoinedAlreadyMember(ILogger logger, Guid gameId, string userId);

    [LoggerMessage(LogLevel.Information, "User {UserId} joined game {GameId}")]
    private static partial void LogMemberJoined(ILogger logger, Guid gameId, string userId);
}
