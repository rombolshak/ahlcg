using System.Net;
using Ahlcg.ApiService.IntegrationTests.Fixture;
using Microsoft.AspNetCore.SignalR;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.EntityFrameworkCore;
using Tablier.Engine.Execution.Contracts;
using Tablier.Games;

namespace Ahlcg.ApiService.IntegrationTests.Games;

/// <summary>
/// Drives GameHub over a real SignalR connection against the real Aspire-orchestrated app.
/// <c>OnConnectedAsync</c>/<c>OnDisconnectedAsync</c> read the game id from the query string via
/// <c>HubCallerContext.GetHttpContext()</c>, whose backing feature type is not public API, so the
/// connection lifecycle cannot be exercised at the unit tier at all - only here.
/// </summary>
[Collection(AppCollection.Name)]
public class GameHubTests(AppFixture fixture)
{
    [Fact]
    public async Task Connect_Member_ConnectsAndAnnouncesTheMember()
    {
        var cookies = new CookieContainer();
        using var client = fixture.CreateClient(cookies);
        var userId = await HubTestSupport.LoginAnonymously(fixture, client);
        var gameId = await HubTestSupport.CreateGame(client);

        await using var connection = HubTestSupport.BuildConnection(fixture, cookies, $"gameId={gameId}");

        await connection.StartAsync();

        Assert.Equal(HubConnectionState.Connected, connection.State);
        var snapshot = await HubTestSupport.GetSnapshot(connection);
        var slot = Assert.Single(
            snapshot.GetProperty("envelope").GetProperty("engine").GetProperty("members").EnumerateArray()
        );
        Assert.Equal(userId, slot.GetProperty("userId").GetString());
        Assert.True(slot.GetProperty("isOnline").GetBoolean());
    }

    [Fact]
    public async Task Connect_NonMember_IsRefused()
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

        await connection.StartAsync();

        Assert.Equal("NotAMember", await HubTestSupport.AwaitWithTimeout(exited.Task));
    }

    [Fact]
    public async Task Connect_MissingGameId_IsRefused()
    {
        var cookies = new CookieContainer();
        using var client = fixture.CreateClient(cookies);
        await HubTestSupport.LoginAnonymously(fixture, client);

        await using var connection = HubTestSupport.BuildConnection(fixture, cookies, query: null);

        var error = await StartAndWaitForCloseAsync(connection);

        Assert.NotNull(error);
    }

    [Fact]
    public async Task Connect_WithoutCookie_IsRefused()
    {
        var gameId = Guid.NewGuid();

        await using var connection = HubTestSupport.BuildConnection(fixture, new CookieContainer(), $"gameId={gameId}");

        await Assert.ThrowsAnyAsync<Exception>(() => connection.StartAsync());
    }

    [Fact]
    public async Task Disconnect_Member_WritesLastPlayedAt()
    {
        var cookies = new CookieContainer();
        using var client = fixture.CreateClient(cookies);
        var userId = await HubTestSupport.LoginAnonymously(fixture, client);
        var gameId = await HubTestSupport.CreateGame(client);
        var joinedAt = await ReadLastPlayedAtAsync(gameId, userId);

        await using (var connection = HubTestSupport.BuildConnection(fixture, cookies, $"gameId={gameId}"))
        {
            await connection.StartAsync();
            await HubTestSupport.GetSnapshot(connection);
            await connection.StopAsync();
        }

        var lastPlayedAt = await WaitForLastPlayedAtAfterAsync(gameId, userId, joinedAt);
        Assert.True(lastPlayedAt > joinedAt, $"expected {lastPlayedAt:O} to be later than {joinedAt:O}");
    }

    [Fact]
    public async Task RemoveMember_ConnectedTarget_ExitsAndCannotReconnect()
    {
        var ownerCookies = new CookieContainer();
        using var owner = fixture.CreateClient(ownerCookies);
        await HubTestSupport.LoginAnonymously(fixture, owner);
        var gameId = await HubTestSupport.CreateGame(owner);

        await using var ownerConnection = HubTestSupport.BuildConnection(fixture, ownerCookies, $"gameId={gameId}");
        await ownerConnection.StartAsync();
        var code = await SetCapacityAndGetInvite(ownerConnection, 2);
        var targetCookies = new CookieContainer();
        using var target = fixture.CreateClient(targetCookies);
        var targetId = await HubTestSupport.LoginAnonymously(fixture, target);
        var join = await target.PostAsJsonAsync("/games/join", new GameEndpoints.JoinGameRequest(code));
        join.EnsureSuccessStatusCode();

        await using var connection = HubTestSupport.BuildConnection(fixture, targetCookies, $"gameId={gameId}");
        var exited = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        connection.On<string>(nameof(IGameClient.Exit), reason => exited.TrySetResult(reason));
        await connection.StartAsync();

        Assert.Null(
            await ownerConnection.InvokeAsync<string?>(
                nameof(GameHub.RemoveMember),
                targetId,
                await GetKnown(ownerConnection)
            )
        );

        Assert.Equal("NotAMember", await HubTestSupport.AwaitWithTimeout(exited.Task));

        await using var reconnection = HubTestSupport.BuildConnection(fixture, targetCookies, $"gameId={gameId}");
        var exitedAgain = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        reconnection.On<string>(nameof(IGameClient.Exit), reason => exitedAgain.TrySetResult(reason));
        await reconnection.StartAsync();

        Assert.Equal("NotAMember", await HubTestSupport.AwaitWithTimeout(exitedAgain.Task));
    }

    [Fact]
    public async Task RemoveMember_MultipleTabs_RevokesBothAndRotatesInvite()
    {
        var ownerCookies = new CookieContainer();
        using var owner = fixture.CreateClient(ownerCookies);
        await HubTestSupport.LoginAnonymously(fixture, owner);
        var gameId = await HubTestSupport.CreateGame(owner);
        await using var ownerConnection = HubTestSupport.BuildConnection(fixture, ownerCookies, $"gameId={gameId}");
        await ownerConnection.StartAsync();
        var oldCode = await SetCapacityAndGetInvite(ownerConnection, 3);
        var targetCookies = new CookieContainer();
        using var target = fixture.CreateClient(targetCookies);
        var targetId = await HubTestSupport.LoginAnonymously(fixture, target);
        var join = await target.PostAsJsonAsync("/games/join", new GameEndpoints.JoinGameRequest(oldCode));
        join.EnsureSuccessStatusCode();
        await using var first = HubTestSupport.BuildConnection(fixture, targetCookies, $"gameId={gameId}");
        await using var second = HubTestSupport.BuildConnection(fixture, targetCookies, $"gameId={gameId}");
        var firstExit = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondExit = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        first.On<string>(nameof(IGameClient.Exit), reason => firstExit.TrySetResult(reason));
        second.On<string>(nameof(IGameClient.Exit), reason => secondExit.TrySetResult(reason));
        await first.StartAsync();
        await second.StartAsync();

        await AssertAdmitted(first, second);
        Assert.Null(
            await ownerConnection.InvokeAsync<string?>(
                nameof(GameHub.RemoveMember),
                targetId,
                await GetKnown(ownerConnection)
            )
        );

        Assert.Equal("NotAMember", await HubTestSupport.AwaitWithTimeout(firstExit.Task));
        Assert.Equal("NotAMember", await HubTestSupport.AwaitWithTimeout(secondExit.Task));
        Assert.Equal(
            -1,
            await first.InvokeAsync<int>(nameof(GameHub.Execute), "shared:inc", await GetKnown(ownerConnection))
        );
        Assert.Equal(
            -1,
            await second.InvokeAsync<int>(nameof(GameHub.Execute), "shared:inc", await GetKnown(ownerConnection))
        );
        Assert.NotEqual(oldCode, await GetInvite(ownerConnection));
        var rejoin = await target.PostAsJsonAsync("/games/join", new GameEndpoints.JoinGameRequest(oldCode));
        Assert.Equal(HttpStatusCode.NotFound, rejoin.StatusCode);
    }

    [Fact]
    public async Task GetMembers_ConnectedMember_IncludesIdentityAndPresence()
    {
        var cookies = new CookieContainer();
        using var client = fixture.CreateClient(cookies);
        var userId = await HubTestSupport.LoginAnonymously(fixture, client);
        var gameId = await HubTestSupport.CreateGame(client);
        await using var connection = HubTestSupport.BuildConnection(fixture, cookies, $"gameId={gameId}");
        await connection.StartAsync();

        var members = await connection.InvokeAsync<MemberDto[]>(nameof(GameHub.GetMembers));

        var member = Assert.Single(members);
        Assert.Equal(userId, member.UserId);
        Assert.True(member.IsAnonymous);
        var wireMembers = await connection.InvokeAsync<System.Text.Json.JsonElement>(nameof(GameHub.GetMembers));
        Assert.False(Assert.Single(wireMembers.EnumerateArray()).TryGetProperty("isOnline", out _));
        Assert.Equal(
            "BelowMemberCount",
            await connection.InvokeAsync<string?>(nameof(GameHub.SetMemberCount), 0, await GetKnown(connection))
        );
        Assert.Equal(
            "OutsideAllowedRange",
            await connection.InvokeAsync<string?>(nameof(GameHub.SetMemberCount), 129, await GetKnown(connection))
        );
        Assert.Equal(
            "LastMember",
            await connection.InvokeAsync<string?>(nameof(GameHub.RemoveMember), userId, await GetKnown(connection))
        );
    }

    [Fact]
    public async Task GetState_AnonymousOwnerLogsOut_DoesNotServeDeletedGame()
    {
        var ownerCookies = new CookieContainer();
        using var owner = fixture.CreateClient(ownerCookies);
        await HubTestSupport.LoginAnonymously(fixture, owner);
        var gameId = await HubTestSupport.CreateGame(owner);
        await using var ownerConnection = HubTestSupport.BuildConnection(fixture, ownerCookies, $"gameId={gameId}");
        await ownerConnection.StartAsync();
        var code = await SetCapacityAndGetInvite(ownerConnection, 2);
        var guestCookies = new CookieContainer();
        using var guest = fixture.CreateClient(guestCookies);
        await HubTestSupport.LoginAnonymously(fixture, guest);
        (await guest.PostAsJsonAsync("/games/join", new GameEndpoints.JoinGameRequest(code))).EnsureSuccessStatusCode();
        await using var guestConnection = HubTestSupport.BuildConnection(fixture, guestCookies, $"gameId={gameId}");
        await guestConnection.StartAsync();
        var snapshot = await HubTestSupport.GetSnapshot(guestConnection);
        Assert.Equal(2, snapshot.GetProperty("envelope").GetProperty("engine").GetProperty("gameVersion").GetInt32());

        (await owner.PostAsync("/auth/logout", content: null)).EnsureSuccessStatusCode();

        await using var db = fixture.CreateDbContext();
        Assert.False(await db.Games.AnyAsync(game => game.Id == gameId));
        await Assert.ThrowsAsync<HubException>(() => HubTestSupport.GetSnapshot(guestConnection));
    }

    [Fact]
    public async Task MemberCommands_AnonymousMemberLogsOut_RefuseOnExistingConnection()
    {
        var ownerCookies = new CookieContainer();
        using var owner = fixture.CreateClient(ownerCookies);
        var ownerId = await HubTestSupport.LoginAnonymously(fixture, owner);
        var gameId = await HubTestSupport.CreateGame(owner);
        await using var ownerConnection = HubTestSupport.BuildConnection(fixture, ownerCookies, $"gameId={gameId}");
        await ownerConnection.StartAsync();
        var code = await SetCapacityAndGetInvite(ownerConnection, 2);
        var guestCookies = new CookieContainer();
        using var guest = fixture.CreateClient(guestCookies);
        var guestId = await HubTestSupport.LoginAnonymously(fixture, guest);
        (await guest.PostAsJsonAsync("/games/join", new GameEndpoints.JoinGameRequest(code))).EnsureSuccessStatusCode();
        await using var guestConnection = HubTestSupport.BuildConnection(fixture, guestCookies, $"gameId={gameId}");
        var exited = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        guestConnection.On<string>(nameof(IGameClient.Exit), reason => exited.TrySetResult(reason));
        await guestConnection.StartAsync();
        Assert.NotNull(await guestConnection.InvokeAsync<MemberDto[]?>(nameof(GameHub.GetMembers)));
        var guestSnapshot = await HubTestSupport.GetSnapshot(guestConnection);
        Assert.Equal(2, HubTestSupport.GetKnownState(guestSnapshot).GameVersion);
        var known = await GetKnown(ownerConnection);
        var reset = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        ownerConnection.On(nameof(IGameClient.ResetRequired), () => reset.TrySetResult(true));
        await using var before = fixture.CreateDbContext();
        var stepCount = await before.GameSteps.CountAsync(s => s.GameId == gameId);

        (await guest.PostAsync("/auth/logout", content: null)).EnsureSuccessStatusCode();

        Assert.Equal("NotAMember", await HubTestSupport.AwaitWithTimeout(exited.Task));
        Assert.Null(
            await guestConnection.InvokeAsync<System.Text.Json.JsonElement?>(nameof(GameHub.GetState), (object?)null)
        );
        Assert.Equal(-1, await guestConnection.InvokeAsync<int>(nameof(GameHub.Execute), "shared:inc", known));
        Assert.True(await HubTestSupport.AwaitWithTimeout(reset.Task));
        var recovered = await HubTestSupport.GetSnapshot(ownerConnection);
        var members = recovered.GetProperty("envelope").GetProperty("engine").GetProperty("members").EnumerateArray();
        Assert.DoesNotContain(members, slot => slot.GetProperty("userId").GetString() == guestId);
        Assert.Null(await guestConnection.InvokeAsync<MemberDto[]?>(nameof(GameHub.GetMembers)));
        Assert.Equal(
            "NotAMember",
            await guestConnection.InvokeAsync<string?>(
                nameof(GameHub.SetMemberCount),
                5,
                await GetKnown(ownerConnection)
            )
        );
        Assert.Equal(
            "NotAMember",
            await guestConnection.InvokeAsync<string?>(
                nameof(GameHub.RemoveMember),
                "missing",
                await GetKnown(ownerConnection)
            )
        );
        await using var after = fixture.CreateDbContext();
        Assert.False(await after.GameMembers.AnyAsync(m => m.GameId == gameId && m.UserId == guestId));
        Assert.True(await after.GameMembers.AnyAsync(m => m.GameId == gameId && m.UserId == ownerId));
        Assert.Equal(2, await after.Games.Where(g => g.Id == gameId).Select(g => g.IntendedPlayersCount).SingleAsync());
        Assert.Equal(stepCount, await after.GameSteps.CountAsync(s => s.GameId == gameId));
        Assert.Single((await ownerConnection.InvokeAsync<MemberDto[]>(nameof(GameHub.GetMembers))));
    }

    private static async Task<KnownState> GetKnown(HubConnection connection) =>
        HubTestSupport.GetKnownState(await HubTestSupport.GetSnapshot(connection));

    private static async Task<string> GetInvite(HubConnection connection)
    {
        var snapshot = await HubTestSupport.GetSnapshot(connection);
        var code = snapshot.GetProperty("envelope").GetProperty("engine").GetProperty("inviteCode").GetString();
        Assert.NotNull(code);
        return code;
    }

    private static async Task<string> SetCapacityAndGetInvite(HubConnection connection, int capacity)
    {
        Assert.Null(
            await connection.InvokeAsync<string?>(nameof(GameHub.SetMemberCount), capacity, await GetKnown(connection))
        );
        return await GetInvite(connection);
    }

    private static async Task AssertAdmitted(HubConnection first, HubConnection second)
    {
        Assert.NotNull(await first.InvokeAsync<MemberDto[]?>(nameof(GameHub.GetMembers)));
        Assert.NotNull(await second.InvokeAsync<MemberDto[]?>(nameof(GameHub.GetMembers)));
    }

    private async Task<DateTimeOffset> ReadLastPlayedAtAsync(Guid gameId, string userId)
    {
        await using var db = fixture.CreateDbContext();
        var member = await db.GameMembers.AsNoTracking().SingleAsync(m => m.GameId == gameId && m.UserId == userId);
        return member.LastPlayedAt;
    }

    private async Task<DateTimeOffset> WaitForLastPlayedAtAfterAsync(
        Guid gameId,
        string userId,
        DateTimeOffset previous
    )
    {
        var deadline = DateTime.UtcNow.AddSeconds(15);
        var lastPlayedAt = previous;
        while (DateTime.UtcNow < deadline)
        {
            lastPlayedAt = await ReadLastPlayedAtAsync(gameId, userId);
            if (lastPlayedAt > previous)
                return lastPlayedAt;
            await Task.Delay(200);
        }

        return lastPlayedAt;
    }

    /// <summary>
    /// Starts <paramref name="connection"/> and returns the error it is then closed with. A hub
    /// that rejects a caller in <c>OnConnectedAsync</c> cannot fail the handshake - SignalR has
    /// already completed it by then - so refusal is observable only as a close that follows.
    /// </summary>
    private static async Task<Exception?> StartAndWaitForCloseAsync(HubConnection connection)
    {
        var closed = new TaskCompletionSource<Exception?>(TaskCreationOptions.RunContinuationsAsynchronously);
        connection.Closed += error =>
        {
            closed.TrySetResult(error);
            return Task.CompletedTask;
        };

        await connection.StartAsync();

        return await HubTestSupport.AwaitWithTimeout(closed.Task);
    }
}
