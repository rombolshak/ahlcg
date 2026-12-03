using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using Ahlcg.ApiService.IntegrationTests.Fixture;
using Ahlcg.Rules.Fixture;
using Json.Patch;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.EntityFrameworkCore;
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

        var sync = await connection.InvokeAsync<JsonElement?>(nameof(GameHub.GetState));

        Assert.NotNull(sync);
        Assert.Equal(0, sync.Value.GetProperty("version").GetInt32());
        var view = sync.Value.GetProperty("view");
        Assert.Equal(0, view.GetProperty("shared").GetInt32());
        Assert.Equal(0, view.GetProperty("ownSecret").GetInt32());
        Assert.Equal(JsonValueKind.Null, view.GetProperty("revealed").ValueKind);
        var actions = sync.Value.GetProperty("actions").EnumerateObject().Select(a => a.Name);
        Assert.Equal(OfferedActions.Order(StringComparer.Ordinal), actions.Order(StringComparer.Ordinal));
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
        var sync = await connection.InvokeAsync<JsonElement?>(nameof(GameHub.GetState));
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

        var executed = await game.Connection.InvokeAsync<int?>(nameof(GameHub.Execute), "shared:inc");

        var change = await game.NextChangeAsync();
        Assert.Equal(change.GetProperty("version").GetInt32(), executed);
        Assert.Equal(1, change.GetProperty("version").GetInt32());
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

        await game.Connection.InvokeAsync<int?>(nameof(GameHub.Execute), action);

        var firstChange = await game.NextChangeAsync();
        var actual =
            action == "reveal"
                ? ApplyView(sync, firstChange)
                : JsonNode.Parse((await game.GetStateAsync()).GetProperty("view").GetRawText())!;
        Assert.True(JsonNode.DeepEquals(promised, actual));
    }

    [Fact]
    public async Task Execute_ActionNotOffered_ReturnsNullAndChangesNothing()
    {
        await using var game = await StartGameAsync();

        var executed = await game.Connection.InvokeAsync<int?>(nameof(GameHub.Execute), "nope");

        Assert.Null(executed);
        Assert.False(await game.HasChangeWithin(TimeSpan.FromMilliseconds(500)));
        await using var db = fixture.CreateDbContext();
        Assert.False(await db.GameSteps.AnyAsync(s => s.GameId == game.GameId));
    }

    [Fact]
    public async Task Execute_Reveal_SendsThePendingVersionThenTheAdvancedOne()
    {
        await using var game = await StartGameAsync();
        var sync = await game.GetStateAsync();

        var executed = await game.Connection.InvokeAsync<int?>(nameof(GameHub.Execute), "reveal");

        Assert.Equal(1, executed);
        var pending = await game.NextChangeAsync();
        var advanced = await game.NextChangeAsync();
        Assert.Equal(1, pending.GetProperty("version").GetInt32());
        Assert.Empty(pending.GetProperty("actions").EnumerateObject());
        Assert.Equal(2, advanced.GetProperty("version").GetInt32());
        Assert.Empty(ApplyView(sync, pending)["actingPlayers"]!.AsArray());
        var advancedView = ApplyView(sync, pending, advanced);
        Assert.Equal([game.UserId], advancedView["actingPlayers"]!.AsArray().Select(p => p!.GetValue<string>()));
        var revealed = advancedView["revealed"]!.GetValue<int>();
        Assert.InRange(revealed, 1, 6);
        var actions = advanced.GetProperty("actions").EnumerateObject().Select(a => a.Name);
        Assert.Equal(OfferedActions.Order(StringComparer.Ordinal), actions.Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task Execute_ConcurrentConnections_CommitConsecutiveVersions()
    {
        await using var first = await StartGameAsync();
        await using var second = await first.ConnectAgainAsync();

        var results = await Task.WhenAll(
            first.Connection.InvokeAsync<int?>(nameof(GameHub.Execute), "shared:inc"),
            second.Connection.InvokeAsync<int?>(nameof(GameHub.Execute), "shared:inc")
        );

        Assert.Equal([1, 2], results.Order());
        await using var db = fixture.CreateDbContext();
        var versions = await db
            .GameSteps.Where(s => s.GameId == first.GameId)
            .OrderBy(s => s.Version)
            .Select(s => s.Version)
            .ToListAsync();
        Assert.Equal([1, 2], versions);
        var sync = await first.GetStateAsync();
        Assert.Equal(2, sync.GetProperty("version").GetInt32());
        Assert.Equal(2, sync.GetProperty("view").GetProperty("shared").GetInt32());
    }

    [Fact]
    public async Task GetState_AfterExecute_ReportsTheLatestCommittedVersion()
    {
        await using var game = await StartGameAsync();
        await game.Connection.InvokeAsync<int?>(nameof(GameHub.Execute), "reveal");
        await game.Connection.InvokeAsync<int?>(nameof(GameHub.Execute), "shared:inc");

        var sync = await game.GetStateAsync();

        await using var db = fixture.CreateDbContext();
        var latest = await db.GameSteps.Where(s => s.GameId == game.GameId).MaxAsync(s => s.Version);
        Assert.Equal(latest, sync.GetProperty("version").GetInt32());
    }

    [Fact]
    public async Task GetState_MemberJoinedAfterCreation_ShowsTheirCounterAndTellsTheOwner()
    {
        await using var owner = await StartGameAsync();
        var ownerSync = await owner.GetStateAsync();
        await using var newcomer = await JoinMember(owner);

        var sync = await newcomer.GetStateAsync();

        Assert.Equal(0, sync.GetProperty("view").GetProperty("ownSecret").GetInt32());
        var actions = sync.GetProperty("actions").EnumerateObject().Select(a => a.Name);
        Assert.Equal(OfferedActions.Order(StringComparer.Ordinal), actions.Order(StringComparer.Ordinal));
        var change = await owner.NextChangeAsync();
        Assert.Equal(1, change.GetProperty("version").GetInt32());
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

        var executed = await owner.Connection.InvokeAsync<int?>(nameof(GameHub.Execute), "shared:inc");

        Assert.Equal(2, executed);
        var ownerChange = await owner.NextChangeAsync();
        var memberChange = await member.NextChangeAsync();
        Assert.Equal(2, ownerChange.GetProperty("version").GetInt32());
        Assert.Equal(2, memberChange.GetProperty("version").GetInt32());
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

        await owner.Connection.InvokeAsync<int?>(nameof(GameHub.Execute), "secret:inc");
        await owner.Connection.InvokeAsync<int?>(nameof(GameHub.Execute), "secret:inc");

        var changes = new[] { await member.NextChangeAsync(), await member.NextChangeAsync() };
        var after = await member.GetStateAsync();
        foreach (var held in new[] { before, after })
        {
            AssertOthersHoldOnlySigns(held.GetProperty("view"));
            foreach (var patch in held.GetProperty("actions").EnumerateObject())
                AssertPatchHoldsOnlySigns(patch.Value, owner.UserId);
        }

        foreach (var change in changes)
        {
            AssertPatchHoldsOnlySigns(change.GetProperty("viewPatch"), owner.UserId);
            foreach (var patch in change.GetProperty("actions").EnumerateObject())
                AssertPatchHoldsOnlySigns(patch.Value, owner.UserId);
        }

        var view = after.GetProperty("view");
        Assert.Equal(0, view.GetProperty("ownSecret").GetInt32());
        Assert.Equal(nameof(SecretSign.Positive), view.GetProperty("others").GetProperty(owner.UserId).GetString());
    }

    [Fact]
    public async Task RemoveMember_WhileConnected_ShrinksTheRemainingViewAndLocksOutTheRemoved()
    {
        var (owner, member) = await StartSharedGameAsync();
        await using var _ = owner;
        await using var __ = member;
        var ownerSync = await owner.GetStateAsync();
        var response = await owner.Connection.InvokeAsync<string?>(nameof(GameHub.RemoveMember), member.UserId);

        Assert.Null(response);
        var change = await owner.NextChangeAsync();
        Assert.Equal(2, change.GetProperty("version").GetInt32());
        var others = ApplyView(ownerSync, change)["others"]!.AsObject();
        Assert.False(others.ContainsKey(member.UserId));
        Assert.Equal("NotAMember", await HubTestSupport.AwaitWithTimeout(member.Exited));
        Assert.Null(await member.Connection.InvokeAsync<int?>(nameof(GameHub.Execute), "shared:inc"));
    }

    [Fact]
    public async Task GetState_SharedGame_ListsEveryMemberActingOrderedForBoth()
    {
        var (owner, member) = await StartSharedGameAsync();
        await using var _ = owner;
        await using var __ = member;

        var ownerSync = await owner.GetStateAsync();
        var memberSync = await member.GetStateAsync();

        string[] expected = [.. new[] { owner.UserId, member.UserId }.Order(StringComparer.Ordinal)];
        foreach (var sync in new[] { ownerSync, memberSync })
        {
            var acting = sync.GetProperty("view").GetProperty("actingPlayers").EnumerateArray();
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
        var ownerCodes = Channel.CreateUnbounded<string?>();
        await using var ownerConnection = HubTestSupport.BuildConnection(fixture, ownerCookies, $"gameId={gameId}");
        ownerConnection.On<string?>(nameof(IGameClient.InviteCodeChanged), code => ownerCodes.Writer.TryWrite(code));
        await ownerConnection.StartAsync();
        Assert.Null(await HubTestSupport.AwaitWithTimeout(ownerCodes.Reader.ReadAsync().AsTask()));
        Assert.Null(await ownerConnection.InvokeAsync<string?>(nameof(GameHub.SetMemberCount), 2));
        var code = await HubTestSupport.AwaitWithTimeout(ownerCodes.Reader.ReadAsync().AsTask());
        Assert.NotNull(code);
        Assert.Equal(6, code.Length);

        var joinerCookies = new CookieContainer();
        using var joiner = fixture.CreateClient(joinerCookies);
        await HubTestSupport.LoginAnonymously(fixture, joiner);
        var join = await joiner.PostAsJsonAsync("/games/join", new GameEndpoints.JoinGameRequest(code));
        join.EnsureSuccessStatusCode();

        var closed = await HubTestSupport.AwaitWithTimeout(ownerCodes.Reader.ReadAsync().AsTask());
        Assert.Null(closed);
        var joinerCodes = Channel.CreateUnbounded<string?>();
        await using var joinerConnection = HubTestSupport.BuildConnection(fixture, joinerCookies, $"gameId={gameId}");
        joinerConnection.On<string?>(nameof(IGameClient.InviteCodeChanged), c => joinerCodes.Writer.TryWrite(c));
        await joinerConnection.StartAsync();
        Assert.Null(await HubTestSupport.AwaitWithTimeout(joinerCodes.Reader.ReadAsync().AsTask()));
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
        Assert.Null(await owner.Connection.InvokeAsync<string?>(nameof(GameHub.SetMemberCount), 2));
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
        return (owner, member);
    }

    private sealed class GameRun : IAsyncDisposable
    {
        private readonly AppFixture _fixture;
        private readonly Channel<JsonElement> _changes = Channel.CreateUnbounded<JsonElement>();
        private readonly Channel<string?> _invites = Channel.CreateUnbounded<string?>();
        private readonly TaskCompletionSource<string> _exited = new(TaskCreationOptions.RunContinuationsAsynchronously);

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
            connection.On<JsonElement>(nameof(IGameClient.StateChanged), change => _changes.Writer.TryWrite(change));
            connection.On<string?>(nameof(IGameClient.InviteCodeChanged), code => _invites.Writer.TryWrite(code));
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
            var sync = await Connection.InvokeAsync<JsonElement?>(nameof(GameHub.GetState));
            Assert.NotNull(sync);
            return sync.Value;
        }

        public async Task<string?> ReadNextInvite() =>
            await HubTestSupport.AwaitWithTimeout(_invites.Reader.ReadAsync().AsTask());

        public async Task<JsonElement> NextChangeAsync() =>
            await HubTestSupport.AwaitWithTimeout(_changes.Reader.ReadAsync().AsTask());

        public async Task<bool> HasChangeWithin(TimeSpan wait)
        {
            using var timeout = new CancellationTokenSource(wait);
            try
            {
                await _changes.Reader.ReadAsync(timeout.Token);
                return true;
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
            if (!path.Contains(ownerId, StringComparison.Ordinal))
                continue;

            if (operation.TryGetProperty("value", out var value))
                Assert.Equal(JsonValueKind.String, value.ValueKind);
        }
    }

    private static JsonNode ApplyView(JsonElement sync, params JsonElement[] changes)
    {
        var view = JsonNode.Parse(sync.GetProperty("view").GetRawText())!;
        foreach (var change in changes)
        {
            var result = change.GetProperty("viewPatch").Deserialize<JsonPatch>()!.Apply(view);
            Assert.True(result.IsSuccess, result.Error);
            view = result.Result!;
        }

        return view;
    }

    private static JsonNode Apply(JsonElement sync, string action)
    {
        var view = JsonNode.Parse(sync.GetProperty("view").GetRawText())!;
        var patch = sync.GetProperty("actions").GetProperty(action).Deserialize<JsonPatch>()!;
        var result = patch.Apply(view);
        Assert.True(result.IsSuccess, result.Error);
        return result.Result!;
    }
}
