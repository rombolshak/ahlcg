using Ahlcg.ApiService.IntegrationTests.Fixture;
using Ahlcg.ApiService.IntegrationTests.Games.State;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Tablier.Data;
using Tablier.Engine.Execution.Contracts;
using Tablier.Games;

namespace Ahlcg.ApiService.IntegrationTests.Engine.Execution;

[Collection(AppCollection.Name)]
public class GameMembershipTests(AppFixture fixture) : GameExecutionTestSetup(fixture)
{
    [Fact]
    public async Task Join_HistorySaveFails_RollsBackMembershipAndPublishesNoInviteChange()
    {
        await using var run = await StartGame();
        run.Failure.FailAppend = true;

        await Assert.ThrowsAsync<InvalidOperationException>(() => run.Engine.Join(run.Joiner, run.Code));

        await using var reader = Fixture.CreateDbContext();
        Assert.False(await reader.GameMembers.AnyAsync(m => m.GameId == run.GameId && m.UserId == run.Joiner));
        Assert.False(await reader.GameSteps.AnyAsync(s => s.GameId == run.GameId));
        Assert.Equal(run.Code, run.Sessions.Find(run.GameId)!.InviteCode);
    }

    [Fact]
    public async Task Join_CommitRetries_DiscardsUncommittedMembershipAndCommitsOneHistoryStep()
    {
        await using var run = await StartGame();
        var attemptsBeforeJoin = run.Failure.CommitAttempts;
        run.Failure.FailCommit = true;

        var result = await run.Engine.Join(run.Joiner, run.Code);

        Assert.IsType<JoinGameResult.Joined>(result.Value);
        Assert.Equal(attemptsBeforeJoin + 3, run.Failure.CommitAttempts);
        await using var reader = Fixture.CreateDbContext();
        Assert.Single(
            await reader.GameMembers.Where(m => m.GameId == run.GameId && m.UserId == run.Joiner).ToListAsync()
        );
        var steps = await reader.GameSteps.Where(s => s.GameId == run.GameId).OrderBy(s => s.Version).ToListAsync();
        Assert.Equal([1, 2], steps.Select(step => step.Version));
        Assert.True(steps[0].IsIrreversible);
        Assert.Empty(steps[0].Checkpoints);
        Assert.False(steps[1].IsIrreversible);
        Assert.Equal([$"turn:{run.Connection.UserId}"], steps[1].Checkpoints);
        Assert.Null(run.Sessions.Find(run.GameId)!.InviteCode);
    }

    [Fact]
    public async Task Join_CommitAcknowledgementFails_RecognizesTheSingleCommittedStep()
    {
        await using var run = await StartGame();
        run.Failure.FailAfterCommit = true;

        var result = await run.Engine.Join(run.Joiner, run.Code);

        Assert.IsType<JoinGameResult.Joined>(result.Value);
        await using var reader = Fixture.CreateDbContext();
        Assert.Equal(2, await reader.GameSteps.CountAsync(step => step.GameId == run.GameId));
        Assert.Single(
            await reader
                .GameMembers.Where(member => member.GameId == run.GameId && member.UserId == run.Joiner)
                .ToListAsync()
        );
    }

    [Fact]
    public async Task Join_VerificationFails_RebuildsCommittedRosterOnNextRead()
    {
        await using var run = await StartGame();
        var before = await run.GetSnapshot(run.Connection);
        Assert.NotNull(before);
        var resets = run.Clients.Resets;
        run.Failure.FailAfterCommit = true;
        run.Failure.AfterCommit = () =>
        {
            run.Commands.RejectReads = true;
            return Task.CompletedTask;
        };

        await Assert.ThrowsAsync<InvalidOperationException>(() => run.Engine.Join(run.Joiner, run.Code));
        Assert.Equal(resets + 1, run.Clients.Resets);
        run.Commands.RejectReads = false;
        var restored = await run.GetSnapshot(run.Connection);

        Assert.NotNull(restored);
        Assert.NotEqual(before.Envelope.SyncId, restored.Envelope.SyncId);
        Assert.Contains(restored.Envelope.Engine.Members, slot => slot.UserId == run.Joiner);
        Assert.Equal(2, restored.Envelope.Engine.GameVersion);
        Assert.Null(restored.Envelope.Engine.InviteCode);
    }

    [Fact]
    public async Task RemoveMember_VerificationFails_RebuildsCommittedRosterOnNextRead()
    {
        await using var run = await StartGame();
        var game = await run.Db.Games.SingleAsync(g => g.Id == run.GameId);
        game.IntendedPlayersCount = 3;
        await run.Db.SaveChangesAsync();
        Assert.IsType<JoinGameResult.Joined>((await run.Engine.Join(run.Joiner, run.Code)).Value);
        var before = await run.GetSnapshot(run.Connection);
        Assert.NotNull(before);
        var resets = run.Clients.Resets;
        run.Failure.FailAfterCommit = true;
        run.Failure.AfterCommit = () =>
        {
            run.Commands.RejectReads = true;
            return Task.CompletedTask;
        };

        await Assert.ThrowsAsync<InvalidOperationException>(() => run.RemoveMember(run.Connection, run.Joiner));
        Assert.Equal(resets + 1, run.Clients.Resets);
        run.Commands.RejectReads = false;
        var restored = await run.GetSnapshot(run.Connection);

        Assert.NotNull(restored);
        Assert.NotEqual(before.Envelope.SyncId, restored.Envelope.SyncId);
        Assert.DoesNotContain(restored.Envelope.Engine.Members, slot => slot.UserId == run.Joiner);
        Assert.Equal(3, restored.Envelope.Engine.GameVersion);
        Assert.NotNull(restored.Envelope.Engine.InviteCode);
        Assert.Equal(before.Envelope.Engine.InviteCode, restored.Envelope.Engine.InviteCode);
    }

    [Fact]
    public async Task Join_VerifiedCommitAndCacheFailure_PublishesWithoutReconstruction()
    {
        await using var run = await StartGame();
        run.Cache.FailWrites = true;
        run.Failure.FailAfterCommit = true;
        run.Failure.AfterCommit = () =>
        {
            run.Commands.RejectReconstruction = true;
            return Task.CompletedTask;
        };

        var result = await run.Engine.Join(run.Joiner, run.Code);

        Assert.IsType<JoinGameResult.Joined>(result.Value);
        Assert.True(run.Commands.VerificationSnapshotRead);
        Assert.Equal(1, run.Clients.StateChanges);
        Assert.True(run.Cache.Removals > 0);
        await using var reader = Fixture.CreateDbContext();
        var step = await reader.GameSteps.SingleAsync(s => s.GameId == run.GameId);
        Assert.Equal(1, step.Version);
        Assert.True(step.IsIrreversible);
        Assert.Empty(step.Checkpoints);
    }

    [Fact]
    public async Task Join_CacheWriteFails_CommitsOneDurableStep()
    {
        await using var run = await StartGame();
        run.Cache.FailWrites = true;

        var result = await run.Engine.Join(run.Joiner, run.Code);

        Assert.IsType<JoinGameResult.Joined>(result.Value);
        await using var reader = Fixture.CreateDbContext();
        Assert.Equal(2, await reader.GameSteps.CountAsync(step => step.GameId == run.GameId));
        Assert.True(run.Cache.Removals > 0);
    }

    [Fact]
    public async Task RemoveMember_AfterCacheWriteAndEvictionFail_RebuildsInTransactionAndRestoresWarmReads()
    {
        await using var run = await StartGame();
        var snapshot = await run.GetSnapshot(run.Connection);
        Assert.NotNull(snapshot);
        var knownState = new KnownState(
            snapshot.Envelope.SyncId,
            snapshot.Envelope.Version,
            snapshot.Envelope.Engine.GameVersion
        );
        run.Cache.FailWrites = true;
        run.Cache.FailRemovals = true;
        Assert.IsType<JoinGameResult.Joined>((await run.Engine.Join(run.Joiner, run.Code)).Value);
        run.Cache.FailWrites = false;
        run.Cache.FailRemovals = false;

        Assert.Null(await run.Engine.RemoveMember(run.Connection, run.Joiner, knownState));

        await using var reader = Fixture.CreateDbContext();
        Assert.Equal(3, await reader.GameSteps.CountAsync(step => step.GameId == run.GameId));
        run.Commands.Commands.Clear();
        var restored = await run.GetSnapshot(run.Connection);
        Assert.NotNull(restored);
        Assert.Equal(3, restored.Envelope.Engine.GameVersion);
        Assert.Empty(run.Commands.Commands);
    }

    [Fact]
    public async Task Membership_CacheMiss_WritesAfterCommitBeforeNotifications()
    {
        await using var run = await StartGame();
        Assert.IsType<JoinGameResult.Joined>((await run.Engine.Join(run.Joiner, run.Code)).Value);
        Assert.Equal(["write", "state", "write", "state", "state"], run.Clients.Events);
        Assert.False(run.Cache.WroteInsideTransaction);

        var snapshot = await run.GetSnapshot(run.Connection);
        Assert.NotNull(snapshot);
        var knownState = new KnownState(
            snapshot.Envelope.SyncId,
            snapshot.Envelope.Version,
            snapshot.Envelope.Engine.GameVersion
        );
        run.Clients.Events.Clear();
        await run.Cache.Remove(run.GameId);
        Assert.Null(await run.Engine.RemoveMember(run.Connection, run.Joiner, knownState));
        Assert.Equal(["write", "state"], run.Clients.Events);
        Assert.False(run.Cache.WroteInsideTransaction);
    }

    [Fact]
    public async Task GetMemberState_IncompleteCachedValue_RebuildsFromHistory()
    {
        await using var run = await StartGame();
        Assert.NotNull(await run.GetSnapshot(run.Connection));
        var key = await GameStateCacheTests.FindCacheKey(run.Redis, run.GameId);
        await run.Redis.GetDatabase().StringSetAsync(key, "{}");

        Assert.NotNull(await run.GetSnapshot(run.Connection));

        var restored = await run.Cache.Read(run.GameId);
        Assert.NotNull(restored);
        Assert.Equal(1, restored.Engine.GameVersion);
    }

    [Fact]
    public async Task Join_CommitRetries_ReloadsCapacityBeforeAdmittingMember()
    {
        await using var run = await StartGame();
        run.Failure.FailCommit = true;
        run.Failure.BeforeRollback = async () =>
        {
            await using var writer = Fixture.CreateDbContext();
            await writer
                .Games.Where(game => game.Id == run.GameId)
                .ExecuteUpdateAsync(setters => setters.SetProperty(game => game.IntendedPlayersCount, 1));
        };

        var result = await run.Engine.Join(run.Joiner, run.Code);

        Assert.IsType<JoinGameResult.GameFull>(result.Value);
        await using var reader = Fixture.CreateDbContext();
        Assert.False(
            await reader.GameMembers.AnyAsync(member => member.GameId == run.GameId && member.UserId == run.Joiner)
        );
        Assert.False(await reader.GameSteps.AnyAsync(step => step.GameId == run.GameId));
        Assert.Equal(run.Code, run.Sessions.Find(run.GameId)!.InviteCode);
    }

    [Fact]
    public async Task RemoveMember_HistorySaveFails_RollsBackMembershipAndCapacity()
    {
        await using var run = await StartGame();
        Assert.IsType<JoinGameResult.Joined>((await run.Engine.Join(run.Joiner, run.Code)).Value);
        run.Failure.FailAppend = true;

        await Assert.ThrowsAsync<InvalidOperationException>(() => run.RemoveMember(run.Connection, run.Joiner));

        await using var reader = Fixture.CreateDbContext();
        Assert.True(await reader.GameMembers.AnyAsync(m => m.GameId == run.GameId && m.UserId == run.Joiner));
        Assert.Equal(
            2,
            await reader.Games.Where(g => g.Id == run.GameId).Select(g => g.IntendedPlayersCount).SingleAsync()
        );
        Assert.Equal(2, await reader.GameSteps.CountAsync(s => s.GameId == run.GameId));
    }

    [Fact]
    public async Task RemoveMember_CommitRetries_CommitsOneIrreversibleStep()
    {
        await using var run = await StartGame();
        Assert.IsType<JoinGameResult.Joined>((await run.Engine.Join(run.Joiner, run.Code)).Value);
        run.Failure.FailCommit = true;

        Assert.Null(await run.RemoveMember(run.Connection, run.Joiner));

        await using var reader = Fixture.CreateDbContext();
        Assert.False(await reader.GameMembers.AnyAsync(m => m.GameId == run.GameId && m.UserId == run.Joiner));
        Assert.Equal(
            1,
            await reader.Games.Where(g => g.Id == run.GameId).Select(g => g.IntendedPlayersCount).SingleAsync()
        );
        var steps = await reader.GameSteps.Where(s => s.GameId == run.GameId).OrderBy(s => s.Version).ToListAsync();
        Assert.Equal(3, steps.Count);
        Assert.True(steps[2].IsIrreversible);
    }

    [Fact]
    public async Task RemoveMember_VerifiedCommitAndCacheFailure_PublishesWithoutReconstruction()
    {
        await using var run = await StartGame();
        Assert.IsType<JoinGameResult.Joined>((await run.Engine.Join(run.Joiner, run.Code)).Value);
        run.Clients.StateChanges = 0;
        run.Cache.FailWrites = true;
        run.Failure.FailAfterCommit = true;
        run.Failure.AfterCommit = () =>
        {
            run.Commands.RejectReconstruction = true;
            return Task.CompletedTask;
        };

        Assert.Null(await run.RemoveMember(run.Connection, run.Joiner));

        Assert.True(run.Commands.VerificationSnapshotRead);
        Assert.Equal(1, run.Clients.StateChanges);
        Assert.True(run.Cache.Removals > 0);
    }

    [Fact]
    public async Task RemoveMember_SelfRemoval_CommitsBeforeExit()
    {
        await using var run = await StartGame();
        Assert.IsType<JoinGameResult.Joined>((await run.Engine.Join(run.Joiner, run.Code)).Value);
        var committedBeforeExit = false;
        run.Clients.BeforeExit = async () =>
        {
            await using var db = Fixture.CreateDbContext();
            committedBeforeExit =
                !await db.GameMembers.AnyAsync(m => m.GameId == run.GameId && m.UserId == run.Connection.UserId)
                && await db.GameSteps.AnyAsync(s => s.GameId == run.GameId && s.Version == 3 && s.IsIrreversible);
        };

        Assert.Null(await run.RemoveMember(run.Connection, run.Connection.UserId));

        Assert.True(committedBeforeExit);
        Assert.Equal(1, run.Clients.Exits);
        Assert.False(run.Sessions.IsAdmitted(run.Connection));
        await using var reader = Fixture.CreateDbContext();
        Assert.False(
            await reader.GameMembers.AnyAsync(m => m.GameId == run.GameId && m.UserId == run.Connection.UserId)
        );
        Assert.True(await reader.GameMembers.AnyAsync(m => m.GameId == run.GameId && m.UserId == run.Joiner));
        var step = await reader.GameSteps.SingleAsync(s => s.GameId == run.GameId && s.Version == 3);
        Assert.True(step.IsIrreversible);
    }

    [Fact]
    public async Task RemoveMember_CommitAcknowledgementFails_CompletesRevocationOnce()
    {
        await using var run = await StartGame();
        var game = await run.Db.Games.SingleAsync(g => g.Id == run.GameId);
        game.IntendedPlayersCount = 3;
        await run.Db.SaveChangesAsync();
        Assert.IsType<JoinGameResult.Joined>((await run.Engine.Join(run.Joiner, run.Code)).Value);
        var oldCode = run.Sessions.Find(run.GameId)!.InviteCode;
        var first = new GameConnection(run.GameId, run.Joiner, "tab-1");
        var second = new GameConnection(run.GameId, run.Joiner, "tab-2");
        foreach (var tab in new[] { first, second })
        {
            run.Sessions.Admit(tab, () => { });
            run.Sessions.Join(run.GameId, run.Joiner, tab.ConnectionId, DateTimeOffset.UtcNow);
        }
        run.Clients.StateChanges = 0;
        run.Clients.Exits = 0;
        run.Failure.FailAfterCommit = true;

        Assert.Null(await run.RemoveMember(run.Connection, run.Joiner));

        await using var reader = Fixture.CreateDbContext();
        Assert.False(await reader.GameMembers.AnyAsync(m => m.GameId == run.GameId && m.UserId == run.Joiner));
        Assert.Equal(
            2,
            await reader.Games.Where(g => g.Id == run.GameId).Select(g => g.IntendedPlayersCount).SingleAsync()
        );
        var steps = await reader.GameSteps.Where(s => s.GameId == run.GameId).OrderBy(s => s.Version).ToListAsync();
        Assert.Equal(3, steps.Count);
        Assert.True(steps[2].IsIrreversible);
        Assert.Equal(3, (await run.GetSnapshot(run.Connection))!.Envelope.Engine.GameVersion);
        Assert.Null(await run.Engine.GetMembers(first));
        Assert.Null(await run.GetSnapshot(first));
        Assert.Equal(-1, await run.Execute(second, "shared:inc"));
        Assert.Equal(MemberCommandRefusal.NotAMember, await run.SetMemberCount(first, 2));
        Assert.Equal(4, run.Groups.Removals.Count);
        Assert.Equal(1, run.Clients.StateChanges);
        Assert.Equal(1, run.Clients.Exits);
        Assert.All(new[] { first, second }, tab =>
        {
            Assert.Contains((tab.ConnectionId, run.GameId.ToString()), run.Groups.Removals);
            Assert.Contains(
                (tab.ConnectionId, GameHub.GetMemberGroupName(run.GameId, run.Joiner)),
                run.Groups.Removals
            );
        });
        Assert.NotNull(oldCode);
        Assert.Null(run.Sessions.FindByInviteCode(oldCode));
        var replacement = run.Sessions.Find(run.GameId)!.InviteCode;
        Assert.NotNull(replacement);
        Assert.NotEqual(oldCode, replacement);
        Assert.Equal(run.GameId, run.Sessions.FindByInviteCode(replacement));
    }

    [Fact]
    public async Task RemoveMember_LostAcknowledgementAndGuestDeleted_VerifiesAndRotatesUsingCurrentCount()
    {
        await using var run = await StartGame();
        var game = await run.Db.Games.SingleAsync(g => g.Id == run.GameId);
        game.IntendedPlayersCount = 4;
        var guest = Guid.NewGuid().ToString();
        run.Db.Users.Add(new AppUser { Id = guest, UserName = guest });
        await run.Db.SaveChangesAsync();
        Assert.IsType<JoinGameResult.Joined>((await run.Engine.Join(run.Joiner, run.Code)).Value);
        Assert.IsType<JoinGameResult.Joined>((await run.Engine.Join(guest, run.Code)).Value);
        var oldCode = run.Sessions.Find(run.GameId)!.InviteCode!;
        var first = new GameConnection(run.GameId, run.Joiner, "tab-1");
        var second = new GameConnection(run.GameId, run.Joiner, "tab-2");
        foreach (var tab in new[] { first, second })
        {
            run.Sessions.Admit(tab, () => { });
            run.Sessions.Join(run.GameId, run.Joiner, tab.ConnectionId, DateTimeOffset.UtcNow);
        }
        run.Clients.StateChanges = 0;
        run.Clients.Exits = 0;
        run.Failure.AfterCommit = async () =>
        {
            await using var db = Fixture.CreateDbContext();
            await db.Users.Where(u => u.Id == guest).ExecuteDeleteAsync();
        };
        run.Failure.FailAfterCommit = true;

        Assert.Null(await run.RemoveMember(run.Connection, run.Joiner));

        await using var reader = Fixture.CreateDbContext();
        Assert.Single(await reader.GameMembers.Where(m => m.GameId == run.GameId).ToListAsync());
        Assert.Equal(
            3,
            await reader.Games.Where(g => g.Id == run.GameId).Select(g => g.IntendedPlayersCount).SingleAsync()
        );
        var steps = await reader.GameSteps.Where(s => s.GameId == run.GameId).OrderBy(s => s.Version).ToListAsync();
        Assert.Equal(4, steps.Count);
        Assert.True(steps[3].IsIrreversible);
        Assert.Null(await run.Engine.GetMembers(first));
        Assert.Null(await run.Engine.GetMembers(second));
        Assert.Equal(4, run.Groups.Removals.Count);
        Assert.Equal(1, run.Clients.Exits);
        Assert.Equal(2, run.Clients.StateChanges);
        Assert.Null(run.Sessions.FindByInviteCode(oldCode));
        var replacement = run.Sessions.Find(run.GameId)!.InviteCode;
        Assert.NotNull(replacement);
        Assert.NotEqual(oldCode, replacement);
        Assert.Equal(run.GameId, run.Sessions.FindByInviteCode(replacement));
    }
}
