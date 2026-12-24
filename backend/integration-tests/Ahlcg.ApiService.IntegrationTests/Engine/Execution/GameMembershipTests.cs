using System.Data.Common;
using System.Diagnostics.Metrics;
using System.Text.Json;
using Ahlcg.ApiService.IntegrationTests.Fixture;
using Ahlcg.ApiService.IntegrationTests.Games.State;
using Ahlcg.Rules.Fixture;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Npgsql;
using StackExchange.Redis;
using Tablier.Contract;
using Tablier.Data;
using Tablier.Engine;
using Tablier.Engine.Execution;
using Tablier.Engine.Execution.Contracts;
using Tablier.Engine.Execution.Envelopes;
using Tablier.Engine.History;
using Tablier.Games;
using Tablier.Games.Sessions;
using Tablier.Games.State;
using Tablier.Telemetry;

namespace Ahlcg.ApiService.IntegrationTests.Engine.Execution;

[Collection(AppCollection.Name)]
public class GameMembershipTests(AppFixture fixture)
{
    [Fact]
    public async Task Join_HistorySaveFails_RollsBackMembershipAndPublishesNoInviteChange()
    {
        await using var run = await StartGame();
        run.Failure.FailAppend = true;

        await Assert.ThrowsAsync<InvalidOperationException>(() => run.Engine.Join(run.Joiner, run.Code));

        await using var reader = fixture.CreateDbContext();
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
        await using var reader = fixture.CreateDbContext();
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
        await using var reader = fixture.CreateDbContext();
        Assert.Equal(2, await reader.GameSteps.CountAsync(step => step.GameId == run.GameId));
        Assert.Single(
            await reader
                .GameMembers.Where(member => member.GameId == run.GameId && member.UserId == run.Joiner)
                .ToListAsync()
        );
    }

    [Fact]
    public async Task RequestRewind_CommitAcknowledgementFails_ProbesWithoutReplayingAndKeepsProposal()
    {
        await using var run = await StartGame();
        Assert.True(await run.Execute(run.Connection, FixtureActions.SharedIncrement) > 0);
        Assert.True(await run.Execute(run.Connection, FixtureActions.SharedIncrement) > 0);
        var source = await run.GetSnapshot(run.Connection);
        Assert.NotNull(source);
        var before = source.Envelope;
        var known = new KnownState(before.SyncId, before.Version, before.Engine.GameVersion);
        run.Failure.FailAfterCommit = true;

        Assert.True(await run.Engine.RequestRewind(run.Connection, "undo", known));

        var after = await run.GetSnapshot(run.Connection);
        Assert.NotNull(after);
        Assert.Equal(before.Engine.GameVersion + 1, after.Envelope.Engine.GameVersion);
        Assert.Equal("rewound", after.Envelope.Engine.Rewind.Proposal!.Status);
        Assert.Equal(before.SyncId, after.Envelope.SyncId);
        await using var reader = fixture.CreateDbContext();
        Assert.Single(
            await reader
                .GameSteps.Where(s =>
                    s.GameId == run.GameId && s.Version == before.Engine.GameVersion + 1 && s.RestoredVersion != null
                )
                .ToListAsync()
        );
    }

    [Fact]
    public async Task RequestRewind_CacheLoss_DropsProposalWithoutInventingOutcome()
    {
        var proposalDurations = new List<(double Value, string? Status)>();
        using var listener = ListenToProposalDurations(proposalDurations);
        await using var run = await StartGame();
        Assert.IsType<JoinGameResult.Joined>((await run.Engine.Join(run.Joiner, run.Code)).Value);
        var guest = new GameConnection(run.GameId, run.Joiner, "guest");
        run.Sessions.Admit(guest, () => { });
        run.Sessions.Join(run.GameId, run.Joiner, guest.ConnectionId, DateTimeOffset.UtcNow);
        for (var i = 0; i < 3; i++)
            Assert.True(await run.Execute(run.Connection, FixtureActions.SharedIncrement) > 0);
        Assert.True(await run.Execute(run.Connection, $"{FixtureActions.DelegatePrefix}{run.Joiner}") > 0);
        Assert.True(await run.Execute(guest, FixtureActions.SecretIncrement) > 0);
        var source = await run.GetSnapshot(run.Connection);
        Assert.NotNull(source);
        var envelope = source.Envelope;
        var known = new KnownState(envelope.SyncId, envelope.Version, envelope.Engine.GameVersion);
        Assert.True(await run.Engine.RequestRewind(run.Connection, $"turn:{run.Connection.UserId}", known));
        var pending = (await run.GetSnapshot(run.Connection))!.Envelope;
        Assert.Equal("pending", pending.Engine.Rewind.Proposal!.Status);
        Assert.True(
            await run.Engine.AnswerRewind(
                run.Connection,
                pending.Engine.Rewind.Proposal.Id,
                approve: false,
                new KnownState(pending.SyncId, pending.Version, pending.Engine.GameVersion)
            )
        );
        var rejected = (await run.GetSnapshot(run.Connection))!.Envelope;
        Assert.Equal("rejected", rejected.Engine.Rewind.Proposal!.Status);
        Assert.True(
            await run.Engine.RequestRewind(
                run.Connection,
                $"turn:{run.Connection.UserId}",
                new KnownState(rejected.SyncId, rejected.Version, rejected.Engine.GameVersion)
            )
        );

        await run.Cache.Remove(run.GameId);
        var rebuilt = await run.GetSnapshot(run.Connection);

        Assert.NotNull(rebuilt);
        Assert.Null(rebuilt.Envelope.Engine.Rewind.Proposal);
        Assert.Equal(envelope.Engine.GameVersion, rebuilt.Envelope.Engine.GameVersion);
        var duration = Assert.Single(proposalDurations);
        Assert.Equal("rejected", duration.Status);
        Assert.True(duration.Value >= 0);
    }

    [Fact]
    public async Task AnswerRewind_DeletedRosterMember_RefusesBeforeAppend()
    {
        await using var run = await StartGame();
        Assert.IsType<JoinGameResult.Joined>((await run.Engine.Join(run.Joiner, run.Code)).Value);
        var guest = new GameConnection(run.GameId, run.Joiner, "guest");
        run.Sessions.Admit(guest, () => { });
        run.Sessions.Join(run.GameId, run.Joiner, guest.ConnectionId, DateTimeOffset.UtcNow);
        for (var i = 0; i < 3; i++)
            Assert.True(await run.Execute(run.Connection, FixtureActions.SharedIncrement) > 0);
        Assert.True(await run.Execute(run.Connection, $"{FixtureActions.DelegatePrefix}{run.Joiner}") > 0);
        Assert.True(await run.Execute(guest, FixtureActions.SecretIncrement) > 0);
        var source = (await run.GetSnapshot(run.Connection))!.Envelope;
        var known = new KnownState(source.SyncId, source.Version, source.Engine.GameVersion);
        Assert.True(await run.Engine.RequestRewind(run.Connection, $"turn:{run.Connection.UserId}", known));
        var pending = (await run.GetSnapshot(guest))!.Envelope;
        var proposalId = pending.Engine.Rewind.Proposal!.Id;
        await using (var db = fixture.CreateDbContext())
            await db.GameMembers.Where(m => m.GameId == run.GameId && m.UserId == run.Joiner).ExecuteDeleteAsync();

        Assert.False(
            await run.Engine.AnswerRewind(
                guest,
                proposalId,
                approve: true,
                new KnownState(pending.SyncId, pending.Version, pending.Engine.GameVersion)
            )
        );

        await using var reader = fixture.CreateDbContext();
        Assert.False(
            await reader.GameSteps.AnyAsync(s => s.GameId == run.GameId && s.Version > source.Engine.GameVersion)
        );
    }

    [Fact]
    public async Task RequestRewind_CacheWriteFailsAfterCommit_ReturnsSuccess()
    {
        await using var run = await StartGame();
        Assert.True(await run.Execute(run.Connection, FixtureActions.SharedIncrement) > 0);
        Assert.True(await run.Execute(run.Connection, FixtureActions.SharedIncrement) > 0);
        var source = (await run.GetSnapshot(run.Connection))!.Envelope;
        var known = new KnownState(source.SyncId, source.Version, source.Engine.GameVersion);
        run.Cache.FailWrites = true;

        Assert.True(await run.Engine.RequestRewind(run.Connection, "undo", known));

        await using var reader = fixture.CreateDbContext();
        Assert.Single(
            await reader
                .GameSteps.Where(s =>
                    s.GameId == run.GameId && s.Version == source.Engine.GameVersion + 1 && s.RestoredVersion != null
                )
                .ToListAsync()
        );
        Assert.True(run.Cache.Removals > 0);
    }

    [Fact]
    public async Task RequestRewind_NoVoters_RecordsRewindWithoutProposalLifetime()
    {
        var count = new List<long>();
        var durations = new List<double>();
        var proposalDurations = new List<double>();
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, observer) =>
        {
            if (
                instrument.Meter.Name == TablierMetrics.MeterName
                && instrument.Name.StartsWith("tablier.rewind.", StringComparison.Ordinal)
            )
                observer.EnableMeasurementEvents(instrument);
        };
        listener.SetMeasurementEventCallback<long>(
            (instrument, value, tags, _) =>
            {
                if (instrument.Name == "tablier.rewind.count")
                {
                    Assert.Empty(tags.ToArray());
                    count.Add(value);
                }
            }
        );
        listener.SetMeasurementEventCallback<double>(
            (instrument, value, tags, _) =>
            {
                if (instrument.Name == "tablier.rewind.duration")
                {
                    Assert.Empty(tags.ToArray());
                    durations.Add(value);
                }
                else if (instrument.Name == "tablier.rewind.proposal.duration")
                    proposalDurations.Add(value);
            }
        );
        listener.Start();
        await using var run = await StartGame();
        Assert.True(await run.Execute(run.Connection, FixtureActions.SharedIncrement) > 0);
        Assert.True(await run.Execute(run.Connection, FixtureActions.SharedIncrement) > 0);
        var source = (await run.GetSnapshot(run.Connection))!.Envelope;

        Assert.True(
            await run.Engine.RequestRewind(
                run.Connection,
                "undo",
                new KnownState(source.SyncId, source.Version, source.Engine.GameVersion)
            )
        );

        Assert.Equal(1, Assert.Single(count));
        Assert.True(Assert.Single(durations) >= 0);
        Assert.Empty(proposalDurations);
    }

    [Fact]
    public async Task RequestRewind_CommitProbeFails_RequestsResetAndDoesNotClaimSuccess()
    {
        await using var run = await StartGame();
        Assert.True(await run.Execute(run.Connection, FixtureActions.SharedIncrement) > 0);
        Assert.True(await run.Execute(run.Connection, FixtureActions.SharedIncrement) > 0);
        var source = (await run.GetSnapshot(run.Connection))!.Envelope;
        var known = new KnownState(source.SyncId, source.Version, source.Engine.GameVersion);
        var resets = run.Clients.Resets;
        run.Failure.FailAfterCommit = true;
        run.Failure.AfterCommit = () =>
        {
            run.Commands.RejectReads = true;
            return Task.CompletedTask;
        };

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            run.Engine.RequestRewind(run.Connection, "undo", known)
        );

        Assert.Equal(resets + 1, run.Clients.Resets);
        run.Commands.RejectReads = false;
        var rebuilt = (await run.GetSnapshot(run.Connection))!.Envelope;
        Assert.NotEqual(source.SyncId, rebuilt.SyncId);
        Assert.Equal(source.Engine.GameVersion + 1, rebuilt.Engine.GameVersion);
        Assert.Null(rebuilt.Engine.Rewind.Proposal);
    }

    [Fact]
    public async Task RequestRewind_DestinationNeedsContinuation_PublishesBeforeNextCommit()
    {
        await using var run = await StartGame();
        Assert.NotNull(await run.GetSnapshot(run.Connection));
        await using var writer = fixture.CreateDbContext();
        var history = new GameHistory<FixtureState>(writer, NullLogger<GameHistory<FixtureState>>.Instance);
        var initial = (await history.LoadCurrent(run.GameId))!;
        var destination = initial.State with { ActionsRemaining = 0, TurnStartPending = true };
        var first = (
            await history.Append(
                run.GameId,
                initial.Version,
                initial.State,
                new StepResult<FixtureState>(destination, ["manual"]),
                choice: null
            )
        )!;
        var sourceState = initial.State with { Shared = 77 };
        var second = (
            await history.Append(
                run.GameId,
                first.Version,
                destination,
                new StepResult<FixtureState>(sourceState),
                choice: null
            )
        )!;
        await run.Cache.Remove(run.GameId);
        var source = (await run.GetSnapshot(run.Connection))!.Envelope;
        Assert.Equal(second.Version, source.Engine.GameVersion);
        var observations = new List<(int Head, FixtureState State)>();
        run.Clients.OnStateChanged = async _ =>
        {
            await using var reader = fixture.CreateDbContext();
            var head = await reader.GameSteps.Where(s => s.GameId == run.GameId).MaxAsync(s => s.Version);
            var cached = await run.Cache.Read(run.GameId);
            observations.Add((head, cached!.Game));
        };

        Assert.True(
            await run.Engine.RequestRewind(
                run.Connection,
                "manual",
                new KnownState(source.SyncId, source.Version, source.Engine.GameVersion)
            )
        );

        Assert.Equal(2, observations.Count);
        Assert.Equal(second.Version + 1, observations[0].Head);
        Assert.Equal(JsonSerializer.Serialize(destination), JsonSerializer.Serialize(observations[0].State));
        Assert.Equal(second.Version + 2, observations[1].Head);
        Assert.True(observations[1].State.ActionsRemaining > 0);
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
        await using var reader = fixture.CreateDbContext();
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
        await using var reader = fixture.CreateDbContext();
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

        await using var reader = fixture.CreateDbContext();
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
    public async Task GetMemberState_EvictionAndRewind_RebuildsAuthoritativeEnvelope()
    {
        await using var run = await StartGame();
        Assert.NotNull(await run.GetSnapshot(run.Connection));
        var first = await run.Cache.Read(run.GameId);
        Assert.NotNull(first);
        run.Commands.Commands.Clear();
        Assert.NotNull(await run.GetSnapshot(run.Connection));
        Assert.Empty(run.Commands.Commands);
        Assert.Equal(first.SyncId, (await run.Cache.Read(run.GameId))!.SyncId);
        await run.Cache.Remove(run.GameId);
        Assert.NotNull(await run.GetSnapshot(run.Connection));
        var rebuilt = await run.Cache.Read(run.GameId);
        Assert.NotNull(rebuilt);
        Assert.NotEqual(first.SyncId, rebuilt.SyncId);

        Assert.Equal(2, await run.Execute(run.Connection, FixtureActions.SharedIncrement));
        Assert.Equal(3, await run.Execute(run.Connection, FixtureActions.SharedIncrement));
        var history = new GameHistory<FixtureState>(run.Db, NullLogger<GameHistory<FixtureState>>.Instance);
        await history.Rewind(run.GameId, expectedVersion: 3, targetVersion: 2);
        await run.Cache.Remove(run.GameId);
        Assert.NotNull(await run.GetSnapshot(run.Connection));
        var rewound = await run.Cache.Read(run.GameId);
        var summary = await history.GetRewindSummary(run.GameId, version: 4);
        Assert.NotNull(rewound);
        Assert.NotEqual(rebuilt.SyncId, rewound.SyncId);
        Assert.Equal(4, rewound.Engine.GameVersion);
        Assert.Equal(1, rewound.Game.Shared);
        Assert.Equal(summary.LastAction, rewound.Engine.Rewind.LastAction);
        Assert.Equal(summary.Checkpoints, rewound.Engine.Rewind.Checkpoints);
    }

    [Fact]
    public async Task Join_CommitRetries_ReloadsCapacityBeforeAdmittingMember()
    {
        await using var run = await StartGame();
        run.Failure.FailCommit = true;
        run.Failure.BeforeRollback = async () =>
        {
            await using var writer = fixture.CreateDbContext();
            await writer
                .Games.Where(game => game.Id == run.GameId)
                .ExecuteUpdateAsync(setters => setters.SetProperty(game => game.IntendedPlayersCount, 1));
        };

        var result = await run.Engine.Join(run.Joiner, run.Code);

        Assert.IsType<JoinGameResult.GameFull>(result.Value);
        await using var reader = fixture.CreateDbContext();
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

        await using var reader = fixture.CreateDbContext();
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

        await using var reader = fixture.CreateDbContext();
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
            await using var db = fixture.CreateDbContext();
            committedBeforeExit =
                !await db.GameMembers.AnyAsync(m => m.GameId == run.GameId && m.UserId == run.Connection.UserId)
                && await db.GameSteps.AnyAsync(s => s.GameId == run.GameId && s.Version == 3 && s.IsIrreversible);
        };

        Assert.Null(await run.RemoveMember(run.Connection, run.Connection.UserId));

        Assert.True(committedBeforeExit);
        Assert.Equal(1, run.Clients.Exits);
        Assert.False(run.Sessions.IsAdmitted(run.Connection));
        await using var reader = fixture.CreateDbContext();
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

        await using var reader = fixture.CreateDbContext();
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
            await using var db = fixture.CreateDbContext();
            await db.Users.Where(u => u.Id == guest).ExecuteDeleteAsync();
        };
        run.Failure.FailAfterCommit = true;

        Assert.Null(await run.RemoveMember(run.Connection, run.Joiner));

        await using var reader = fixture.CreateDbContext();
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

    private static MeterListener ListenToProposalDurations(List<(double Value, string? Status)> durations)
    {
        var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, observer) =>
        {
            if (
                instrument.Meter.Name == TablierMetrics.MeterName
                && instrument.Name == "tablier.rewind.proposal.duration"
            )
                observer.EnableMeasurementEvents(instrument);
        };
        listener.SetMeasurementEventCallback<double>(
            (_, value, tags, _) =>
            {
                Assert.Equal(1, tags.Length);
                Assert.Equal("status", tags[0].Key);
                durations.Add((value, tags[0].Value as string));
            }
        );
        listener.Start();
        return listener;
    }

    private async Task<Run> StartGame()
    {
        var failure = new JoinFailure();
        var commands = new CommandRecorder();
        var options = new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseNpgsql(fixture.ConnectionString, postgres => postgres.EnableRetryOnFailure())
            .AddInterceptors(failure, commands)
            .Options;
        var db = new ApplicationDbContext(options);
        var owner = Guid.NewGuid().ToString();
        var joiner = Guid.NewGuid().ToString();
        db.Users.AddRange(new AppUser { Id = owner, UserName = owner }, new AppUser { Id = joiner, UserName = joiner });
        await db.SaveChangesAsync();
        var provider = CreateProvider();
        var sessions = new GameSessions(
            provider.GetRequiredService<IMeterFactory>(),
            NullLogger<GameSessions>.Instance
        );
        var hub = provider.GetRequiredService<IHubContext<GameHub, IGameClient>>();
        var groups = new RecordingGroups(hub.Groups);
        var clients = new RecordingClients(hub.Clients);
        var redis = await ConnectionMultiplexer.ConnectAsync(fixture.CacheConnectionString);
        var cache = new FailingCache(
            new GameStateCache<FixtureState>(redis, Options.Create(new GameStateCacheOptions())),
            db,
            clients
        );
        var engine = CreateEngine(
            db,
            cache,
            new RecordingHub(clients, groups),
            sessions,
            provider.GetRequiredService<IMeterFactory>()
        );
        var result = await engine.Create(owner, Guid.NewGuid().ToString(), JsonElement.Parse("{}"));
        var created = Assert.IsType<CreateGameResult.Created>(result.Value);
        created.Game.IntendedPlayersCount = 2;
        await db.SaveChangesAsync();
        sessions.Join(created.Game.Id, owner, "connection", DateTimeOffset.UtcNow);
        var connection = new GameConnection(created.Game.Id, owner, "connection");
        sessions.Admit(connection, () => { });
        var code = sessions.SyncInviteCode(created.Game.Id, memberCount: 1, intendedPlayersCount: 2)!.InviteCode!;
        return new Run(
            db,
            provider,
            engine,
            sessions,
            created.Game.Id,
            connection,
            joiner,
            code,
            failure,
            groups,
            clients,
            redis,
            cache,
            commands
        );
    }

    private static ServiceProvider CreateProvider()
    {
        var services = new ServiceCollection();
        services.AddLogging().AddMetrics();
        services.AddSignalR();
        return services.BuildServiceProvider();
    }

    private static IGameEngine CreateEngine(
        ApplicationDbContext db,
        IGameStateCache<FixtureState> cache,
        IHubContext<GameHub, IGameClient> hub,
        GameSessions sessions,
        IMeterFactory meterFactory
    )
    {
        var rules = CreateRules();
        var history = new GameHistory<FixtureState>(db, NullLogger<GameHistory<FixtureState>>.Instance);
        var gate = new GameMutationGate(sessions, NullLogger<GameMutationGate>.Instance);
        var projection = new MemberViewProjection<FixtureState, FixtureView>(
            rules.Processor,
            rules.Projector,
            Options.Create(new JsonHubProtocolOptions())
        );
        var envelopes = new GameEnvelopeCoordinator<FixtureConfiguration, FixtureState, FixtureView>(
            rules,
            history,
            cache,
            db,
            hub,
            projection,
            sessions,
            new GameEnvelopeRecovery(),
            new TablierMetrics(meterFactory),
            TimeProvider.System,
            NullLogger<GameEnvelopeCoordinator<FixtureConfiguration, FixtureState, FixtureView>>.Instance
        );
        var gameplay = new GameGameplay<FixtureConfiguration, FixtureState, FixtureView>(
            rules,
            history,
            gate,
            envelopes,
            projection,
            db,
            TimeProvider.System,
            new TablierMetrics(meterFactory),
            NullLogger<GameGameplay<FixtureConfiguration, FixtureState, FixtureView>>.Instance
        );
        var membership = new GameMembership<FixtureConfiguration, FixtureState, FixtureView>(
            rules,
            history,
            gate,
            db,
            hub,
            sessions,
            new GameMemberRevocation(sessions, hub, TimeProvider.System, NullLogger<GameMemberRevocation>.Instance),
            TimeProvider.System,
            gameplay,
            envelopes,
            NullLogger<GameMembership<FixtureConfiguration, FixtureState, FixtureView>>.Instance
        );
        return new MeteredGameEngine<FixtureConfiguration, FixtureState, FixtureView>(
            membership,
            gameplay,
            new TablierMetrics(meterFactory),
            TimeProvider.System
        );
    }

    private static GameRules<FixtureConfiguration, FixtureState, FixtureView> CreateRules() =>
        new(new FixtureConfigurator(), new FixtureStateProcessor(), new FixtureViewProjector());

    private sealed record Run(
        ApplicationDbContext Db,
        ServiceProvider Provider,
        IGameEngine Engine,
        GameSessions Sessions,
        Guid GameId,
        GameConnection Connection,
        string Joiner,
        string Code,
        JoinFailure Failure,
        RecordingGroups Groups,
        RecordingClients Clients,
        IConnectionMultiplexer Redis,
        FailingCache Cache,
        CommandRecorder Commands
    ) : IAsyncDisposable
    {
        public Task<MemberSnapshot?> GetSnapshot(GameConnection connection) =>
            Engine.GetSnapshot(connection, knownState: null);

        private async Task<KnownState> GetKnownState()
        {
            var snapshot = await GetSnapshot(Connection);
            Assert.NotNull(snapshot);
            var envelope = snapshot.Envelope;
            return new KnownState(envelope.SyncId, envelope.Version, envelope.Engine.GameVersion);
        }

        public async Task<MemberCommandRefusal?> RemoveMember(GameConnection connection, string member) =>
            await Engine.RemoveMember(connection, member, await GetKnownState());

        public async Task<MemberCommandRefusal?> SetMemberCount(GameConnection connection, int count) =>
            await Engine.SetMemberCount(connection, count, await GetKnownState());

        public async Task<int> Execute(GameConnection connection, string action) =>
            await Engine.Execute(connection, action, await GetKnownState());

        public async ValueTask DisposeAsync()
        {
            await Db.DisposeAsync();
            await Provider.DisposeAsync();
            await Redis.DisposeAsync();
        }
    }

    private sealed class CommandRecorder : DbCommandInterceptor
    {
        public List<string> Commands { get; } = [];
        public bool RejectReads { get; set; }
        public bool RejectReconstruction { get; set; }
        public bool VerificationSnapshotRead { get; private set; }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default
        )
        {
            Commands.Add(command.CommandText);
            if (RejectReads)
                throw new InvalidOperationException("Injected verification failure.");
            if (RejectReconstruction && command.CommandText.Contains("\"GameSnapshots\"", StringComparison.Ordinal))
            {
                if (VerificationSnapshotRead)
                    throw new InvalidOperationException("Unexpected reconstruction after verification.");
                VerificationSnapshotRead = true;
            }
            return ValueTask.FromResult(result);
        }
    }

    private sealed class FailingCache(
        IGameStateCache<FixtureState> inner,
        ApplicationDbContext db,
        RecordingClients clients
    ) : IGameStateCache<FixtureState>
    {
        public bool FailWrites { get; set; }
        public bool FailRemovals { get; set; }
        public int Removals { get; private set; }
        public bool WroteInsideTransaction { get; private set; }

        public Task<GameEnvelope<FixtureState>?> Read(Guid gameId, CancellationToken ct = default) =>
            inner.Read(gameId, ct);

        public Task Write(Guid gameId, GameEnvelope<FixtureState> state, CancellationToken ct = default)
        {
            WroteInsideTransaction |= db.Database.CurrentTransaction is not null;
            clients.Events.Add("write");
            return FailWrites
                ? throw new InvalidOperationException("Injected cache failure.")
                : inner.Write(gameId, state, ct);
        }

        public Task Remove(Guid gameId, CancellationToken ct = default)
        {
            Removals++;
            return FailRemovals
                ? throw new InvalidOperationException("Injected cache eviction failure.")
                : inner.Remove(gameId, ct);
        }
    }

    private sealed class RecordingHub(RecordingClients clients, RecordingGroups groups)
        : IHubContext<GameHub, IGameClient>
    {
        public IHubClients<IGameClient> Clients => clients;
        public IGroupManager Groups => groups;
    }

    private sealed class RecordingClients(IHubClients<IGameClient> inner) : IHubClients<IGameClient>
    {
        public int StateChanges { get; set; }
        public int Exits { get; set; }
        public int Resets { get; set; }
        public List<string> Events { get; } = [];
        public Func<Task>? BeforeExit { get; set; }
        public Func<EnvelopeDelta, Task>? OnStateChanged { get; set; }
        public IGameClient All => inner.All;

        public IGameClient AllExcept(IReadOnlyList<string> excludedConnectionIds) =>
            inner.AllExcept(excludedConnectionIds);

        public IGameClient Client(string connectionId) => inner.Client(connectionId);

        public IGameClient Clients(IReadOnlyList<string> connectionIds) => inner.Clients(connectionIds);

        public IGameClient Group(string groupName) => new RecordingClient(inner.Group(groupName), this);

        public IGameClient GroupExcept(string groupName, IReadOnlyList<string> excludedConnectionIds) =>
            inner.GroupExcept(groupName, excludedConnectionIds);

        public IGameClient Groups(IReadOnlyList<string> groupNames) => inner.Groups(groupNames);

        public IGameClient User(string userId) => inner.User(userId);

        public IGameClient Users(IReadOnlyList<string> userIds) => inner.Users(userIds);
    }

    private sealed class RecordingClient(IGameClient inner, RecordingClients recording) : IGameClient
    {
        public async Task EnvelopeChanged(EnvelopeDelta delta)
        {
            recording.StateChanges++;
            recording.Events.Add("state");
            if (recording.OnStateChanged is not null)
                await recording.OnStateChanged(delta);
            await inner.EnvelopeChanged(delta);
        }

        public Task ResetRequired()
        {
            recording.Resets++;
            return inner.ResetRequired();
        }

        public async Task Exit(ExitReason reason)
        {
            recording.Exits++;
            if (recording.BeforeExit is not null)
                await recording.BeforeExit();
            await inner.Exit(reason);
        }
    }

    private sealed class RecordingGroups(IGroupManager inner) : IGroupManager
    {
        public List<(string Connection, string Group)> Removals { get; } = [];

        public Task AddToGroupAsync(
            string connectionId,
            string groupName,
            CancellationToken cancellationToken = default
        ) => inner.AddToGroupAsync(connectionId, groupName, cancellationToken);

        public Task RemoveFromGroupAsync(
            string connectionId,
            string groupName,
            CancellationToken cancellationToken = default
        )
        {
            Removals.Add((connectionId, groupName));
            return inner.RemoveFromGroupAsync(connectionId, groupName, cancellationToken);
        }
    }

    private sealed class JoinFailure : DbTransactionInterceptor, ISaveChangesInterceptor
    {
        public bool FailAppend { get; set; }
        public bool FailCommit { get; set; }
        public bool FailAfterCommit { get; set; }
        public Func<Task>? AfterCommit { get; set; }
        public int CommitAttempts { get; private set; }
        public Func<Task>? BeforeRollback { get; set; }

        public override async Task TransactionCommittedAsync(
            DbTransaction transaction,
            TransactionEndEventData eventData,
            CancellationToken cancellationToken = default
        )
        {
            if (FailAfterCommit)
            {
                FailAfterCommit = false;
                if (AfterCommit is not null)
                    await AfterCommit();
                throw new PostgresException(
                    "Injected lost acknowledgement.",
                    "ERROR",
                    "ERROR",
                    PostgresErrorCodes.SerializationFailure
                );
            }
        }

        public ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default
        )
        {
            if (
                FailAppend
                && eventData.Context!.ChangeTracker.Entries<GameStep>().Any(entry => entry.State == EntityState.Added)
            )
                throw new InvalidOperationException("Injected history append failure.");
            return ValueTask.FromResult(result);
        }

        public override async ValueTask<InterceptionResult> TransactionCommittingAsync(
            DbTransaction transaction,
            TransactionEventData eventData,
            InterceptionResult result,
            CancellationToken cancellationToken = default
        )
        {
            CommitAttempts++;
            if (FailCommit)
            {
                FailCommit = false;
                if (BeforeRollback is not null)
                    await BeforeRollback();
                throw new PostgresException(
                    "Injected rollback.",
                    "ERROR",
                    "ERROR",
                    PostgresErrorCodes.SerializationFailure
                );
            }
            return result;
        }
    }
}
