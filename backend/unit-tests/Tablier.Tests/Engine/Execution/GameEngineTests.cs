using System.Diagnostics.Metrics;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Tablier.Contract;
using Tablier.Data;
using Tablier.Engine;
using Tablier.Engine.Execution;
using Tablier.Engine.Execution.Contracts;
using Tablier.Engine.Execution.Envelopes;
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

    private static readonly KnownState Known = new(Guid.Empty, 0, 0);
    private Guid GameId { get; } = Guid.NewGuid();
    private GameConnection Connection => new(GameId, Member, "connection");

    private static readonly IReadOnlySet<string> Alone = new HashSet<string>(StringComparer.Ordinal) { Member };

    private static readonly IReadOnlySet<string> Pair = new HashSet<string>(StringComparer.Ordinal) { Member, Leaver };

    private static readonly TestState Open = new(Counter: 0, IsOpen: true, Members: Alone);
    private static readonly TestState Closed = new(Counter: 0, IsOpen: false, Members: Alone);
    private static readonly TestState OpenPair = new(Counter: 0, IsOpen: true, Members: Pair);

    [Fact]
    public async Task RequestRewind_PendingProposal_RefusesBeforeReadingActors()
    {
        var run = CreateRun(loads: [OpenPair], appends: []);
        var proposal = new RewindProposal.Open(
            Guid.NewGuid(),
            0,
            Member,
            new RewindDestination("turn", 1),
            [Leaver],
            [],
            DateTimeOffset.UnixEpoch
        );
        var cached = new GameEnvelope<TestState>(
            Guid.NewGuid(),
            0,
            new EngineState(0, InviteCode: null, [], RewindSummary.Empty, proposal),
            OpenPair
        );
        run.Cache.Setup(c => c.Read(GameId, It.IsAny<CancellationToken>())).ReturnsAsync(cached);

        Assert.False(await run.Engine.RequestRewind(Connection, "turn", Known));

        run.History.Verify(
            h => h.GetActorsForRange(It.IsAny<Guid>(), It.IsAny<int>(), It.IsAny<int>(), It.IsAny<CancellationToken>()),
            Times.Never
        );
    }

    [Fact]
    public async Task AnswerRewind_CacheWriteFails_DoesNotAcknowledgeOrPublish()
    {
        var run = CreateRun(loads: [OpenPair], appends: []);
        await run.AddGame(Member, Leaver);
        var proposal = new RewindProposal.Open(
            Guid.NewGuid(),
            0,
            Member,
            new RewindDestination("turn", 1),
            [Leaver],
            [],
            DateTimeOffset.UnixEpoch
        );
        var cached = new GameEnvelope<TestState>(
            Guid.NewGuid(),
            0,
            new EngineState(0, InviteCode: null, [], RewindSummary.Empty, proposal),
            OpenPair
        );
        run.Cache.Setup(c => c.Read(GameId, It.IsAny<CancellationToken>())).ReturnsAsync(cached);
        run.Cache.Setup(c => c.Write(GameId, It.IsAny<GameEnvelope<TestState>>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("cache unavailable"));

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            run.Engine.AnswerRewind(Connection, proposal.Id, approve: false, Known)
        );

        run.Client.Verify(c => c.EnvelopeChanged(It.IsAny<EnvelopeDelta>()), Times.Never);
        run.Client.Verify(c => c.ResetRequired(), Times.Once);
    }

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

        run.Client.Verify(c => c.EnvelopeChanged(It.IsAny<EnvelopeDelta>()), Times.Exactly(2));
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
        run.Client.Verify(c => c.EnvelopeChanged(It.IsAny<EnvelopeDelta>()), Times.Once);
        await run.Engine.Disconnect(second);

        run.Client.Verify(c => c.EnvelopeChanged(It.IsAny<EnvelopeDelta>()), Times.Exactly(2));
    }

    [Fact]
    public async Task ConnectAndDisconnect_TwoTabs_PublishesOnlyPresenceRevisions()
    {
        var run = CreateRun(loads: [Open], appends: []);
        await run.AddGame(Member);
        GameEnvelope<TestState>? cached = null;
        run.Cache.Setup(c => c.Read(GameId, It.IsAny<CancellationToken>())).ReturnsAsync(() => cached);
        run.Cache.Setup(c => c.Write(GameId, It.IsAny<GameEnvelope<TestState>>(), It.IsAny<CancellationToken>()))
            .Callback<Guid, GameEnvelope<TestState>, CancellationToken>((_, state, _) => cached = state)
            .Returns(Task.CompletedTask);
        var changes = new List<EnvelopeDelta>();
        run.Client.Setup(c => c.EnvelopeChanged(It.IsAny<EnvelopeDelta>()))
            .Callback<EnvelopeDelta>(changes.Add)
            .Returns(Task.CompletedTask);
        var first = new GameConnection(GameId, Member, "first");
        var second = new GameConnection(GameId, Member, "second");

        Assert.True(await run.Engine.Connect(first, () => { }));
        Assert.True(await run.Engine.Connect(second, () => { }));
        await run.Engine.Disconnect(first);
        await run.Engine.Disconnect(second);

        Assert.Equal([1, 2], changes.Select(change => change.Version));
        Assert.Single(changes.Select(change => change.SyncId).Distinct());
        Assert.All(changes, change => Assert.Null(change.Actions));
        Assert.All(changes, change => Assert.Equal("[]", System.Text.Json.JsonSerializer.Serialize(change.GamePatch)));
    }

    [Fact]
    public async Task Disconnect_PersistenceAndPresenceFail_PreservesPersistenceErrorAndAttemptsPresenceOnce()
    {
        var run = CreateRun(loads: [Open], appends: []);
        await run.AddGame(Member);
        run.Sessions.Join(GameId, Member, Connection.ConnectionId, DateTimeOffset.UnixEpoch);
        var failure = new InvalidOperationException("persistence");
        run.Failure.Error = failure;
        run.Client.Setup(c => c.EnvelopeChanged(It.IsAny<EnvelopeDelta>()))
            .ThrowsAsync(new InvalidOperationException("transport"));

        var thrown = await Assert.ThrowsAsync<InvalidOperationException>(() => run.Engine.Disconnect(Connection));

        Assert.Same(failure, thrown);
        run.Client.Verify(c => c.EnvelopeChanged(It.IsAny<EnvelopeDelta>()), Times.Once);
        await run.Engine.Disconnect(Connection);
        run.Client.Verify(c => c.EnvelopeChanged(It.IsAny<EnvelopeDelta>()), Times.Once);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Disconnect_LoadFails_UpdatesLastPlayedAndResetsOnlyOnLastTab(bool anotherTab)
    {
        var run = CreateRun(loads: [Open], appends: []);
        await run.AddGame(Member);
        run.Sessions.Join(GameId, Member, Connection.ConnectionId, DateTimeOffset.UnixEpoch);
        if (anotherTab)
            run.Sessions.Join(GameId, Member, "other", DateTimeOffset.UnixEpoch);
        var failure = new InvalidOperationException("load");
        run.History.Setup(h => h.LoadCurrent(GameId, It.IsAny<CancellationToken>())).ThrowsAsync(failure);

        var thrown = await Assert.ThrowsAsync<InvalidOperationException>(() => run.Engine.Disconnect(Connection));

        Assert.Same(failure, thrown);
        Assert.False(run.Sessions.IsAdmitted(Connection));
        Assert.True((await run.Db.GameMembers.SingleAsync()).LastPlayedAt > DateTimeOffset.UnixEpoch);
        run.Client.Verify(c => c.ResetRequired(), anotherTab ? Times.Never : Times.Once);
    }

    [Fact]
    public async Task Disconnect_LoadAndLastPlayedFail_PreservesLoadError()
    {
        var run = CreateRun(loads: [Open], appends: []);
        await run.AddGame(Member);
        run.Sessions.Join(GameId, Member, Connection.ConnectionId, DateTimeOffset.UnixEpoch);
        var failure = new InvalidOperationException("load");
        run.History.Setup(h => h.LoadCurrent(GameId, It.IsAny<CancellationToken>())).ThrowsAsync(failure);
        run.Failure.Error = new InvalidOperationException("last played");

        var thrown = await Assert.ThrowsAsync<InvalidOperationException>(() => run.Engine.Disconnect(Connection));

        Assert.Same(failure, thrown);
        run.Client.Verify(c => c.ResetRequired(), Times.Once);
    }

    [Fact]
    public async Task MemberCommands_AdmittedCallerNoLongerInRoster_RefuseWithoutMutation()
    {
        var run = CreateRun(loads: [Open], appends: []);
        await run.AddGame(Leaver);

        Assert.Null(await run.Engine.GetMembers(Connection));
        Assert.Equal(MemberCommandRefusal.NotAMember, await run.Engine.SetMemberCount(Connection, 2, Known));
        Assert.Equal(MemberCommandRefusal.NotAMember, await run.Engine.RemoveMember(Connection, "missing", Known));
        Assert.Equal(1, (await run.Db.Games.SingleAsync()).IntendedPlayersCount);
        run.History.Verify(h => h.LoadCurrent(It.IsAny<Guid>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task MemberCommands_AdmittedCallerGameMissing_ReturnNotAMember()
    {
        var run = CreateRun(loads: [Open], appends: []);

        Assert.Null(await run.Engine.GetMembers(Connection));
        Assert.Equal(MemberCommandRefusal.NotAMember, await run.Engine.SetMemberCount(Connection, 2, Known));
        Assert.Equal(MemberCommandRefusal.NotAMember, await run.Engine.RemoveMember(Connection, Member, Known));
    }

    [Fact]
    public async Task RemoveMember_SelfRemoval_ExitsAndRevokesCaller()
    {
        var run = CreateRun(loads: [OpenPair], appends: [true]);
        await run.AddGame(Member, Leaver);
        run.Sessions.Join(GameId, Member, Connection.ConnectionId, DateTimeOffset.UnixEpoch);

        Assert.Null(await run.Engine.RemoveMember(Connection, Member, Known));

        run.Client.Verify(c => c.Exit(ExitReason.NotAMember), Times.Once);
        Assert.False(run.Sessions.IsAdmitted(Connection));
    }

    [Fact]
    public async Task SetMemberCount_BelowMembership_ReturnsReasonWithoutChangingCount()
    {
        var run = CreateRun(loads: [OpenPair], appends: []);
        await run.AddGame(Member, Leaver);

        Assert.Equal(MemberCommandRefusal.BelowMemberCount, await run.Engine.SetMemberCount(Connection, 1, Known));
        Assert.Equal(2, (await run.Db.Games.SingleAsync()).IntendedPlayersCount);
    }

    [Fact]
    public async Task SetMemberCount_AboveRulesMaximum_RefusesWithoutChangingCount()
    {
        var run = CreateRun(loads: [Open], appends: []);
        await run.AddGame(Member);

        Assert.Equal(MemberCommandRefusal.OutsideAllowedRange, await run.Engine.SetMemberCount(Connection, 129, Known));
        Assert.Equal(1, (await run.Db.Games.SingleAsync()).IntendedPlayersCount);
        run.Cache.Verify(
            c => c.Write(GameId, It.IsAny<GameEnvelope<TestState>>(), It.IsAny<CancellationToken>()),
            Times.Never
        );
    }

    [Fact]
    public async Task SetMemberCount_AlreadyCommittedWithStaleCache_ReconcilesOnce()
    {
        var run = CreateRun(loads: [Open], appends: []);
        await run.AddGame(Member);
        var game = await run.Db.Games.SingleAsync();
        game.IntendedPlayersCount = 2;
        await run.Db.SaveChangesAsync();
        var stale = new GameEnvelope<TestState>(
            Guid.CreateVersion7(),
            1,
            new EngineState(0, InviteCode: null, [new MemberSlot(Member, IsOnline: false)], RewindSummary.Empty),
            Open
        );
        var cached = stale;
        run.Cache.Setup(c => c.Read(GameId, It.IsAny<CancellationToken>())).ReturnsAsync(() => cached);
        run.Cache.Setup(c => c.Write(GameId, It.IsAny<GameEnvelope<TestState>>(), It.IsAny<CancellationToken>()))
            .Callback<Guid, GameEnvelope<TestState>, CancellationToken>((_, state, _) => cached = state)
            .Returns(Task.CompletedTask);
        run.Sessions.Join(GameId, Member, Connection.ConnectionId, DateTimeOffset.UnixEpoch);

        Assert.Null(await run.Engine.SetMemberCount(Connection, 2, Known));
        Assert.NotNull(cached);
        Assert.Equal(2, cached.Engine.Members.Count);
        Assert.NotNull(cached.Engine.InviteCode);
        Assert.Equal(2, cached.Version);
        Assert.Null(await run.Engine.SetMemberCount(Connection, 2, Known));
        run.Client.Verify(c => c.EnvelopeChanged(It.IsAny<EnvelopeDelta>()), Times.Once);
    }

    [Fact]
    public async Task SetMemberCount_CommitNotVerified_InvalidatesWarmCache()
    {
        var run = CreateRun(loads: [Open], appends: []);
        await run.AddGame(Member);
        var cached = new GameEnvelope<TestState>(
            Guid.CreateVersion7(),
            0,
            new EngineState(0, InviteCode: null, [new MemberSlot(Member, IsOnline: false)], RewindSummary.Empty),
            Open
        );
        run.Cache.Setup(c => c.Read(GameId, It.IsAny<CancellationToken>())).ReturnsAsync(cached);
        var failure = new InvalidOperationException("capacity save");
        run.Failure.Error = failure;

        var thrown = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            run.Engine.SetMemberCount(Connection, 2, Known)
        );
        run.Failure.Error = null;
        var snapshot = await run.Engine.GetSnapshot(Connection, knownState: null);

        Assert.Same(failure, thrown);
        Assert.NotNull(snapshot);
        Assert.NotEqual(cached.SyncId, snapshot.Envelope.SyncId);
        Assert.Single(snapshot.Envelope.Engine.Members);
    }

    [Fact]
    public async Task SetMemberCount_UnverifiedCommitThenRetry_RequestsSnapshotOfRebuiltCapacity()
    {
        var run = CreateRun(loads: [Open], appends: []);
        await run.AddGame(Member);
        run.Sessions.Join(GameId, Member, Connection.ConnectionId, DateTimeOffset.UnixEpoch);
        var stale = new GameEnvelope<TestState>(
            Guid.CreateVersion7(),
            3,
            new EngineState(0, InviteCode: null, [new MemberSlot(Member, IsOnline: true)], RewindSummary.Empty),
            Open
        );
        var cached = stale;
        run.Cache.Setup(c => c.Read(GameId, It.IsAny<CancellationToken>())).ReturnsAsync(() => cached);
        run.Cache.Setup(c => c.Write(GameId, It.IsAny<GameEnvelope<TestState>>(), It.IsAny<CancellationToken>()))
            .Callback<Guid, GameEnvelope<TestState>, CancellationToken>((_, state, _) => cached = state)
            .Returns(Task.CompletedTask);
        var known = new KnownState(stale.SyncId, stale.Version, stale.Engine.GameVersion);
        run.Failure.Error = new InvalidOperationException("capacity acknowledgement lost");
        await Assert.ThrowsAsync<InvalidOperationException>(() => run.Engine.SetMemberCount(Connection, 2, known));
        run.Client.Verify(c => c.ResetRequired(), Times.Once);
        run.Failure.Error = null;
        var game = await run.Db.Games.SingleAsync();
        game.IntendedPlayersCount = 2;
        await run.Db.SaveChangesAsync();

        Assert.Null(await run.Engine.SetMemberCount(Connection, 2, known));

        Assert.NotEqual(stale.SyncId, cached.SyncId);
        Assert.Equal(0, cached.Version);
        Assert.Equal(2, cached.Engine.Members.Count);
        Assert.NotNull(cached.Engine.InviteCode);
        run.Client.Verify(c => c.ResetRequired(), Times.Exactly(2));
        run.Client.Verify(c => c.EnvelopeChanged(It.IsAny<EnvelopeDelta>()), Times.Never);
        Assert.Null(
            await run.Engine.SetMemberCount(
                Connection,
                2,
                new KnownState(cached.SyncId, cached.Version, cached.Engine.GameVersion)
            )
        );
        run.Client.Verify(c => c.ResetRequired(), Times.Exactly(2));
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
        Assert.Contains(members, m => m.UserId == Member && m.UserName == "Alice" && !m.IsAnonymous);
        Assert.Contains(members, m => m.UserId == Leaver && m.UserName == null && m.IsAnonymous);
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

        Assert.Null(await run.Engine.RemoveMember(Connection, Leaver, Known));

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

        Assert.Equal(-1, await run.Engine.Execute(stranger, Increment, Known));

        run.History.Verify(h => h.LoadCurrent(It.IsAny<Guid>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task RemoveMember_LastMember_ReturnsReasonAndKeepsMembership()
    {
        var run = CreateRun(loads: [Open], appends: []);
        await run.AddGame(Member);

        var result = await run.Engine.RemoveMember(Connection, Member, Known);

        Assert.Equal(MemberCommandRefusal.LastMember, result);
        Assert.Single(await run.Db.GameMembers.ToListAsync());
    }

    [Fact]
    public async Task RemoveMember_MissingTarget_IsNoOp()
    {
        var run = CreateRun(loads: [Open], appends: []);
        await run.AddGame(Member);

        var result = await run.Engine.RemoveMember(Connection, Leaver, Known);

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
        run.Client.Setup(c => c.EnvelopeChanged(It.IsAny<EnvelopeDelta>()))
            .Callback(() => events.Add("publish"))
            .Returns(Task.CompletedTask);

        var result = await run.Engine.RemoveMember(Connection, Leaver, Known);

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
        Assert.Equal(-1, await run.Engine.Execute(target, Increment, Known));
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

        var removal = run.Engine.RemoveMember(Connection, Leaver, Known);
        Task<int> queued;
        try
        {
            var reached = await Task.WhenAny(entered.Task, removal).WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Same(entered.Task, reached);
            queued = run.Engine.Execute(target, Increment, Known);
            Assert.False(queued.IsCompleted);
        }
        finally
        {
            release.TrySetResult();
        }
        Assert.Null(await removal);
        Assert.Equal(-1, await queued);
        run.History.Verify(h => h.LoadCurrent(GameId, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task Execute_MissingHistory_ThrowsWithoutAppending()
    {
        var run = CreateRun(loads: [Open], appends: []);
        run.History.Setup(h => h.LoadCurrent(GameId, It.IsAny<CancellationToken>()))
            .ReturnsAsync((StoredState<TestState>?)null);

        await Assert.ThrowsAsync<InvalidOperationException>(() => run.Engine.Execute(Connection, Increment, Known));

        run.Client.Verify(c => c.EnvelopeChanged(It.IsAny<EnvelopeDelta>()), Times.Never);
    }

    [Fact]
    public async Task Execute_AppendOutcomeUnknown_InvalidatesWarmCache()
    {
        var run = CreateRun(loads: [Open], appends: []);
        await run.AddGame(Member);
        var cached = new GameEnvelope<TestState>(
            Guid.CreateVersion7(),
            0,
            new EngineState(0, InviteCode: null, [new MemberSlot(Member, IsOnline: false)], RewindSummary.Empty),
            Open
        );
        run.Cache.Setup(c => c.Read(GameId, It.IsAny<CancellationToken>())).ReturnsAsync(cached);
        var failure = new InvalidOperationException("unknown append outcome");
        run.History.Setup(h =>
                h.Append(
                    GameId,
                    It.IsAny<int>(),
                    It.IsAny<TestState>(),
                    It.IsAny<StepResult<TestState>>(),
                    It.IsAny<PlayerChoice?>(),
                    It.IsAny<CancellationToken>()
                )
            )
            .ThrowsAsync(failure);

        var thrown = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            run.Engine.Execute(Connection, Increment, Known)
        );
        var snapshot = await run.Engine.GetSnapshot(Connection, knownState: null);

        Assert.Same(failure, thrown);
        Assert.NotNull(snapshot);
        Assert.NotEqual(cached.SyncId, snapshot.Envelope.SyncId);
        run.History.Verify(h => h.LoadCurrent(GameId, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task GetSnapshot_MissingHistory_Throws()
    {
        var run = CreateRun(loads: [Open], appends: []);
        run.History.Setup(h => h.LoadCurrent(GameId, It.IsAny<CancellationToken>()))
            .ReturnsAsync((StoredState<TestState>?)null);

        await Assert.ThrowsAsync<InvalidOperationException>(() => run.Engine.GetSnapshot(Connection, knownState: null));
    }

    [Fact]
    public async Task Execute_AppendRefused_DoesNotReplayAndRequestsReset()
    {
        // given
        var run = CreateRun(loads: [Open], appends: [false, true]);
        await run.AddGame(Member);

        // when
        var executed = await run.Engine.Execute(Connection, Increment, Known, CancellationToken.None);

        // then
        Assert.Equal(-1, executed);
        run.Client.Verify(c => c.ResetRequired(), Times.Once);
    }

    [Fact]
    public async Task Execute_AppendRefusedOnEveryAttempt_ReturnsRejectionAndSendsNothing()
    {
        // given
        var run = CreateRun(loads: [Open], appends: [false, false, false]);
        await run.AddGame(Member);

        // when
        var executed = await run.Engine.Execute(Connection, Increment, Known, CancellationToken.None);

        // then
        Assert.Equal(-1, executed);
        run.Client.Verify(c => c.EnvelopeChanged(It.IsAny<EnvelopeDelta>()), Times.Never);
    }

    [Fact]
    public async Task Execute_StateDoesNotOfferAction_ReturnsRejectionWithoutAppending()
    {
        // given
        var run = CreateRun(loads: [Closed], appends: []);
        await run.AddGame(Member);

        // when
        var executed = await run.Engine.Execute(Connection, Increment, Known, CancellationToken.None);

        // then
        Assert.Equal(-1, executed);
        run.History.Verify(
            h =>
                h.Append(
                    It.IsAny<Guid>(),
                    It.IsAny<int>(),
                    It.IsAny<TestState>(),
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
        var executed = await run.Engine.Execute(Connection, Close, Known, CancellationToken.None);

        // then
        Assert.Equal(1, executed);
        run.Client.Verify(c => c.EnvelopeChanged(It.IsAny<EnvelopeDelta>()), Times.Once);
    }

    [Fact]
    public async Task Execute_NonPlayerStepFollows_ReturnsThePlayerStepVersionNotTheAdvancedOne()
    {
        // given
        var run = CreateRun(loads: [Open], appends: [true, true]);
        await run.AddGame(Member);

        // when
        var executed = await run.Engine.Execute(Connection, Close, Known, CancellationToken.None);

        // then
        Assert.Equal(1, executed);
        run.Client.Verify(c => c.EnvelopeChanged(It.IsAny<EnvelopeDelta>()), Times.Exactly(2));
    }

    [Fact]
    public async Task Execute_AutomaticStepFails_ReturnsCommittedVersionAndRequestsReset()
    {
        var run = CreateRun(loads: [Open], appends: []);
        await run.AddGame(Member);
        run.History.SetupSequence(h =>
                h.Append(
                    GameId,
                    It.IsAny<int>(),
                    It.IsAny<TestState>(),
                    It.IsAny<StepResult<TestState>>(),
                    It.IsAny<PlayerChoice?>(),
                    It.IsAny<CancellationToken>()
                )
            )
            .ReturnsAsync(new StoredState<TestState>(1, Closed))
            .ThrowsAsync(new InvalidOperationException("automatic step"));

        Assert.Equal(1, await run.Engine.Execute(Connection, Close, Known));

        run.Client.Verify(c => c.EnvelopeChanged(It.IsAny<EnvelopeDelta>()), Times.Once);
        run.Client.Verify(c => c.ResetRequired(), Times.Once);
    }

    [Fact]
    public async Task GetSnapshot_AutomaticStepFails_ThrowsAndRequestsReset()
    {
        var run = CreateRun(loads: [Closed], appends: []);
        await run.AddGame(Member);
        run.History.Setup(h =>
                h.Append(
                    GameId,
                    It.IsAny<int>(),
                    It.IsAny<TestState>(),
                    It.IsAny<StepResult<TestState>>(),
                    It.IsAny<PlayerChoice?>(),
                    It.IsAny<CancellationToken>()
                )
            )
            .ThrowsAsync(new InvalidOperationException("automatic step"));

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            run.Engine.GetSnapshot(Connection, knownState: null)
        );

        Assert.Equal("automatic step", error.Message);
        run.Client.Verify(c => c.ResetRequired(), Times.Once);
        run.Client.Verify(c => c.EnvelopeChanged(It.IsAny<EnvelopeDelta>()), Times.Never);
    }

    [Fact]
    public async Task Execute_CacheAndPublicationFail_StillAdvancesWithoutReplaying()
    {
        var run = CreateRun(loads: [Open], appends: [true, true]);
        await run.AddGame(Member);
        run.Cache.Setup(c => c.Write(GameId, It.IsAny<GameEnvelope<TestState>>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("cache"));
        run.Cache.Setup(c => c.Remove(GameId, It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("eviction"));
        run.Client.Setup(c => c.EnvelopeChanged(It.IsAny<EnvelopeDelta>()))
            .ThrowsAsync(new InvalidOperationException("publication"));
        var executed = await run.Engine.Execute(Connection, Close, Known);

        Assert.Equal(1, executed);
        run.Cache.Verify(c => c.Remove(GameId, It.IsAny<CancellationToken>()), Times.Exactly(3));
        run.History.Verify(
            h =>
                h.Append(
                    GameId,
                    It.IsAny<int>(),
                    It.IsAny<TestState>(),
                    It.IsAny<StepResult<TestState>>(),
                    It.IsAny<PlayerChoice?>(),
                    It.IsAny<CancellationToken>()
                ),
            Times.Exactly(2)
        );
        run.Client.Verify(c => c.EnvelopeChanged(It.IsAny<EnvelopeDelta>()), Times.Exactly(2));
        run.Cache.Setup(c => c.Write(GameId, It.IsAny<GameEnvelope<TestState>>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        run.History.Setup(h => h.LoadCurrent(GameId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new StoredState<TestState>(2, Open));
        run.History.Setup(h => h.GetHead(GameId, It.IsAny<CancellationToken>())).ReturnsAsync(2);
        var summary = RewindSummary
            .Empty.ApplyStep(new StepResult<TestState>(Closed), new PlayerChoice(Member, Close))
            .ApplyStep(new StepResult<TestState>(Open));
        run.History.Setup(h => h.GetRewindSummary(GameId, 2, It.IsAny<CancellationToken>())).ReturnsAsync(summary);

        var snapshot = await run.Engine.GetSnapshot(Connection, knownState: null);

        Assert.NotNull(snapshot);
        Assert.Equal(2, snapshot.Envelope.Engine.GameVersion);
    }

    [Fact]
    public async Task Execute_OneRecipientFails_DeliversToRemainingRecipient()
    {
        var run = CreateRun(loads: [OpenPair], appends: [true]);
        await run.AddGame(Member, Leaver);
        var failed = new Mock<IGameClient>();
        var received = new Mock<IGameClient>();
        failed
            .Setup(c => c.EnvelopeChanged(It.IsAny<EnvelopeDelta>()))
            .ThrowsAsync(new InvalidOperationException("transport"));
        Mock.Get(run.Hub.Object.Clients)
            .SetupSequence(c => c.Group(It.IsAny<string>()))
            .Returns(failed.Object)
            .Returns(received.Object);

        Assert.Equal(1, await run.Engine.Execute(Connection, Increment, Known));

        failed.Verify(c => c.EnvelopeChanged(It.IsAny<EnvelopeDelta>()), Times.Once);
        received.Verify(c => c.EnvelopeChanged(It.IsAny<EnvelopeDelta>()), Times.Once);
    }

    [Fact]
    public async Task Execute_AutomaticStep_MaintainsSummaryInCachedEnvelope()
    {
        var run = CreateRun(loads: [Open], appends: [true, true]);
        await run.AddGame(Member);
        var writes = new List<GameEnvelope<TestState>>();
        run.Cache.Setup(c => c.Write(GameId, It.IsAny<GameEnvelope<TestState>>(), It.IsAny<CancellationToken>()))
            .Callback<Guid, GameEnvelope<TestState>, CancellationToken>((_, state, _) => writes.Add(state))
            .Returns(Task.CompletedTask);

        await run.Engine.Execute(Connection, Close, Known);

        Assert.Equal([0, 1, 2], writes.Select(state => state.Engine.Rewind.GameVersion));
        Assert.Equal(new HistoryAction(1, 1, Member, Close), writes[^1].Engine.Rewind.LastAction);
    }

    [Fact]
    public async Task Execute_CacheExpiresAfterRead_UsesTheReadEnvelope()
    {
        var run = CreateRun(loads: [Open], appends: [true]);
        await run.AddGame(Member);
        var envelope = new GameEnvelope<TestState>(
            Guid.CreateVersion7(),
            4,
            new EngineState(0, InviteCode: null, [new MemberSlot(Member, IsOnline: false)], RewindSummary.Empty),
            Open
        );
        run.Cache.SetupSequence(c => c.Read(GameId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(envelope)
            .ReturnsAsync((GameEnvelope<TestState>?)null);

        var executed = await run.Engine.Execute(Connection, Increment, Known);

        Assert.Equal(1, executed);
        run.Cache.Verify(c => c.Read(GameId, It.IsAny<CancellationToken>()), Times.Once);
        run.Cache.Verify(
            c =>
                c.Write(
                    GameId,
                    It.Is<GameEnvelope<TestState>>(state =>
                        state.SyncId == envelope.SyncId && state.Version == 5 && state.Engine.GameVersion == 1
                    ),
                    It.IsAny<CancellationToken>()
                ),
            Times.Once
        );
        run.History.Verify(h => h.LoadCurrent(GameId, It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task GetSnapshot_HealthyCachedEnvelope_UsesStoredMetadataWithoutHistoryReads()
    {
        var run = CreateRun(loads: [Open], appends: []);
        var envelope = new GameEnvelope<TestState>(
            Guid.CreateVersion7(),
            4,
            new EngineState(0, "invite", [new MemberSlot(Member, IsOnline: true)], RewindSummary.Empty),
            Open
        );
        run.Cache.Setup(c => c.Read(GameId, It.IsAny<CancellationToken>())).ReturnsAsync(envelope);

        var snapshot = await run.Engine.GetSnapshot(Connection, knownState: null);

        Assert.NotNull(snapshot);
        Assert.Equal(envelope.SyncId, snapshot.Envelope.SyncId);
        Assert.Equal("invite", snapshot.Envelope.Engine.InviteCode);
        Assert.True(snapshot.Envelope.Engine.Members[0].IsOnline);
        run.History.Verify(h => h.LoadCurrent(It.IsAny<Guid>(), It.IsAny<CancellationToken>()), Times.Never);
        run.History.Verify(h => h.GetHead(It.IsAny<Guid>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task GetSnapshot_ClientAheadWithCurrentCache_PreservesGeneration(bool sameGeneration)
    {
        var run = CreateRun(loads: [Open], appends: []);
        await run.AddGame(Member);
        var envelope = new GameEnvelope<TestState>(
            Guid.CreateVersion7(),
            1,
            new EngineState(0, InviteCode: null, [new MemberSlot(Member, IsOnline: false)], RewindSummary.Empty),
            Open
        );
        run.Cache.Setup(c => c.Read(GameId, It.IsAny<CancellationToken>())).ReturnsAsync(envelope);

        var known = sameGeneration
            ? new KnownState(envelope.SyncId, 2, 0)
            : new KnownState(Guid.CreateVersion7(), 0, 1);
        var snapshot = await run.Engine.GetSnapshot(Connection, known);

        Assert.NotNull(snapshot);
        Assert.Equal(envelope.SyncId, snapshot.Envelope.SyncId);
        Assert.Equal(envelope.Version, snapshot.Envelope.Version);
        run.History.Verify(h => h.LoadCurrent(GameId, It.IsAny<CancellationToken>()), Times.Never);
        run.Cache.Verify(
            c => c.Write(GameId, It.IsAny<GameEnvelope<TestState>>(), It.IsAny<CancellationToken>()),
            Times.Never
        );
    }

    [Fact]
    public async Task GetSnapshot_ClientAheadAndPersistedHeadAdvanced_RebuildsWithNewGeneration()
    {
        var run = CreateRun(loads: [Open], appends: []);
        await run.AddGame(Member);
        var envelope = new GameEnvelope<TestState>(
            Guid.CreateVersion7(),
            1,
            new EngineState(0, InviteCode: null, [new MemberSlot(Member, IsOnline: false)], RewindSummary.Empty),
            Open
        );
        run.Cache.Setup(c => c.Read(GameId, It.IsAny<CancellationToken>())).ReturnsAsync(envelope);
        run.History.Setup(h => h.GetHead(GameId, It.IsAny<CancellationToken>())).ReturnsAsync(1);
        run.History.Setup(h => h.LoadCurrent(GameId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new StoredState<TestState>(1, Open));
        run.History.Setup(h => h.GetRewindSummary(GameId, 1, It.IsAny<CancellationToken>()))
            .ReturnsAsync(RewindSummary.Empty.ApplyStep(new StepResult<TestState>(Open)));

        var snapshot = await run.Engine.GetSnapshot(Connection, new KnownState(envelope.SyncId, 2, 1));

        Assert.NotNull(snapshot);
        Assert.NotEqual(envelope.SyncId, snapshot.Envelope.SyncId);
        Assert.Equal(1, snapshot.Envelope.Engine.GameVersion);
    }

    [Fact]
    public async Task GetSnapshot_ClientAheadAndCapacityChanged_RebuildsWithNewGeneration()
    {
        var run = CreateRun(loads: [Open], appends: []);
        await run.AddGame(Member);
        var game = await run.Db.Games.SingleAsync();
        game.IntendedPlayersCount = 2;
        await run.Db.SaveChangesAsync();
        var envelope = new GameEnvelope<TestState>(
            Guid.CreateVersion7(),
            1,
            new EngineState(0, InviteCode: null, [new MemberSlot(Member, IsOnline: false)], RewindSummary.Empty),
            Open
        );
        run.Cache.Setup(c => c.Read(GameId, It.IsAny<CancellationToken>())).ReturnsAsync(envelope);

        var snapshot = await run.Engine.GetSnapshot(Connection, new KnownState(envelope.SyncId, 2, 0));

        Assert.NotNull(snapshot);
        Assert.NotEqual(envelope.SyncId, snapshot.Envelope.SyncId);
        Assert.Equal(2, snapshot.Envelope.Engine.Members.Count);
    }

    [Fact]
    public async Task GetSnapshot_CacheMissAndClientAhead_RebuildsOnlyOnce()
    {
        var run = CreateRun(loads: [Open], appends: []);
        await run.AddGame(Member);
        run.Cache.Setup(c => c.Read(GameId, It.IsAny<CancellationToken>()))
            .ReturnsAsync((GameEnvelope<TestState>?)null);

        var snapshot = await run.Engine.GetSnapshot(Connection, new KnownState(Guid.CreateVersion7(), 3, 10));

        Assert.NotNull(snapshot);
        Assert.Equal(0, snapshot.Envelope.Engine.GameVersion);
        run.Cache.Verify(c => c.Read(GameId, It.IsAny<CancellationToken>()), Times.Once);
        run.History.Verify(h => h.LoadCurrent(GameId, It.IsAny<CancellationToken>()), Times.Once);
        run.Cache.Verify(
            c => c.Write(GameId, It.IsAny<GameEnvelope<TestState>>(), It.IsAny<CancellationToken>()),
            Times.Once
        );
    }

    [Fact]
    public async Task GetSnapshot_CapacityAboveRulesMaximum_RejectsInvalidPersistedCapacity()
    {
        var run = CreateRun(loads: [Open], appends: []);
        await run.AddGame(Member);
        var game = await run.Db.Games.SingleAsync();
        game.IntendedPlayersCount = 500;
        await run.Db.SaveChangesAsync();

        await Assert.ThrowsAsync<InvalidOperationException>(() => run.Engine.GetSnapshot(Connection, knownState: null));
        run.Cache.Verify(
            c => c.Write(GameId, It.IsAny<GameEnvelope<TestState>>(), It.IsAny<CancellationToken>()),
            Times.Never
        );
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task GetSnapshot_CacheCannotBeUsed_RebuildsState(bool readFailure)
    {
        var run = CreateRun(loads: [Open], appends: []);
        await run.AddGame(Member);
        if (readFailure)
            run.Cache.Setup(c => c.Read(GameId, It.IsAny<CancellationToken>()))
                .ThrowsAsync(new InvalidOperationException());
        else
            run.Cache.Setup(c => c.Read(GameId, It.IsAny<CancellationToken>()))
                .ReturnsAsync((GameEnvelope<TestState>?)null);
        Assert.NotNull(await run.Engine.GetSnapshot(Connection, knownState: null));
        run.History.Verify(h => h.LoadCurrent(GameId, It.IsAny<CancellationToken>()), Times.Once);
        run.Cache.Verify(
            c => c.Write(GameId, It.IsAny<GameEnvelope<TestState>>(), It.IsAny<CancellationToken>()),
            Times.Once
        );
    }

    [Fact]
    public async Task Execute_CancelledWaiter_DoesNotReleaseAnotherOperationGate()
    {
        var firstRun = CreateRun(loads: [Open], appends: [true]);
        var secondRun = CreateRun(loads: [Open], appends: [true], firstRun);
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
        var first = firstRun.Engine.Execute(Connection, Increment, Known);
        await entered.Task;
        using var cancellation = new CancellationTokenSource();
        await cancellation.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            secondRun.Engine.Execute(Connection, Increment, Known, cancellation.Token)
        );

        secondRun.History.Verify(h => h.LoadCurrent(GameId, It.IsAny<CancellationToken>()), Times.Never);
        release.SetResult();
        await first;
        Assert.Equal(1, await secondRun.Engine.Execute(Connection, Increment, Known, CancellationToken.None));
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
                    It.IsAny<int>(),
                    It.IsAny<TestState>(),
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
        Assert.Same(
            firstScope.ServiceProvider.GetRequiredService<GameEnvelopeRecovery>(),
            secondScope.ServiceProvider.GetRequiredService<GameEnvelopeRecovery>()
        );
        Assert.NotSame(
            firstScope.ServiceProvider.GetRequiredService<GameEnvelopeRecovery>(),
            independentScope.ServiceProvider.GetRequiredService<GameEnvelopeRecovery>()
        );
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

    private Mock<IGameHistory<TestState>> CreateRunHistory(TestState[] loads, bool[] appends)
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
                    It.IsAny<int>(),
                    It.IsAny<TestState>(),
                    It.IsAny<StepResult<TestState>>(),
                    It.IsAny<PlayerChoice?>(),
                    It.IsAny<CancellationToken>()
                )
            )
            .ReturnsAsync(
                (
                    Guid _,
                    int previousVersion,
                    TestState _,
                    StepResult<TestState> result,
                    PlayerChoice? _,
                    CancellationToken _
                ) => outcomes.Dequeue() ? new StoredState<TestState>(previousVersion + 1, result.State) : null
            );
        return history;
    }

    private Run CreateRun(TestState[] loads, bool[] appends, Run? shared = null)
    {
        var history = CreateRunHistory(loads, appends);
        var client = new Mock<IGameClient>();
        var groups = new Mock<IGroupManager>();
        var hub = CreateHub(client, groups);

        var failure = new SaveFailure();
        var db = CreateDb(failure);

        var cache = new Mock<IGameStateCache<TestState>>();
        var meterFactory = new ServiceCollection()
            .AddMetrics()
            .BuildServiceProvider()
            .GetRequiredService<IMeterFactory>();
        var sessions = shared?.Sessions ?? new GameSessions(meterFactory, NullLogger<GameSessions>.Instance);
        sessions.Admit(Connection, () => { });
        var mutationGate = shared?.Gate ?? new GameMutationGate(sessions, NullLogger<GameMutationGate>.Instance);
        var recovery = shared?.Recovery ?? new GameEnvelopeRecovery();
        var engine = CreateEngine(
            history.Object,
            cache.Object,
            mutationGate,
            db,
            hub.Object,
            sessions,
            recovery,
            meterFactory
        );
        return new Run(
            engine,
            history,
            client,
            db,
            sessions,
            groups,
            failure,
            cache,
            GameId,
            hub,
            mutationGate,
            recovery
        );
    }

    private static IGameEngine CreateEngine(
        IGameHistory<TestState> history,
        IGameStateCache<TestState> cache,
        GameMutationGate gate,
        ApplicationDbContext db,
        IHubContext<GameHub, IGameClient> hub,
        GameSessions sessions,
        GameEnvelopeRecovery recovery,
        IMeterFactory meterFactory
    )
    {
        var rules = new TestRules();
        var gameRules = new GameRules<TestConfiguration, TestState, TestView>(rules, rules, rules);
        var projection = new MemberViewProjection<TestState, TestView>(
            gameRules.Processor,
            gameRules.Projector,
            Options.Create(new JsonHubProtocolOptions())
        );
        var envelopes = new GameEnvelopeCoordinator<TestConfiguration, TestState, TestView>(
            gameRules,
            history,
            cache,
            db,
            hub,
            projection,
            sessions,
            recovery,
            new RewindProposalObserver(
                new TablierMetrics(meterFactory),
                TimeProvider.System,
                NullLogger<RewindProposalObserver>.Instance
            ),
            NullLogger<GameEnvelopeCoordinator<TestConfiguration, TestState, TestView>>.Instance
        );
        var gameplay = new GameGameplay<TestConfiguration, TestState, TestView>(
            gameRules,
            history,
            gate,
            envelopes,
            projection,
            new RewindExecution<TestState>(
                gameRules.Processor,
                history,
                db,
                TimeProvider.System,
                new TablierMetrics(meterFactory)
            ),
            NullLogger<GameGameplay<TestConfiguration, TestState, TestView>>.Instance
        );
        var membership = new GameMembership<TestConfiguration, TestState, TestView>(
            gameRules,
            history,
            gate,
            db,
            hub,
            sessions,
            new GameMemberRevocation(sessions, hub, TimeProvider.System, NullLogger<GameMemberRevocation>.Instance),
            TimeProvider.System,
            gameplay,
            envelopes,
            NullLogger<GameMembership<TestConfiguration, TestState, TestView>>.Instance
        );
        return new MeteredGameEngine<TestConfiguration, TestState, TestView>(
            membership,
            gameplay,
            new TablierMetrics(meterFactory),
            TimeProvider.System
        );
    }

    private Mock<IGameHistory<TestState>> CreateHistory()
    {
        var history = new Mock<IGameHistory<TestState>>();
        history.Setup(h => h.GetHead(GameId, It.IsAny<CancellationToken>())).ReturnsAsync(0);
        history
            .Setup(h => h.GetRewindSummary(GameId, It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(RewindSummary.Empty);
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
        IGameEngine Engine,
        Mock<IGameHistory<TestState>> History,
        Mock<IGameClient> Client,
        ApplicationDbContext Db,
        GameSessions Sessions,
        Mock<IGroupManager> Groups,
        SaveFailure Failure,
        Mock<IGameStateCache<TestState>> Cache,
        Guid GameId,
        Mock<IHubContext<GameHub, IGameClient>> Hub,
        GameMutationGate Gate,
        GameEnvelopeRecovery Recovery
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
        public MemberCountLimits MemberCountLimits { get; } = new(1, 128);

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
