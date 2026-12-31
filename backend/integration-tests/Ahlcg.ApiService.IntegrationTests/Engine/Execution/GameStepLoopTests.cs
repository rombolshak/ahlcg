using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using Ahlcg.ApiService.IntegrationTests.Fixture;
using Ahlcg.Rules.Fixture;
using Json.Patch;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Tablier.Engine.History;
using Tablier.Games;

namespace Ahlcg.ApiService.IntegrationTests.Engine.Execution;

[Collection(AppCollection.Name)]
public class GameStepLoopTests(AppFixture fixture)
{
    private static readonly string[] OfferedActions =
    [
        "shared:inc",
        "shared:dec",
        "secret:inc",
        "secret:dec",
        "reveal",
    ];

    [Fact]
    public async Task GetState_Member_ReturnsVersionViewAndEveryAction()
    {
        var cookies = new CookieContainer();
        using var client = fixture.CreateClient(cookies);
        await HubTestSupport.LoginAnonymously(fixture, client);
        var gameId = await HubTestSupport.CreateGame(client);
        await using var connection = HubTestSupport.BuildConnection(fixture, cookies, $"gameId={gameId}");
        await connection.StartAsync();

        var sync = await connection.InvokeAsync<JsonElement?>(nameof(GameHub.GetState), (object?)null);

        Assert.NotNull(sync);
        var envelope = sync.Value.GetProperty("envelope");
        Assert.NotEqual(Guid.Empty, envelope.GetProperty("syncId").GetGuid());
        Assert.False(envelope.TryGetProperty("memberId", out _));
        var rewind = envelope.GetProperty("engine").GetProperty("rewind");
        Assert.Equal(JsonValueKind.Array, rewind.GetProperty("targets").ValueKind);
        Assert.Equal(JsonValueKind.Null, rewind.GetProperty("proposal").ValueKind);
        Assert.False(envelope.GetProperty("engine").TryGetProperty("rewindTargets", out _));
        Assert.Equal(1, sync.Value.GetProperty("envelope").GetProperty("engine").GetProperty("gameVersion").GetInt32());
        var view = sync.Value.GetProperty("envelope").GetProperty("game");
        Assert.Equal(0, view.GetProperty("shared").GetInt32());
        Assert.Equal(0, view.GetProperty("ownSecret").GetInt32());
        Assert.Equal(JsonValueKind.Null, view.GetProperty("revealed").ValueKind);
        var actions = sync.Value.GetProperty("actions").EnumerateObject().Select(a => a.Name);
        Assert.Equal(OfferedActions.Order(StringComparer.Ordinal), actions.Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task RequestRewind_OnlyRequesterActed_AppendsAndPublishesDestination()
    {
        await using var game = await StartGameAsync();
        Assert.Equal(2, await game.Execute("shared:inc"));
        var destination = await game.GetStateAsync();
        Assert.Equal(3, await game.Execute("shared:inc"));
        var source = await game.GetStateAsync();
        var targets = source.GetProperty("envelope").GetProperty("engine").GetProperty("rewind").GetProperty("targets");
        Assert.Contains(targets.EnumerateArray(), target =>
            target.GetProperty("checkpointId").GetString() == "undo" && target.GetProperty("version").GetInt32() == 2
        );

        Assert.True(
            await game.Connection.InvokeAsync<bool>(
                nameof(GameHub.RequestRewind),
                "undo",
                HubTestSupport.GetKnownState(source)
            )
        );

        var after = await game.GetStateAsync();
        var engine = after.GetProperty("envelope").GetProperty("engine");
        Assert.Equal(4, engine.GetProperty("gameVersion").GetInt32());
        Assert.Equal("rewound", engine.GetProperty("rewind").GetProperty("proposal").GetProperty("status").GetString());
        var proposal = engine.GetProperty("rewind").GetProperty("proposal");
        Assert.Equal(
            [game.UserId],
            proposal.GetProperty("requiredVoterIds").EnumerateArray().Select(id => id.GetString())
        );
        Assert.Equal(
            [game.UserId],
            proposal.GetProperty("approvedVoterIds").EnumerateArray().Select(id => id.GetString())
        );
        Assert.Equal(
            destination.GetProperty("envelope").GetProperty("game").GetRawText(),
            after.GetProperty("envelope").GetProperty("game").GetRawText()
        );
    }

    [Fact]
    public async Task GetState_ActionPatches_TurnTheViewIntoTheViewAfterTheAction()
    {
        var cookies = new CookieContainer();
        using var client = fixture.CreateClient(cookies);
        await HubTestSupport.LoginAnonymously(fixture, client);
        var gameId = await HubTestSupport.CreateGame(client);
        await using var connection = HubTestSupport.BuildConnection(fixture, cookies, $"gameId={gameId}");
        await connection.StartAsync();
        var sync = await connection.InvokeAsync<JsonElement?>(nameof(GameHub.GetState), (object?)null);
        Assert.NotNull(sync);

        var shared = Apply(sync.Value, "shared:inc");
        var secret = Apply(sync.Value, "secret:inc");
        var reveal = Apply(sync.Value, "reveal");

        Assert.Equal(1, shared["shared"]!.GetValue<int>());
        Assert.Equal(1, secret["ownSecret"]!.GetValue<int>());
        Assert.Equal(0, reveal["shared"]!.GetValue<int>());
        Assert.Equal(0, reveal["ownSecret"]!.GetValue<int>());
        Assert.Null(reveal["revealed"]);
    }

    [Fact]
    public async Task Connect_NonMember_ExitsAndCloses()
    {
        var ownerCookies = new CookieContainer();
        using var owner = fixture.CreateClient(ownerCookies);
        await HubTestSupport.LoginAnonymously(fixture, owner);
        var gameId = await HubTestSupport.CreateGame(owner);
        var outsiderCookies = new CookieContainer();
        using var outsider = fixture.CreateClient(outsiderCookies);
        await HubTestSupport.LoginAnonymously(fixture, outsider);
        await using var connection = HubTestSupport.BuildConnection(fixture, outsiderCookies, $"gameId={gameId}");
        var exited = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        connection.On<string>(nameof(IGameClient.Exit), reason => exited.TrySetResult(reason));
        var closed = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        connection.Closed += _ =>
        {
            closed.TrySetResult(true);
            return Task.CompletedTask;
        };
        await connection.StartAsync();
        Assert.Equal("NotAMember", await HubTestSupport.AwaitWithTimeout(exited.Task));
        await HubTestSupport.AwaitWithTimeout(closed.Task);
        Assert.Equal(HubConnectionState.Disconnected, connection.State);
    }

    [Fact]
    public async Task Execute_OfferedAction_CommitsAndSendsStateChanged()
    {
        await using var game = await StartGameAsync();
        var sync = await game.GetStateAsync();

        var executed = await game.Execute("shared:inc");

        var change = await game.NextChangeAsync();
        Assert.Equal(2, executed);
        Assert.Equal(
            sync.GetProperty("envelope").GetProperty("version").GetInt32() + 1,
            change.GetProperty("version").GetInt32()
        );
        Assert.Equal(JsonValueKind.Array, change.GetProperty("enginePatch").ValueKind);
        Assert.Equal(JsonValueKind.Array, change.GetProperty("gamePatch").ValueKind);
        Assert.Equal(1, ApplyView(sync, change)["shared"]!.GetValue<int>());
        var actions = change.GetProperty("actions").EnumerateObject().Select(a => a.Name);
        Assert.Equal(OfferedActions.Order(StringComparer.Ordinal), actions.Order(StringComparer.Ordinal));
    }

    [Theory]
    [InlineData("shared:inc")]
    [InlineData("shared:dec")]
    [InlineData("secret:inc")]
    [InlineData("secret:dec")]
    [InlineData("reveal")]
    public async Task Execute_Action_ProducesTheViewItsPatchPromised(string action)
    {
        await using var game = await StartGameAsync();
        var sync = await game.GetStateAsync();
        var promised = Apply(sync, action);

        await game.Execute(action);

        var firstChange = await game.NextChangeAsync();
        var actual =
            action == "reveal"
                ? ApplyView(sync, firstChange)
                : JsonNode.Parse(
                    (await game.GetStateAsync()).GetProperty("envelope").GetProperty("game").GetRawText()
                )!;
        Assert.True(JsonNode.DeepEquals(promised, actual));
    }

    [Fact]
    public async Task Execute_ActionNotOffered_ReturnsRejectionAndChangesNothing()
    {
        await using var game = await StartGameAsync();

        var executed = await game.Execute("nope");

        Assert.Equal(-1, executed);
        Assert.False(await game.HasChangeWithin(TimeSpan.FromMilliseconds(500)));
        await using var db = fixture.CreateDbContext();
        Assert.Equal(1, await db.GameSteps.CountAsync(s => s.GameId == game.GameId));
    }

    [Fact]
    public async Task Execute_Reveal_SendsThePendingVersionThenTheAdvancedOne()
    {
        await using var game = await StartGameAsync();
        var sync = await game.GetStateAsync();

        var executed = await game.Execute("reveal");

        Assert.Equal(2, executed);
        var pending = await game.NextChangeAsync();
        var advanced = await game.NextChangeAsync();
        Assert.Equal(
            sync.GetProperty("envelope").GetProperty("version").GetInt32() + 1,
            pending.GetProperty("version").GetInt32()
        );
        Assert.Empty(pending.GetProperty("actions").EnumerateObject());
        Assert.Equal(pending.GetProperty("version").GetInt32() + 1, advanced.GetProperty("version").GetInt32());
        Assert.Empty(ApplyView(sync, pending)["actingPlayers"]!.AsArray());
        var advancedView = ApplyView(sync, pending, advanced);
        Assert.Equal([game.UserId], advancedView["actingPlayers"]!.AsArray().Select(p => p!.GetValue<string>()));
        var revealed = advancedView["revealed"]!.GetValue<int>();
        Assert.InRange(revealed, -10, 10);
        var actions = advanced.GetProperty("actions").EnumerateObject().Select(a => a.Name);
        Assert.Equal(OfferedActions.Order(StringComparer.Ordinal), actions.Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task Execute_ConcurrentConnections_CommitConsecutiveVersions()
    {
        await using var first = await StartGameAsync();
        await using var second = await first.ConnectAgainAsync();
        var before = await first.GetStateAsync();
        var secondState = await second.GetStateAsync();
        Assert.Equal(
            before.GetProperty("envelope").GetProperty("version").GetInt32(),
            secondState.GetProperty("envelope").GetProperty("version").GetInt32()
        );
        Assert.False(await first.HasChangeWithin(TimeSpan.FromMilliseconds(500)));

        var results = await Task.WhenAll(first.Execute("shared:inc"), second.Execute("shared:inc"));

        Assert.Equal([2, 3], results.Order());
        await using var db = fixture.CreateDbContext();
        var versions = await db
            .GameSteps.Where(s => s.GameId == first.GameId)
            .OrderBy(s => s.Version)
            .Select(s => s.Version)
            .ToListAsync();
        Assert.Equal([1, 2, 3], versions);
        var sync = await first.GetStateAsync();
        Assert.Equal(3, sync.GetProperty("envelope").GetProperty("engine").GetProperty("gameVersion").GetInt32());
        Assert.Equal(2, sync.GetProperty("envelope").GetProperty("game").GetProperty("shared").GetInt32());
    }

    [Fact]
    public async Task GetState_AfterExecute_ReportsTheLatestCommittedVersion()
    {
        await using var game = await StartGameAsync();
        await game.Execute("reveal");
        await game.Execute("shared:inc");

        var sync = await game.GetStateAsync();

        await using var db = fixture.CreateDbContext();
        var latest = await db.GameSteps.Where(s => s.GameId == game.GameId).MaxAsync(s => s.Version);
        Assert.Equal(latest, sync.GetProperty("envelope").GetProperty("engine").GetProperty("gameVersion").GetInt32());
    }

    [Fact]
    public async Task Join_OpenSeat_PublishesRosterInviteAndGameTogether()
    {
        await using var owner = await StartGameAsync();
        var initial = await owner.GetStateAsync();
        Assert.Null(
            await owner.Connection.InvokeAsync<string?>(
                nameof(GameHub.SetMemberCount),
                2,
                HubTestSupport.GetKnownState(initial)
            )
        );
        var capacityChange = await owner.NextChangeAsync();
        Assert.Equal(JsonValueKind.Null, capacityChange.GetProperty("actions").ValueKind);
        Assert.Empty(capacityChange.GetProperty("gamePatch").EnumerateArray());
        var before = await owner.GetStateAsync();
        var code = before.GetProperty("envelope").GetProperty("engine").GetProperty("inviteCode").GetString();
        Assert.NotNull(code);
        var cookies = new CookieContainer();
        using var client = fixture.CreateClient(cookies);
        var newcomer = await HubTestSupport.LoginAnonymously(fixture, client);

        (
            await client.PostAsJsonAsync("/games/join", new GameEndpoints.JoinGameRequest(code))
        ).EnsureSuccessStatusCode();

        var change = await owner.NextChangeAsync();
        Assert.Equal(
            before.GetProperty("envelope").GetProperty("version").GetInt32() + 1,
            change.GetProperty("version").GetInt32()
        );
        var engine = JsonNode.Parse(before.GetProperty("envelope").GetProperty("engine").GetRawText())!;
        var result = change.GetProperty("enginePatch").Deserialize<JsonPatch>()!.Apply(engine);
        Assert.True(result.IsSuccess, result.Error);
        Assert.Null(result.Result!["inviteCode"]);
        Assert.Contains(result.Result["members"]!.AsArray(), slot => slot!["userId"]?.GetValue<string>() == newcomer);
        Assert.Equal(nameof(SecretSign.Zero), ApplyView(before, change)["others"]![newcomer]!.GetValue<string>());
        Assert.False(await owner.HasChangeWithin(TimeSpan.FromMilliseconds(500)));
    }

    [Fact]
    public async Task GetState_MemberJoinedAfterCreation_ShowsTheirCounterAndTellsTheOwner()
    {
        await using var owner = await StartGameAsync();
        var ownerSync = await owner.GetStateAsync();
        await using var newcomer = await JoinMember(owner);

        var sync = await newcomer.GetStateAsync();

        Assert.Equal(0, sync.GetProperty("envelope").GetProperty("game").GetProperty("ownSecret").GetInt32());
        var actions = sync.GetProperty("actions").EnumerateObject().Select(a => a.Name);
        Assert.Empty(actions);
        var change = await owner.NextChangeAsync();
        Assert.True(change.GetProperty("version").GetInt32() > 0);
        var others = ApplyView(ownerSync, change)["others"]!.AsObject();
        Assert.Equal(nameof(SecretSign.Zero), others[newcomer.UserId]!.GetValue<string>());
        Assert.False(await newcomer.HasChangeWithin(TimeSpan.FromMilliseconds(500)));
    }

    [Fact]
    public async Task Execute_SharedAction_ReachesBothMembersAtTheSameVersion()
    {
        var (owner, member) = await StartSharedGameAsync();
        await using var _ = owner;
        await using var __ = member;
        var ownerSync = await owner.GetStateAsync();
        var memberSync = await member.GetStateAsync();

        var executed = await owner.Execute("shared:inc");

        Assert.Equal(HubTestSupport.GetKnownState(ownerSync).GameVersion + 1, executed);
        var ownerChange = await owner.NextChangeAsync();
        var memberChange = await member.NextChangeAsync();
        Assert.Equal(
            ownerSync.GetProperty("envelope").GetProperty("version").GetInt32() + 1,
            ownerChange.GetProperty("version").GetInt32()
        );
        Assert.Equal(ownerChange.GetProperty("version").GetInt32(), memberChange.GetProperty("version").GetInt32());
        Assert.Equal(1, ApplyView(ownerSync, ownerChange)["shared"]!.GetValue<int>());
        Assert.Equal(1, ApplyView(memberSync, memberChange)["shared"]!.GetValue<int>());
    }

    [Fact]
    public async Task Execute_SecretAction_NeverShowsTheValueToTheOtherMember()
    {
        var (owner, member) = await StartSharedGameAsync();
        await using var _ = owner;
        await using var __ = member;
        var before = await member.GetStateAsync();

        await owner.Execute("secret:inc");
        await owner.Execute("secret:inc");

        var changes = new[] { await member.NextChangeAsync(), await member.NextChangeAsync() };
        var after = await member.GetStateAsync();
        foreach (var held in new[] { before, after })
        {
            AssertOthersHoldOnlySigns(held.GetProperty("envelope").GetProperty("game"));
            foreach (var patch in held.GetProperty("actions").EnumerateObject())
                AssertPatchHoldsOnlySigns(patch.Value, owner.UserId);
        }

        foreach (var change in changes)
        {
            AssertPatchHoldsOnlySigns(change.GetProperty("gamePatch"), owner.UserId);
            foreach (var patch in change.GetProperty("actions").EnumerateObject())
                AssertPatchHoldsOnlySigns(patch.Value, owner.UserId);
        }

        var view = after.GetProperty("envelope").GetProperty("game");
        Assert.Equal(0, view.GetProperty("ownSecret").GetInt32());
        Assert.Equal(nameof(SecretSign.Positive), view.GetProperty("others").GetProperty(owner.UserId).GetString());
    }

    [Fact]
    public async Task AnswerRewind_ConcurrentFinalApprovals_AppendsOnce()
    {
        var (owner, guest) = await StartSharedGameAsync();
        await using var _ = owner;
        await using var __ = guest;
        await using var secondGuest = await guest.ConnectAgainAsync();
        for (var i = 0; i < 3; i++)
            Assert.True(await owner.Execute(FixtureActions.SharedIncrement) > 0);
        Assert.True(await owner.Execute($"{FixtureActions.DelegatePrefix}{guest.UserId}") > 0);
        Assert.True(await guest.Execute(FixtureActions.SecretIncrement) > 0);
        var source = await owner.GetStateAsync();
        var known = HubTestSupport.GetKnownState(source);
        Assert.True(
            await owner.Connection.InvokeAsync<bool>(nameof(GameHub.RequestRewind), $"turn:{owner.UserId}", known)
        );
        var pending = await guest.GetStateAsync();
        var proposal = pending
            .GetProperty("envelope")
            .GetProperty("engine")
            .GetProperty("rewind")
            .GetProperty("proposal");
        Assert.Equal("pending", proposal.GetProperty("status").GetString());
        var voters = proposal.GetProperty("requiredVoterIds").EnumerateArray().Select(id => id.GetString()).ToArray();
        Assert.Equal(2, voters.Length);
        Assert.Contains(owner.UserId, voters);
        Assert.Contains(guest.UserId, voters);
        Assert.Equal(
            owner.UserId,
            Assert.Single(proposal.GetProperty("approvedVoterIds").EnumerateArray()).GetString()
        );
        var id = proposal.GetProperty("id").GetGuid();
        var guestKnown = HubTestSupport.GetKnownState(pending);

        var answers = await Task.WhenAll(
            guest.Connection.InvokeAsync<bool>(nameof(GameHub.AnswerRewind), id, true, guestKnown),
            secondGuest.Connection.InvokeAsync<bool>(nameof(GameHub.AnswerRewind), id, true, guestKnown)
        );

        Assert.Single(answers, answer => answer);
        var after = await owner.GetStateAsync();
        Assert.Equal(known.GameVersion + 1, HubTestSupport.GetKnownState(after).GameVersion);
        Assert.Equal(
            "rewound",
            after
                .GetProperty("envelope")
                .GetProperty("engine")
                .GetProperty("rewind")
                .GetProperty("proposal")
                .GetProperty("status")
                .GetString()
        );
    }

    [Fact]
    public async Task AnswerRewind_CancelRacesFinalApproval_OnlyOneDecisionWins()
    {
        var (owner, guest) = await StartSharedGameAsync();
        await using var _ = owner;
        await using var __ = guest;
        for (var i = 0; i < 3; i++)
            Assert.True(await owner.Execute(FixtureActions.SharedIncrement) > 0);
        Assert.True(await owner.Execute($"{FixtureActions.DelegatePrefix}{guest.UserId}") > 0);
        Assert.True(await guest.Execute(FixtureActions.SecretIncrement) > 0);
        var source = await owner.GetStateAsync();
        var sourceKnown = HubTestSupport.GetKnownState(source);
        Assert.True(
            await owner.Connection.InvokeAsync<bool>(nameof(GameHub.RequestRewind), $"turn:{owner.UserId}", sourceKnown)
        );
        var pending = await guest.GetStateAsync();
        var proposal = pending
            .GetProperty("envelope")
            .GetProperty("engine")
            .GetProperty("rewind")
            .GetProperty("proposal");
        var id = proposal.GetProperty("id").GetGuid();
        var known = HubTestSupport.GetKnownState(pending);

        var answers = await Task.WhenAll(
            owner.Connection.InvokeAsync<bool>(nameof(GameHub.AnswerRewind), id, false, known),
            guest.Connection.InvokeAsync<bool>(nameof(GameHub.AnswerRewind), id, true, known)
        );

        Assert.Single(answers, answer => answer);
        var after = await owner.GetStateAsync();
        var terminal = after
            .GetProperty("envelope")
            .GetProperty("engine")
            .GetProperty("rewind")
            .GetProperty("proposal");
        Assert.Equal(answers[0] ? "rejected" : "rewound", terminal.GetProperty("status").GetString());
        Assert.Equal(sourceKnown.GameVersion + (answers[1] ? 1 : 0), HubTestSupport.GetKnownState(after).GameVersion);
    }

    [Fact]
    public async Task AnswerRewind_PlayRacesFinalApproval_SerializesBothDecisions()
    {
        var (owner, guest) = await StartSharedGameAsync();
        await using var _ = owner;
        await using var __ = guest;
        for (var i = 0; i < 3; i++)
            Assert.True(await owner.Execute(FixtureActions.SharedIncrement) > 0);
        Assert.True(await owner.Execute($"{FixtureActions.DelegatePrefix}{guest.UserId}") > 0);
        Assert.True(await guest.Execute(FixtureActions.SecretIncrement) > 0);
        var source = await owner.GetStateAsync();
        var sourceKnown = HubTestSupport.GetKnownState(source);
        Assert.True(
            await owner.Connection.InvokeAsync<bool>(nameof(GameHub.RequestRewind), $"turn:{owner.UserId}", sourceKnown)
        );
        var pending = await guest.GetStateAsync();
        var proposal = pending
            .GetProperty("envelope")
            .GetProperty("engine")
            .GetProperty("rewind")
            .GetProperty("proposal");
        var id = proposal.GetProperty("id").GetGuid();
        var known = HubTestSupport.GetKnownState(pending);

        var action = owner.Connection.InvokeAsync<int>(nameof(GameHub.Execute), FixtureActions.SharedIncrement, known);
        var approval = guest.Connection.InvokeAsync<bool>(nameof(GameHub.AnswerRewind), id, true, known);
        await Task.WhenAll(action, approval);

        Assert.True(await action > 0);
        var accepted = await approval;
        var after = await owner.GetStateAsync();
        var terminal = after
            .GetProperty("envelope")
            .GetProperty("engine")
            .GetProperty("rewind")
            .GetProperty("proposal");
        Assert.Equal(accepted ? "rewound" : "invalidated", terminal.GetProperty("status").GetString());
        Assert.Equal(sourceKnown.GameVersion + (accepted ? 2 : 1), HubTestSupport.GetKnownState(after).GameVersion);
    }

    [Fact]
    public async Task Execute_DelegatedAction_RecordsGuestAndReconstructsTurnCheckpoint()
    {
        var (owner, guest) = await StartSharedGameAsync();
        await using var _ = owner;
        await using var __ = guest;
        for (var i = 0; i < 3; i++)
            Assert.True(await owner.Execute(FixtureActions.SharedIncrement) > 0);
        var before = await owner.GetStateAsync();
        var checkpoint = HubTestSupport.GetKnownState(before).GameVersion;
        Assert.True(checkpoint > 0);
        Assert.True(await owner.Execute($"{FixtureActions.DelegatePrefix}{guest.UserId}") > checkpoint);
        var guestVersion = await guest.Execute(FixtureActions.SecretIncrement);
        Assert.True(guestVersion > checkpoint);

        await using var db = fixture.CreateDbContext();
        var history = new GameHistory<FixtureState>(db, NullLogger<GameHistory<FixtureState>>.Instance);
        var actors = await history.GetActorsForRange(owner.GameId, checkpoint, guestVersion);
        Assert.Contains(owner.UserId, actors);
        Assert.Contains(guest.UserId, actors);
        var reconstructed = await history.LoadAt(owner.GameId, checkpoint);
        Assert.Equal(owner.UserId, reconstructed.State.TurnOwnerId);
        Assert.Equal(3, reconstructed.State.ActionsRemaining);
        var summary = await history.GetRewindSummary(owner.GameId, guestVersion);
        Assert.Equal(checkpoint, summary.GetTargets()[$"turn:{owner.UserId}"]);

        var current = await owner.GetStateAsync();
        Assert.Null(
            await owner.Connection.InvokeAsync<string?>(
                nameof(GameHub.RemoveMember),
                guest.UserId,
                HubTestSupport.GetKnownState(current)
            )
        );
        var afterRemoval = await owner.GetStateAsync();
        var removalVersion = HubTestSupport.GetKnownState(afterRemoval).GameVersion;
        var afterSummary = await history.GetRewindSummary(owner.GameId, removalVersion);
        Assert.Empty(afterSummary.GetTargets());
    }

    [Fact]
    public async Task RemoveMember_WhileConnected_ShrinksTheRemainingViewAndLocksOutTheRemoved()
    {
        var (owner, member) = await StartSharedGameAsync();
        await using var _ = owner;
        await using var __ = member;
        var ownerSync = await owner.GetStateAsync();
        var response = await owner.Connection.InvokeAsync<string?>(
            nameof(GameHub.RemoveMember),
            member.UserId,
            HubTestSupport.GetKnownState(ownerSync)
        );

        Assert.Null(response);
        var change = await owner.NextChangeAsync();
        Assert.Equal(
            ownerSync.GetProperty("envelope").GetProperty("version").GetInt32() + 1,
            change.GetProperty("version").GetInt32()
        );
        var others = ApplyView(ownerSync, change)["others"]!.AsObject();
        Assert.False(others.ContainsKey(member.UserId));
        var engine = JsonNode.Parse(ownerSync.GetProperty("envelope").GetProperty("engine").GetRawText())!;
        var result = change.GetProperty("enginePatch").Deserialize<JsonPatch>()!.Apply(engine);
        Assert.True(result.IsSuccess, result.Error);
        Assert.DoesNotContain(result.Result!["members"]!.AsArray(), slot =>
            slot?["userId"]?.GetValue<string>() == member.UserId
        );
        Assert.Equal("NotAMember", await HubTestSupport.AwaitWithTimeout(member.Exited));
        Assert.Equal(
            -1,
            await member.Connection.InvokeAsync<int>(
                nameof(GameHub.Execute),
                "shared:inc",
                HubTestSupport.GetKnownState(ownerSync)
            )
        );
    }

    [Fact]
    public async Task GetState_SharedGame_ListsEveryMemberActingOrderedForBoth()
    {
        var (owner, member) = await StartSharedGameAsync();
        await using var _ = owner;
        await using var __ = member;

        var ownerSync = await owner.GetStateAsync();
        var memberSync = await member.GetStateAsync();

        string[] expected = [owner.UserId];
        foreach (var sync in new[] { ownerSync, memberSync })
        {
            var acting = sync.GetProperty("envelope").GetProperty("game").GetProperty("actingPlayers").EnumerateArray();
            Assert.Equal(expected, acting.Select(p => p.GetString()));
        }
    }

    [Fact]
    public async Task InviteCode_JoinFillsTheTable_OwnerAndJoinerBothReceiveNoCode()
    {
        var ownerCookies = new CookieContainer();
        using var owner = fixture.CreateClient(ownerCookies);
        await HubTestSupport.LoginAnonymously(fixture, owner);
        var gameId = await HubTestSupport.CreateGame(owner);
        await using var ownerConnection = HubTestSupport.BuildConnection(fixture, ownerCookies, $"gameId={gameId}");
        await ownerConnection.StartAsync();
        var initial = await HubTestSupport.GetSnapshot(ownerConnection);
        Assert.Equal(
            JsonValueKind.Null,
            initial.GetProperty("envelope").GetProperty("engine").GetProperty("inviteCode").ValueKind
        );
        Assert.Null(
            await ownerConnection.InvokeAsync<string?>(
                nameof(GameHub.SetMemberCount),
                2,
                HubTestSupport.GetKnownState(initial)
            )
        );
        var opened = await HubTestSupport.GetSnapshot(ownerConnection);
        var code = opened.GetProperty("envelope").GetProperty("engine").GetProperty("inviteCode").GetString();
        Assert.NotNull(code);
        Assert.Equal(6, code.Length);

        var joinerCookies = new CookieContainer();
        using var joiner = fixture.CreateClient(joinerCookies);
        await HubTestSupport.LoginAnonymously(fixture, joiner);
        var join = await joiner.PostAsJsonAsync("/games/join", new GameEndpoints.JoinGameRequest(code));
        join.EnsureSuccessStatusCode();

        var closed = await HubTestSupport.GetSnapshot(ownerConnection);
        Assert.Equal(
            JsonValueKind.Null,
            closed.GetProperty("envelope").GetProperty("engine").GetProperty("inviteCode").ValueKind
        );
        await using var joinerConnection = HubTestSupport.BuildConnection(fixture, joinerCookies, $"gameId={gameId}");
        await joinerConnection.StartAsync();
        var joined = await HubTestSupport.GetSnapshot(joinerConnection);
        Assert.Equal(
            JsonValueKind.Null,
            joined.GetProperty("envelope").GetProperty("engine").GetProperty("inviteCode").ValueKind
        );
    }

    private async Task<GameRun> StartGameAsync()
    {
        var cookies = new CookieContainer();
        using var client = fixture.CreateClient(cookies);
        var userId = await HubTestSupport.LoginAnonymously(fixture, client);
        var gameId = await HubTestSupport.CreateGame(client);
        return await GameRun.ConnectAsync(fixture, cookies, gameId, userId);
    }

    private async Task<GameRun> JoinMember(GameRun owner)
    {
        var cookies = new CookieContainer();
        using var client = fixture.CreateClient(cookies);
        var userId = await HubTestSupport.LoginAnonymously(fixture, client);
        Assert.Null(
            await owner.Connection.InvokeAsync<string?>(
                nameof(GameHub.SetMemberCount),
                2,
                HubTestSupport.GetKnownState(await owner.GetStateAsync())
            )
        );
        await owner.NextChangeAsync();
        string? code;
        do
        {
            code = await owner.ReadNextInvite();
        } while (code is null);
        var joined = await client.PostAsJsonAsync("/games/join", new GameEndpoints.JoinGameRequest(code));
        joined.EnsureSuccessStatusCode();
        return await GameRun.ConnectAsync(fixture, cookies, owner.GameId, userId);
    }

    private async Task<(GameRun Owner, GameRun Member)> StartSharedGameAsync()
    {
        var owner = await StartGameAsync();
        var member = await JoinMember(owner);
        await member.GetStateAsync();
        await owner.NextChangeAsync();
        await owner.NextChangeAsync();
        return (owner, member);
    }

    private sealed class GameRun : IAsyncDisposable
    {
        private readonly AppFixture _fixture;
        private readonly Channel<JsonElement> _changes = Channel.CreateUnbounded<JsonElement>();
        private readonly TaskCompletionSource<string> _exited = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _snapshotVersion = -1;

        private GameRun(
            AppFixture fixture,
            CookieContainer cookies,
            Guid gameId,
            string userId,
            HubConnection connection
        )
        {
            _fixture = fixture;
            Cookies = cookies;
            GameId = gameId;
            UserId = userId;
            Connection = connection;
            connection.On<JsonElement>(nameof(IGameClient.EnvelopeChanged), change => _changes.Writer.TryWrite(change));
            connection.On<string>(nameof(IGameClient.Exit), reason => _exited.TrySetResult(reason));
        }

        public CookieContainer Cookies { get; }

        public Guid GameId { get; }

        public string UserId { get; }

        public HubConnection Connection { get; }

        public Task<string> Exited => _exited.Task;

        public static async Task<GameRun> ConnectAsync(
            AppFixture fixture,
            CookieContainer cookies,
            Guid gameId,
            string userId
        )
        {
            var connection = HubTestSupport.BuildConnection(fixture, cookies, $"gameId={gameId}");
            var run = new GameRun(fixture, cookies, gameId, userId, connection);
            await connection.StartAsync();
            return run;
        }

        public Task<GameRun> ConnectAgainAsync() => ConnectAsync(_fixture, Cookies, GameId, UserId);

        public async Task<JsonElement> GetStateAsync()
        {
            var sync = await Connection.InvokeAsync<JsonElement?>(nameof(GameHub.GetState), (object?)null);
            Assert.NotNull(sync);
            _snapshotVersion = sync.Value.GetProperty("envelope").GetProperty("version").GetInt32();
            return sync.Value;
        }

        public async Task<string?> ReadNextInvite() =>
            (await GetStateAsync()).GetProperty("envelope").GetProperty("engine").GetProperty("inviteCode").GetString();

        public async Task<int> Execute(string action) =>
            await Connection.InvokeAsync<int>(
                nameof(GameHub.Execute),
                action,
                HubTestSupport.GetKnownState(await GetStateAsync())
            );

        public async Task<JsonElement> NextChangeAsync()
        {
            JsonElement change;
            do
            {
                change = await HubTestSupport.AwaitWithTimeout(_changes.Reader.ReadAsync().AsTask());
            } while (change.GetProperty("version").GetInt32() <= _snapshotVersion);
            return change;
        }

        public async Task<bool> HasChangeWithin(TimeSpan wait)
        {
            using var timeout = new CancellationTokenSource(wait);
            try
            {
                while (true)
                {
                    var change = await _changes.Reader.ReadAsync(timeout.Token);
                    if (change.GetProperty("version").GetInt32() > _snapshotVersion)
                        return true;
                }
            }
            catch (OperationCanceledException)
            {
                return false;
            }
        }

        public ValueTask DisposeAsync() => Connection.DisposeAsync();
    }

    private static void AssertOthersHoldOnlySigns(JsonElement view)
    {
        foreach (var other in view.GetProperty("others").EnumerateObject())
            Assert.Equal(JsonValueKind.String, other.Value.ValueKind);
    }

    private static void AssertPatchHoldsOnlySigns(JsonElement patch, string ownerId)
    {
        foreach (var operation in patch.EnumerateArray())
        {
            var path = operation.GetProperty("path").GetString()!;
            if (
                !path.StartsWith("/others/", StringComparison.Ordinal)
                || !path.Contains(ownerId, StringComparison.Ordinal)
            )
                continue;

            if (operation.TryGetProperty("value", out var value))
                Assert.Equal(JsonValueKind.String, value.ValueKind);
        }
    }

    private static JsonNode ApplyView(JsonElement sync, params JsonElement[] changes)
    {
        var view = JsonNode.Parse(sync.GetProperty("envelope").GetProperty("game").GetRawText())!;
        foreach (var change in changes)
        {
            var result = change.GetProperty("gamePatch").Deserialize<JsonPatch>()!.Apply(view);
            Assert.True(result.IsSuccess, result.Error);
            view = result.Result!;
        }

        return view;
    }

    private static JsonNode Apply(JsonElement sync, string action)
    {
        var view = JsonNode.Parse(sync.GetProperty("envelope").GetProperty("game").GetRawText())!;
        var patch = sync.GetProperty("actions").GetProperty(action).Deserialize<JsonPatch>()!;
        var result = patch.Apply(view);
        Assert.True(result.IsSuccess, result.Error);
        return result.Result!;
    }
}
