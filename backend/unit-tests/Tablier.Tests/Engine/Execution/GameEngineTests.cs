using System.Diagnostics.Metrics;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.Metrics.Testing;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Tablier.Contract;
using Tablier.Data;
using Tablier.Engine;
using Tablier.Engine.Execution;
using Tablier.Engine.Execution.Contracts;
using Tablier.Engine.History;
using Tablier.Engine.History.Live;
using Tablier.Games;
using Tablier.Games.Sessions;
using Tablier.Games.State;
using Tablier.Telemetry;

namespace Tablier.Tests.Engine.Execution;

public class GameEngineTests
{
    private const string Member = "alice";
    private const string Increment = "inc";
    private const string Close = "close";
    private const string Leaver = "bob";

    private static readonly Guid GameId = Guid.NewGuid();
    private static readonly GameConnection Connection = new(GameId, Member, "connection");

    private static readonly IReadOnlySet<string> Alone = new HashSet<string>(StringComparer.Ordinal) { Member };

    private static readonly IReadOnlySet<string> Pair = new HashSet<string>(StringComparer.Ordinal) { Member, Leaver };

    private static readonly TestState Open = new(Counter: 0, IsOpen: true, Members: Alone);
    private static readonly TestState Closed = new(Counter: 0, IsOpen: false, Members: Alone);
    private static readonly TestState OpenPair = new(Counter: 0, IsOpen: true, Members: Pair);

    [Fact]
    public async Task Connect_UnknownMember_RefusesWithoutJoiningGroups()
    {
        var run = CreateRun(loads: [Open], appends: []);
        await run.AddGame(Member);
        var stranger = new GameConnection(GameId, Leaver, "stranger");

        Assert.False(await run.Engine.Connect(stranger, () => { }));

        Assert.False(run.Sessions.IsAdmitted(stranger));
        run.Groups.Verify(
            g => g.AddToGroupAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()),
            Times.Never
        );
    }

    [Fact]
    public async Task ConnectAndDisconnect_RepeatedCalls_AnnouncesPresenceOnlyOnce()
    {
        var run = CreateRun(loads: [Open], appends: []);
        await run.AddGame(Member);
        var connection = new GameConnection(GameId, Member, "new-connection");

        Assert.True(await run.Engine.Connect(connection, () => { }));
        Assert.True(await run.Engine.Connect(connection, () => { }));
        await run.Engine.Disconnect(connection);
        await run.Engine.Disconnect(connection);

        run.Client.Verify(c => c.MemberConnected(Member), Times.Once);
        run.Client.Verify(c => c.MemberDisconnected(Member), Times.Once);
        Assert.False(run.Sessions.IsAdmitted(connection));
    }

    [Fact]
    public async Task ConnectAndDisconnect_TwoTabs_AnnouncesFirstAndLastOnly()
    {
        var run = CreateRun(loads: [Open], appends: []);
        await run.AddGame(Member);
        var first = new GameConnection(GameId, Member, "first");
        var second = new GameConnection(GameId, Member, "second");

        Assert.True(await run.Engine.Connect(first, () => { }));
        Assert.True(await run.Engine.Connect(second, () => { }));
        await run.Engine.Disconnect(first);
        run.Client.Verify(c => c.MemberDisconnected(Member), Times.Never);
        await run.Engine.Disconnect(second);

        run.Client.Verify(c => c.MemberConnected(Member), Times.Once);
        run.Client.Verify(c => c.MemberDisconnected(Member), Times.Once);
    }

    [Fact]
    public async Task Disconnect_PersistenceAndPresenceFail_PreservesPersistenceErrorAndAttemptsPresenceOnce()
    {
        var run = CreateRun(loads: [Open], appends: []);
        await run.AddGame(Member);
        run.Sessions.Join(GameId, Member, Connection.ConnectionId, DateTimeOffset.UnixEpoch);
        var failure = new InvalidOperationException("persistence");
        run.Failure.Error = failure;
        run.Client.Setup(c => c.MemberDisconnected(Member)).ThrowsAsync(new InvalidOperationException("transport"));

        var thrown = await Assert.ThrowsAsync<InvalidOperationException>(() => run.Engine.Disconnect(Connection));

        Assert.Same(failure, thrown);
        run.Client.Verify(c => c.MemberDisconnected(Member), Times.Once);
        await run.Engine.Disconnect(Connection);
        run.Client.Verify(c => c.MemberDisconnected(Member), Times.Once);
    }

    [Fact]
    public async Task MemberCommands_AdmittedCallerNoLongerInRoster_RefuseWithoutMutation()
    {
        var run = CreateRun(loads: [Open], appends: []);
        await run.AddGame(Leaver);

        Assert.Null(await run.Engine.GetMembers(Connection));
        Assert.Equal(MemberCommandRefusal.NotAMember, await run.Engine.SetMemberCount(Connection, 2));
        Assert.Equal(MemberCommandRefusal.NotAMember, await run.Engine.RemoveMember(Connection, "missing"));
        Assert.Equal(1, (await run.Db.Games.SingleAsync()).IntendedPlayersCount);
        run.History.Verify(h => h.LoadCurrent(It.IsAny<Guid>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task MemberCommands_AdmittedCallerGameMissing_ReturnNotAMember()
    {
        var run = CreateRun(loads: [Open], appends: []);

        Assert.Null(await run.Engine.GetMembers(Connection));
        Assert.Equal(MemberCommandRefusal.NotAMember, await run.Engine.SetMemberCount(Connection, 2));
        Assert.Equal(MemberCommandRefusal.NotAMember, await run.Engine.RemoveMember(Connection, Member));
    }

    [Fact]
    public async Task RemoveMember_SelfRemoval_ExitsAndRevokesCaller()
    {
        var run = CreateRun(loads: [OpenPair], appends: [true]);
        await run.AddGame(Member, Leaver);
        run.Sessions.Join(GameId, Member, Connection.ConnectionId, DateTimeOffset.UnixEpoch);

        Assert.Null(await run.Engine.RemoveMember(Connection, Member));

        run.Client.Verify(c => c.Exit(ExitReason.NotAMember), Times.Once);
        Assert.False(run.Sessions.IsAdmitted(Connection));
    }

    [Fact]
    public async Task SetMemberCount_BelowMembership_ReturnsReasonWithoutChangingCount()
    {
        var run = CreateRun(loads: [OpenPair], appends: []);
        await run.AddGame(Member, Leaver);

        Assert.Equal(MemberCommandRefusal.BelowMemberCount, await run.Engine.SetMemberCount(Connection, 1));
        Assert.Equal(2, (await run.Db.Games.SingleAsync()).IntendedPlayersCount);
    }

    [Fact]
    public async Task GetMembers_MixedPresence_ReturnsFullIdentityList()
    {
        var run = CreateRun(loads: [OpenPair], appends: []);
        run.Db.Users.AddRange(
            new AppUser
            {
                Id = Member,
                UserName = "Alice",
                IsAnonymous = false,
            },
            new AppUser
            {
                Id = Leaver,
                UserName = null,
                IsAnonymous = true,
            }
        );
        await run.AddGame(Member, Leaver);
        run.Sessions.Join(GameId, Member, Connection.ConnectionId, DateTimeOffset.UnixEpoch);

        var members = await run.Engine.GetMembers(Connection);

        Assert.NotNull(members);
        Assert.Equal(2, members.Count);
        Assert.Contains(members, m => m.UserId == Member && m.UserName == "Alice" && !m.IsAnonymous && m.IsOnline);
        Assert.Contains(members, m => m.UserId == Leaver && m.UserName == null && m.IsAnonymous && !m.IsOnline);
    }

    [Fact]
    public async Task RemoveMember_ConnectedTarget_SendsExitBeforeRemovingGroups()
    {
        var run = CreateRun(loads: [OpenPair], appends: [true]);
        await run.AddGame(Member, Leaver);
        var target = new GameConnection(GameId, Leaver, "target");
        run.Sessions.Admit(target, () => { });
        run.Sessions.Join(GameId, Member, Connection.ConnectionId, DateTimeOffset.UnixEpoch);
        run.Sessions.Join(GameId, Leaver, target.ConnectionId, DateTimeOffset.UnixEpoch);
        var operations = new List<string>();
        run.Client.Setup(c => c.Exit(ExitReason.NotAMember))
            .Callback(() => operations.Add("exit"))
            .Returns(Task.CompletedTask);
        run.Groups.Setup(g =>
                g.RemoveFromGroupAsync(target.ConnectionId, It.IsAny<string>(), It.IsAny<CancellationToken>())
            )
            .Callback<string, string, CancellationToken>((_, _, _) => operations.Add("remove"))
            .Returns(Task.CompletedTask);

        Assert.Null(await run.Engine.RemoveMember(Connection, Leaver));

        Assert.Collection(
            operations,
            operation => Assert.Equal("exit", operation),
            operation => Assert.Equal("remove", operation),
            operation => Assert.Equal("remove", operation)
        );
    }

    [Fact]
    public async Task Execute_NotAdmitted_ReturnsNullWithoutLoadingHistory()
    {
        var run = CreateRun(loads: [Open], appends: []);
        var stranger = new GameConnection(GameId, Member, "other-connection");

        Assert.Null(await run.Engine.Execute(stranger, Increment));

        run.History.Verify(h => h.LoadCurrent(It.IsAny<Guid>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task RemoveMember_LastMember_ReturnsReasonAndKeepsMembership()
    {
        var run = CreateRun(loads: [Open], appends: []);
        await run.AddGame(Member);

        var result = await run.Engine.RemoveMember(Connection, Member);

        Assert.Equal(MemberCommandRefusal.LastMember, result);
        Assert.Single(await run.Db.GameMembers.ToListAsync());
    }

    [Fact]
    public async Task RemoveMember_MissingTarget_IsNoOp()
    {
        var run = CreateRun(loads: [Open], appends: []);
        await run.AddGame(Member);

        var result = await run.Engine.RemoveMember(Connection, Leaver);

        Assert.Null(result);
        run.History.Verify(h => h.LoadCurrent(It.IsAny<Guid>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task RemoveMember_FailedExitAndGroupRemoval_AbortsBeforePublishingAndRevokesAdmission()
    {
        var run = CreateRun(loads: [OpenPair], appends: [true]);
        await run.AddGame(Member, Leaver);
        var target = new GameConnection(GameId, Leaver, "target");
        var events = new List<string>();
        run.Sessions.Admit(target, () => events.Add("abort"));
        run.Sessions.Join(GameId, Member, Connection.ConnectionId, DateTimeOffset.UnixEpoch);
        run.Sessions.Join(GameId, Leaver, target.ConnectionId, DateTimeOffset.UnixEpoch);
        var game = await run.Db.Games.SingleAsync();
        game.IntendedPlayersCount = 3;
        await run.Db.SaveChangesAsync();
        var oldCode = run.Sessions.SyncInviteCode(GameId, memberCount: 2, intendedPlayersCount: 3)!.InviteCode;
        run.Client.Setup(c => c.Exit(ExitReason.NotAMember))
            .Callback(() => events.Add("exit"))
            .ThrowsAsync(new InvalidOperationException());
        run.Groups.Setup(g =>
                g.RemoveFromGroupAsync(target.ConnectionId, GameId.ToString(), It.IsAny<CancellationToken>())
            )
            .ThrowsAsync(new InvalidOperationException());
        run.Client.Setup(c => c.MemberDisconnected(Leaver))
            .Callback(() => events.Add("publish"))
            .Returns(Task.CompletedTask);

        var result = await run.Engine.RemoveMember(Connection, Leaver);

        Assert.Null(result);
        Assert.Collection(
            events,
            value => Assert.Equal("exit", value),
            value => Assert.Equal("abort", value),
            value => Assert.Equal("publish", value)
        );
        Assert.False(run.Sessions.IsAdmitted(target));
        Assert.NotEqual(oldCode, run.Sessions.Find(GameId)!.InviteCode);
        run.Groups.Verify(
            g =>
                g.RemoveFromGroupAsync(
                    target.ConnectionId,
                    GameHub.GetMemberGroupName(GameId, Leaver),
                    It.IsAny<CancellationToken>()
                ),
            Times.Once
        );
        Assert.Null(await run.Engine.Execute(target, Increment));
    }

    [Fact]
    public async Task RemoveMember_QueuedCommandFromTarget_IsRefusedAfterRemoval()
    {
        var run = CreateRun(loads: [OpenPair], appends: [true]);
        await run.AddGame(Member, Leaver);
        var target = new GameConnection(GameId, Leaver, "target");
        run.Sessions.Admit(target, () => { });
        run.Sessions.Join(GameId, Member, Connection.ConnectionId, DateTimeOffset.UnixEpoch);
        run.Sessions.Join(GameId, Leaver, target.ConnectionId, DateTimeOffset.UnixEpoch);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        run.History.Setup(h => h.LoadCurrent(GameId, It.IsAny<CancellationToken>()))
            .Returns(async () =>
            {
                entered.SetResult();
                await release.Task;
                return new StoredState<TestState>(0, OpenPair);
            });

        var removal = run.Engine.RemoveMember(Connection, Leaver);
        Task<int?> queued;
        try
        {
            var reached = await Task.WhenAny(entered.Task, removal).WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Same(entered.Task, reached);
            queued = run.Engine.Execute(target, Increment);
            Assert.False(queued.IsCompleted);
        }
        finally
        {
            release.TrySetResult();
        }
        Assert.Null(await removal);
        Assert.Null(await queued);
        run.History.Verify(h => h.LoadCurrent(GameId, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task Execute_MissingHistory_ThrowsWithoutAppending()
    {
        var run = CreateRun(loads: [Open], appends: []);
        run.History.Setup(h => h.LoadCurrent(GameId, It.IsAny<CancellationToken>()))
            .ReturnsAsync((StoredState<TestState>?)null);

        await Assert.ThrowsAsync<InvalidOperationException>(() => run.Engine.Execute(Connection, Increment));

        run.Client.Verify(c => c.StateChanged(It.IsAny<StateChange>()), Times.Never);
    }

    [Fact]
    public async Task GetMemberState_MissingHistory_Throws()
    {
        var run = CreateRun(loads: [Open], appends: []);
        run.History.Setup(h => h.LoadCurrent(GameId, It.IsAny<CancellationToken>()))
            .ReturnsAsync((StoredState<TestState>?)null);

        await Assert.ThrowsAsync<InvalidOperationException>(() => run.Engine.GetMemberState(Connection));
    }

    [Fact]
    public async Task Execute_AppendRefusedOnce_RetriesAndSendsStateChangedOnce()
    {
        // given
        var run = CreateRun(loads: [Open], appends: [false, true]);
        await run.AddGame(Member);

        // when
        var executed = await run.Engine.Execute(Connection, Increment, CancellationToken.None);

        // then
        Assert.Equal(1, executed);
        run.Client.Verify(c => c.StateChanged(It.IsAny<StateChange>()), Times.Once);
    }

    [Fact]
    public async Task Execute_AppendRefusedOnEveryAttempt_ReturnsNullAndSendsNothing()
    {
        // given
        var run = CreateRun(loads: [Open], appends: [false, false, false]);
        await run.AddGame(Member);

        // when
        var executed = await run.Engine.Execute(Connection, Increment, CancellationToken.None);

        // then
        Assert.Null(executed);
        run.Client.Verify(c => c.StateChanged(It.IsAny<StateChange>()), Times.Never);
    }

    [Fact]
    public async Task Execute_StateDoesNotOfferAction_ReturnsNullWithoutAppending()
    {
        // given
        var run = CreateRun(loads: [Closed], appends: []);
        await run.AddGame(Member);

        // when
        var executed = await run.Engine.Execute(Connection, Increment, CancellationToken.None);

        // then
        Assert.Null(executed);
        run.History.Verify(
            h =>
                h.Append(
                    It.IsAny<Guid>(),
                    It.IsAny<StoredState<TestState>>(),
                    It.IsAny<StepResult<TestState>>(),
                    It.IsAny<PlayerChoice?>(),
                    It.IsAny<CancellationToken>()
                ),
            Times.Never
        );
    }

    [Fact]
    public async Task Execute_AdvanceAppendRefused_StillReturnsTheVersionAndSendsOnlyThePlayerStep()
    {
        // given
        var run = CreateRun(loads: [Open], appends: [true, false]);
        await run.AddGame(Member);

        // when
        var executed = await run.Engine.Execute(Connection, Close, CancellationToken.None);

        // then
        Assert.Equal(1, executed);
        run.Client.Verify(c => c.StateChanged(It.IsAny<StateChange>()), Times.Once);
    }

    [Fact]
    public async Task Execute_NonPlayerStepFollows_ReturnsThePlayerStepVersionNotTheAdvancedOne()
    {
        // given
        var run = CreateRun(loads: [Open], appends: [true, true]);
        await run.AddGame(Member);

        // when
        var executed = await run.Engine.Execute(Connection, Close, CancellationToken.None);

        // then
        Assert.Equal(1, executed);
        run.Client.Verify(c => c.StateChanged(It.IsAny<StateChange>()), Times.Exactly(2));
    }

    [Fact]
    public async Task Execute_CacheAndPublicationFail_StillAdvancesWithoutReplaying()
    {
        var run = CreateRun(loads: [Open], appends: [true, true]);
        await run.AddGame(Member);
        run.Cache.Setup(c => c.Write(GameId, It.IsAny<GameState<TestState>>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("cache"));
        run.Cache.Setup(c => c.Remove(GameId, It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("eviction"));
        run.Client.Setup(c => c.StateChanged(It.IsAny<StateChange>()))
            .ThrowsAsync(new InvalidOperationException("publication"));
        using var publication = new MetricCollector<double>(
            run.MeterFactory,
            TablierMetrics.MeterName,
            "tablier.envelope.publication.duration",
            TimeProvider.System
        );

        var executed = await run.Engine.Execute(Connection, Close);

        Assert.Equal(1, executed);
        run.Cache.Verify(c => c.Remove(GameId, It.IsAny<CancellationToken>()), Times.Exactly(3));
        run.History.Verify(
            h =>
                h.Append(
                    GameId,
                    It.IsAny<StoredState<TestState>>(),
                    It.IsAny<StepResult<TestState>>(),
                    It.IsAny<PlayerChoice?>(),
                    It.IsAny<CancellationToken>()
                ),
            Times.Exactly(2)
        );
        run.Client.Verify(c => c.StateChanged(It.IsAny<StateChange>()), Times.Exactly(2));
        Assert.Equal(2, publication.GetMeasurementSnapshot().Count);
        Assert.All(publication.GetMeasurementSnapshot(), measurement =>
            Assert.True(
                measurement.MatchesTags(
                    new KeyValuePair<string, object?>("outcome", "failed"),
                    new KeyValuePair<string, object?>("kind", "state_changed")
                )
            )
        );
    }

    [Fact]
    public async Task Execute_AutomaticStep_MaintainsSummaryInCachedEnvelope()
    {
        var run = CreateRun(loads: [Open], appends: [true, true]);
        await run.AddGame(Member);
        var writes = new List<GameState<TestState>>();
        run.Cache.Setup(c => c.Write(GameId, It.IsAny<GameState<TestState>>(), It.IsAny<CancellationToken>()))
            .Callback<Guid, GameState<TestState>, CancellationToken>((_, state, _) => writes.Add(state))
            .Returns(Task.CompletedTask);

        await run.Engine.Execute(Connection, Close);

        Assert.Equal([0, 1, 2], writes.Select(state => state.Engine.History.GameVersion));
        Assert.Equal(new HistoryAction(1, 1, Member, Close), writes[^1].Engine.History.LastAction);
    }

    [Fact]
    public async Task Execute_CacheExpiresAfterRead_UsesTheReadEnvelope()
    {
        var run = CreateRun(loads: [Open], appends: [true]);
        await run.AddGame(Member);
        var envelope = new GameState<TestState>(
            Guid.CreateVersion7(),
            4,
            new EngineState(0, InviteCode: null, [new MemberSlot(Member, IsOnline: false)], HistorySummary.Empty),
            Open
        );
        run.Cache.SetupSequence(c => c.Read(GameId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(envelope)
            .ReturnsAsync((GameState<TestState>?)null);

        var executed = await run.Engine.Execute(Connection, Increment);

        Assert.Equal(1, executed);
        run.Cache.Verify(c => c.Read(GameId, It.IsAny<CancellationToken>()), Times.Once);
        run.Cache.Verify(
            c =>
                c.Write(
                    GameId,
                    It.Is<GameState<TestState>>(state =>
                        state.SyncId == envelope.SyncId && state.Version == 5 && state.Engine.GameVersion == 1
                    ),
                    It.IsAny<CancellationToken>()
                ),
            Times.Once
        );
        run.History.Verify(h => h.LoadCurrent(GameId, It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task Execute_ColdState_RecordsGateRebuildAndPublicationOnce()
    {
        var run = CreateRun(loads: [Open], appends: [true]);
        await run.AddGame(Member);
        using var gate = new MetricCollector<double>(
            run.MeterFactory,
            TablierMetrics.MeterName,
            "tablier.game_gate.wait",
            TimeProvider.System
        );
        using var rebuild = new MetricCollector<double>(
            run.MeterFactory,
            TablierMetrics.MeterName,
            "tablier.envelope.rebuild.duration",
            TimeProvider.System
        );
        using var publication = new MetricCollector<double>(
            run.MeterFactory,
            TablierMetrics.MeterName,
            "tablier.envelope.publication.duration",
            TimeProvider.System
        );

        await run.Engine.Execute(Connection, Increment);

        Assert.True(
            Assert
                .Single(gate.GetMeasurementSnapshot())
                .MatchesTags(new KeyValuePair<string, object?>("outcome", "entered"))
        );
        Assert.True(
            Assert
                .Single(rebuild.GetMeasurementSnapshot())
                .MatchesTags(
                    new KeyValuePair<string, object?>("outcome", "success"),
                    new KeyValuePair<string, object?>("reason", "miss")
                )
        );
        Assert.True(
            Assert
                .Single(publication.GetMeasurementSnapshot())
                .MatchesTags(
                    new KeyValuePair<string, object?>("outcome", "success"),
                    new KeyValuePair<string, object?>("kind", "state_changed")
                )
        );
    }

    [Theory]
    [InlineData(true, "read_failure")]
    [InlineData(false, "stale_head")]
    public async Task GetMemberState_CacheCannotBeUsed_RecordsBoundedRebuildReason(bool readFailure, string reason)
    {
        var run = CreateRun(loads: [Open], appends: []);
        await run.AddGame(Member);
        if (readFailure)
            run.Cache.Setup(c => c.Read(GameId, It.IsAny<CancellationToken>()))
                .ThrowsAsync(new InvalidOperationException());
        else
            run.Cache.Setup(c => c.Read(GameId, It.IsAny<CancellationToken>()))
                .ReturnsAsync(
                    new GameState<TestState>(
                        Guid.CreateVersion7(),
                        1,
                        new EngineState(
                            1,
                            InviteCode: null,
                            [new MemberSlot(Member, IsOnline: false)],
                            HistorySummary.Empty with
                            {
                                GameVersion = 1,
                            }
                        ),
                        Open
                    )
                );
        using var rebuild = new MetricCollector<double>(
            run.MeterFactory,
            TablierMetrics.MeterName,
            "tablier.envelope.rebuild.duration",
            TimeProvider.System
        );

        Assert.NotNull(await run.Engine.GetMemberState(Connection));

        Assert.True(
            Assert
                .Single(rebuild.GetMeasurementSnapshot())
                .MatchesTags(
                    new KeyValuePair<string, object?>("outcome", "success"),
                    new KeyValuePair<string, object?>("reason", reason)
                )
        );
    }

    [Fact]
    public async Task Execute_CancelledWaiter_DoesNotReleaseAnotherOperationGate()
    {
        var mutationGate = new GameMutationGate();
        var firstRun = CreateRun(loads: [Open], appends: [true], mutationGate);
        var secondRun = CreateRun(loads: [Open], appends: [true], mutationGate);
        await firstRun.AddGame(Member);
        await secondRun.AddGame(Member);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        firstRun
            .History.Setup(h => h.LoadCurrent(GameId, It.IsAny<CancellationToken>()))
            .Returns(async () =>
            {
                entered.SetResult();
                await release.Task;
                return new StoredState<TestState>(0, Open);
            });
        var first = firstRun.Engine.Execute(Connection, Increment);
        await entered.Task;
        using var cancellation = new CancellationTokenSource();
        await cancellation.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            secondRun.Engine.Execute(Connection, Increment, cancellation.Token)
        );

        secondRun.History.Verify(h => h.LoadCurrent(GameId, It.IsAny<CancellationToken>()), Times.Never);
        release.SetResult();
        await first;
        Assert.Equal(1, await secondRun.Engine.Execute(Connection, Increment, CancellationToken.None));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Join_InviteEndedOrReplaced_ReturnsUnusableInvite(bool replaced)
    {
        var run = CreateRun(loads: [Open], appends: []);
        run.Sessions.Join(GameId, Member, "connection", DateTimeOffset.UnixEpoch);
        var code = run.Sessions.SyncInviteCode(GameId, memberCount: 1, intendedPlayersCount: 2)!.InviteCode!;
        if (replaced)
            run.Sessions.RotateInviteCode(GameId, memberCount: 1, intendedPlayersCount: 2);
        else
            run.Sessions.Leave(GameId, Member, "connection", DateTimeOffset.UnixEpoch);

        var result = await run.Engine.Join(Leaver, code);

        Assert.IsType<JoinGameResult.UnusableInvite>(result.Value);
        Assert.Empty(run.Db.GameMembers);
    }

    [Theory]
    [InlineData(null, true)]
    [InlineData("5", false)]
    public async Task Create_InvalidConfiguration_ReturnsReasonWithoutWriting(string? json, bool missing)
    {
        var run = CreateRun(loads: [Open], appends: []);
        var configuration = json is null ? default : System.Text.Json.JsonElement.Parse(json);

        var result = await run.Engine.Create(Member, "key", configuration);

        Assert.Equal(new CreateGameResult.InvalidConfiguration(IsMissing: missing), result.Value);
        Assert.Empty(run.Db.Games);
    }

    [Fact]
    public async Task Create_ValidConfiguration_PersistsOwnerAndBeginsHistory()
    {
        var run = CreateRun(loads: [Open], appends: []);
        var configuration = System.Text.Json.JsonElement.Parse("{}");

        var result = await run.Engine.Create(Member, "key", configuration);

        var game = Assert.IsType<CreateGameResult.Created>(result.Value).Game;
        Assert.Equal(Member, game.OwnerId);
        Assert.Equal("key", game.IdempotencyKey);
        Assert.Equal(1, game.IntendedPlayersCount);
        Assert.Equal(Member, Assert.Single(run.Db.GameMembers).UserId);
        run.History.Verify(h => h.Begin(game.Id, Open, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Theory]
    [InlineData(1, false, true)]
    [InlineData(2, true, false)]
    [InlineData(2, false, false)]
    public async Task Join_LiveInvite_RespectsCapacityAndExistingMembership(int capacity, bool existing, bool full)
    {
        var run = CreateRun(loads: [Open], appends: [true]);
        var game = new Game
        {
            Id = GameId,
            OwnerId = Member,
            IdempotencyKey = "key",
            Configuration = System.Text.Json.JsonDocument.Parse("{}"),
            CreatedAt = DateTimeOffset.UnixEpoch,
            LastPlayedAt = DateTimeOffset.UnixEpoch,
            IntendedPlayersCount = capacity,
        };
        run.Db.Games.Add(game);
        await run.AddMemberRowAsync(Member);
        if (existing)
            await run.AddMemberRowAsync(Leaver);
        run.Sessions.Join(GameId, Member, "connection", DateTimeOffset.UnixEpoch);
        run.Sessions.SyncInviteCode(GameId, memberCount: 0, intendedPlayersCount: 2);
        var code = run.Sessions.Find(GameId)!.InviteCode!;

        var result = await run.Engine.Join(Leaver, code.ToLowerInvariant());

        if (full)
            Assert.IsType<JoinGameResult.GameFull>(result.Value);
        else
            Assert.Equal(GameId, Assert.IsType<JoinGameResult.Joined>(result.Value).Membership.GameId);
        run.History.Verify(
            h =>
                h.Append(
                    GameId,
                    It.IsAny<StoredState<TestState>>(),
                    It.Is<StepResult<TestState>>(step => step.IsIrreversible),
                    choice: null,
                    It.IsAny<CancellationToken>()
                ),
            existing || full ? Times.Never() : Times.Once()
        );
    }

    [Theory]
    [InlineData("")]
    [InlineData("UNKNOWN")]
    public async Task Join_UnknownInvite_ReturnsUnusableInvite(string code)
    {
        var run = CreateRun(loads: [Open], appends: []);

        var result = await run.Engine.Join(Leaver, code);

        Assert.IsType<JoinGameResult.UnusableInvite>(result.Value);
        Assert.Empty(run.Db.GameMembers);
    }

    [Fact]
    public async Task Join_LiveInviteForMissingGame_ReturnsUnusableInviteWithoutWriting()
    {
        var run = CreateRun(loads: [Open], appends: []);
        run.Sessions.Join(GameId, Member, "connection", DateTimeOffset.UnixEpoch);
        var code = run.Sessions.SyncInviteCode(GameId, memberCount: 1, intendedPlayersCount: 2)!.InviteCode!;

        var result = await run.Engine.Join(Leaver, code);

        Assert.IsType<JoinGameResult.UnusableInvite>(result.Value);
        Assert.Empty(run.Db.GameMembers);
        run.History.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task AddTablier_SeparateScopesAndProviders_SharesGateOnlyWithinApplication()
    {
        await using var firstProvider = CreateApplicationProvider();
        await using var secondProvider = CreateApplicationProvider();
        await using var firstScope = firstProvider.CreateAsyncScope();
        await using var secondScope = firstProvider.CreateAsyncScope();
        await using var independentScope = secondProvider.CreateAsyncScope();

        var firstGate = firstScope.ServiceProvider.GetRequiredService<GameMutationGate>();
        var secondGate = secondScope.ServiceProvider.GetRequiredService<GameMutationGate>();
        var independentGate = independentScope.ServiceProvider.GetRequiredService<GameMutationGate>();

        Assert.Same(firstGate, secondGate);
        Assert.NotSame(firstGate, independentGate);
        Assert.NotSame(
            firstScope.ServiceProvider.GetRequiredService<IGameEngine>(),
            secondScope.ServiceProvider.GetRequiredService<IGameEngine>()
        );
        Assert.NotSame(
            firstScope.ServiceProvider.GetRequiredService<ApplicationDbContext>(),
            secondScope.ServiceProvider.GetRequiredService<ApplicationDbContext>()
        );
    }

    private static ServiceProvider CreateApplicationProvider()
    {
        var builder = Host.CreateApplicationBuilder();
        builder.Configuration["ConnectionStrings:ahlcg"] = "Host=localhost;Database=test;Username=test;Password=test";
        builder.Configuration["ConnectionStrings:cache"] = "localhost:6379";
        builder.AddTablier("ahlcg", "cache");
        var rules = new TestRules();
        builder
            .Services.AddSingleton<IGameConfigurator<TestConfiguration, TestState>>(rules)
            .AddSingleton<IGameStateProcessor<TestState>>(rules)
            .AddSingleton<IGameViewProjector<TestState, TestView>>(rules)
            .AddGameEngine<TestConfiguration, TestState, TestView>();
        return builder.Services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
    }

    private static Run CreateRun(TestState[] loads, bool[] appends, GameMutationGate? mutationGate = null)
    {
        var history = CreateHistory();
        var reads = 0;
        history
            .Setup(h => h.LoadCurrent(GameId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => new StoredState<TestState>(0, loads[Math.Min(reads++, loads.Length - 1)]));

        var outcomes = new Queue<bool>(appends);
        history
            .Setup(h =>
                h.Append(
                    GameId,
                    It.IsAny<StoredState<TestState>>(),
                    It.IsAny<StepResult<TestState>>(),
                    It.IsAny<PlayerChoice?>(),
                    It.IsAny<CancellationToken>()
                )
            )
            .ReturnsAsync(
                (
                    Guid _,
                    StoredState<TestState> previous,
                    StepResult<TestState> result,
                    PlayerChoice? _,
                    CancellationToken _
                ) => outcomes.Dequeue() ? new StoredState<TestState>(previous.Version + 1, result.State) : null
            );

        var client = new Mock<IGameClient>();
        var groups = new Mock<IGroupManager>();
        var hub = CreateHub(client, groups);

        var failure = new SaveFailure();
        var db = CreateDb(failure);

        var rules = new TestRules();
        var cache = new Mock<IGameStateCache<TestState>>();
        var meterFactory = new ServiceCollection()
            .AddMetrics()
            .BuildServiceProvider()
            .GetRequiredService<IMeterFactory>();
        var sessions = new GameSessions(meterFactory, NullLogger<GameSessions>.Instance);
        var metrics = new TablierMetrics(meterFactory);
        sessions.Admit(Connection, () => { });
        var engine = new GameEngine<TestConfiguration, TestState, TestView>(
            new GameRules<TestConfiguration, TestState, TestView>(rules, rules, rules),
            history.Object,
            cache.Object,
            mutationGate ?? new GameMutationGate(metrics, TimeProvider.System),
            db,
            hub.Object,
            Options.Create(new JsonHubProtocolOptions()),
            sessions,
            TimeProvider.System,
            metrics,
            NullLogger<GameEngine<TestConfiguration, TestState, TestView>>.Instance
        );
        return new Run(engine, history, client, db, sessions, groups, failure, cache, meterFactory);
    }

    private static Mock<IGameHistory<TestState>> CreateHistory()
    {
        var history = new Mock<IGameHistory<TestState>>();
        history.Setup(h => h.GetHead(GameId, It.IsAny<CancellationToken>())).ReturnsAsync(0);
        history
            .Setup(h => h.GetHistorySummary(GameId, It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(HistorySummary.Empty);
        return history;
    }

    private static Mock<IHubContext<GameHub, IGameClient>> CreateHub(
        Mock<IGameClient> client,
        Mock<IGroupManager> groups
    )
    {
        var clients = new Mock<IHubClients<IGameClient>>();
        clients.Setup(c => c.Group(It.IsAny<string>())).Returns(client.Object);
        var hub = new Mock<IHubContext<GameHub, IGameClient>>();
        hub.Setup(h => h.Clients).Returns(clients.Object);
        hub.Setup(h => h.Groups).Returns(groups.Object);
        return hub;
    }

    private static ApplicationDbContext CreateDb(SaveFailure failure)
    {
        var options = new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .AddInterceptors(failure)
            .ConfigureWarnings(w => w.Ignore(InMemoryEventId.TransactionIgnoredWarning))
            .Options;
        return new ApplicationDbContext(options);
    }

    private sealed record Run(
        GameEngine<TestConfiguration, TestState, TestView> Engine,
        Mock<IGameHistory<TestState>> History,
        Mock<IGameClient> Client,
        ApplicationDbContext Db,
        GameSessions Sessions,
        Mock<IGroupManager> Groups,
        SaveFailure Failure,
        Mock<IGameStateCache<TestState>> Cache,
        IMeterFactory MeterFactory
    )
    {
        public async Task AddGame(params string[] members)
        {
            var game = new Game
            {
                Id = GameId,
                OwnerId = Member,
                IdempotencyKey = Guid.NewGuid().ToString(),
                Configuration = System.Text.Json.JsonDocument.Parse("{}"),
                CreatedAt = DateTimeOffset.UnixEpoch,
                LastPlayedAt = DateTimeOffset.UnixEpoch,
                IntendedPlayersCount = members.Length,
            };
            foreach (var member in members)
                game.Members.Add(
                    new GameMember
                    {
                        UserId = member,
                        JoinedAt = DateTimeOffset.UnixEpoch,
                        LastPlayedAt = DateTimeOffset.UnixEpoch,
                    }
                );
            Db.Games.Add(game);
            await Db.SaveChangesAsync();
        }

        public async Task AddMemberRowAsync(string userId)
        {
            Db.GameMembers.Add(
                new GameMember
                {
                    GameId = GameId,
                    UserId = userId,
                    JoinedAt = DateTimeOffset.UnixEpoch,
                    LastPlayedAt = DateTimeOffset.UnixEpoch,
                }
            );
            await Db.SaveChangesAsync();
        }
    }

    private sealed class SaveFailure : SaveChangesInterceptor
    {
        public Exception? Error { get; set; }

        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default
        ) => Error is null ? ValueTask.FromResult(result) : throw Error;
    }

    public sealed record TestConfiguration;

    public sealed record TestState(int Counter, bool IsOpen, IReadOnlySet<string> Members) : ISchemaVersioned
    {
        public int SchemaVersion => 1;
    }

    public sealed record TestView(int Counter);

    private sealed class TestRules
        : IGameConfigurator<TestConfiguration, TestState>,
            IGameStateProcessor<TestState>,
            IGameViewProjector<TestState, TestView>
    {
        public TestState InitializeGame(TestConfiguration configuration, IReadOnlyList<string> members, ulong seed) =>
            Open;

        public IReadOnlySet<string> GetMembers(TestState state) => state.Members;

        public IReadOnlyDictionary<string, IReadOnlySet<string>> GetMembersActions(TestState state) =>
            state.Members.ToDictionary(
                member => member,
                IReadOnlySet<string> (_) =>
                    state.IsOpen
                        ? (HashSet<string>)[with(StringComparer.Ordinal), Increment, Close]
                        : (HashSet<string>)[with(StringComparer.Ordinal)],
                StringComparer.Ordinal
            );

        public StepResult<TestState> Execute(TestState state, string member, string action) =>
            new(action == Close ? state with { IsOpen = false } : state with { Counter = state.Counter + 1 });

        public StepResult<TestState> AddMember(TestState state, string member) =>
            new(state with { Members = state.Members.Append(member).ToHashSet(StringComparer.Ordinal) });

        public StepResult<TestState> RemoveMember(TestState state, string member) =>
            new(state with { Members = state.Members.Where(m => m != member).ToHashSet(StringComparer.Ordinal) });

        public StepResult<TestState> Advance(TestState state) => new(state with { IsOpen = true });

        public TestView GetMemberView(TestState state, string member) => new(state.Counter);
    }
}
