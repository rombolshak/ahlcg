using System.Diagnostics.Metrics;
using System.Text.Json;
using Ahlcg.ApiService.IntegrationTests.Fixture;
using Ahlcg.Rules.Fixture;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Tablier.Contract;
using Tablier.Engine.Execution.Contracts;
using Tablier.Engine.History;
using Tablier.Telemetry;

namespace Ahlcg.ApiService.IntegrationTests.Engine.Execution;

[Collection(AppCollection.Name)]
public class GameRewindTests(AppFixture fixture) : GameExecutionTestSetup(fixture)
{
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
        await using var reader = Fixture.CreateDbContext();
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
        Assert.Equal(2, pending.Engine.Rewind.Proposal.RequiredVoterIds.Count);
        Assert.Contains(run.Connection.UserId, pending.Engine.Rewind.Proposal.RequiredVoterIds);
        Assert.Contains(run.Joiner, pending.Engine.Rewind.Proposal.RequiredVoterIds);
        Assert.Equal([run.Connection.UserId], pending.Engine.Rewind.Proposal.ApprovedVoterIds);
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
        await using (var db = Fixture.CreateDbContext())
            await db.GameMembers.Where(m => m.GameId == run.GameId && m.UserId == run.Joiner).ExecuteDeleteAsync();

        Assert.False(
            await run.Engine.AnswerRewind(
                guest,
                proposalId,
                approve: true,
                new KnownState(pending.SyncId, pending.Version, pending.Engine.GameVersion)
            )
        );

        await using var reader = Fixture.CreateDbContext();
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

        await using var reader = Fixture.CreateDbContext();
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
        await using var writer = Fixture.CreateDbContext();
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
            await using var reader = Fixture.CreateDbContext();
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
}
