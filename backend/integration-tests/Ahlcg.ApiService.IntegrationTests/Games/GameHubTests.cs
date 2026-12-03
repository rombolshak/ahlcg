using System.Net;
using Ahlcg.ApiService.IntegrationTests.Fixture;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.EntityFrameworkCore;
using Npgsql;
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
        var announced = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        connection.On<string>(nameof(IGameClient.MemberConnected), id => announced.TrySetResult(id));

        await connection.StartAsync();

        Assert.Equal(HubConnectionState.Connected, connection.State);
        Assert.Equal(userId, await HubTestSupport.AwaitWithTimeout(announced.Task));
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
        var invite = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        ownerConnection.On<string?>(nameof(IGameClient.InviteCodeChanged), code =>
        {
            if (code is not null)
                invite.TrySetResult(code);
        });
        await ownerConnection.StartAsync();
        Assert.Null(await ownerConnection.InvokeAsync<string?>(nameof(GameHub.SetMemberCount), 2));
        var code = await HubTestSupport.AwaitWithTimeout(invite.Task);
        var targetCookies = new CookieContainer();
        using var target = fixture.CreateClient(targetCookies);
        var targetId = await HubTestSupport.LoginAnonymously(fixture, target);
        var join = await target.PostAsJsonAsync("/games/join", new GameEndpoints.JoinGameRequest(code));
        join.EnsureSuccessStatusCode();

        await using var connection = HubTestSupport.BuildConnection(fixture, targetCookies, $"gameId={gameId}");
        var exited = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        connection.On<string>(nameof(IGameClient.Exit), reason => exited.TrySetResult(reason));
        await connection.StartAsync();

        Assert.Null(await ownerConnection.InvokeAsync<string?>(nameof(GameHub.RemoveMember), targetId));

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
        var firstCode = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var rotated = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        string? oldCode = null;
        ownerConnection.On<string?>(nameof(IGameClient.InviteCodeChanged), code =>
        {
            if (code is null)
                return;
            if (oldCode is null)
                firstCode.TrySetResult(code);
            else if (code != oldCode)
                rotated.TrySetResult(code);
        });
        await ownerConnection.StartAsync();
        Assert.Null(await ownerConnection.InvokeAsync<string?>(nameof(GameHub.SetMemberCount), 3));
        oldCode = await HubTestSupport.AwaitWithTimeout(firstCode.Task);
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

        await AssertQueuedRemoval(ownerConnection, first, gameId, targetId);

        Assert.Equal("NotAMember", await HubTestSupport.AwaitWithTimeout(firstExit.Task));
        Assert.Equal("NotAMember", await HubTestSupport.AwaitWithTimeout(secondExit.Task));
        Assert.Null(await first.InvokeAsync<int?>(nameof(GameHub.Execute), "shared:inc"));
        Assert.Null(await second.InvokeAsync<int?>(nameof(GameHub.Execute), "shared:inc"));
        Assert.NotEqual(oldCode, await HubTestSupport.AwaitWithTimeout(rotated.Task));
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
        Assert.True(member.IsOnline);
    }

    private async Task AssertQueuedRemoval(HubConnection owner, HubConnection target, Guid gameId, string userId)
    {
        await using var blocker = new NpgsqlConnection(fixture.ConnectionString);
        await blocker.OpenAsync();
        await using var transaction = await blocker.BeginTransactionAsync();
        await LockMember(blocker, transaction, gameId, userId);
        var removal = owner.InvokeAsync<string?>(nameof(GameHub.RemoveMember), userId);
        await WaitForBlockedBackend(blocker.ProcessID);
        var queued = target.InvokeAsync<int?>(nameof(GameHub.Execute), "shared:inc");
        Assert.False(queued.IsCompleted);
        await transaction.CommitAsync();
        Assert.Null(await removal);
        Assert.Null(await queued);
    }

    private static async Task LockMember(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        Guid gameId,
        string userId
    )
    {
        await using var command = new NpgsqlCommand(
            "SELECT 1 FROM \"GameMembers\" WHERE \"GameId\" = @game AND \"UserId\" = @user FOR UPDATE",
            connection,
            transaction
        );
        command.Parameters.AddWithValue("game", gameId);
        command.Parameters.AddWithValue("user", userId);
        await command.ExecuteScalarAsync();
    }

    private async Task WaitForBlockedBackend(int blockerId)
    {
        await using var observer = new NpgsqlConnection(fixture.ConnectionString);
        await observer.OpenAsync();
        await using var command = new NpgsqlCommand(
            "SELECT EXISTS (SELECT 1 FROM pg_stat_activity WHERE @blocker = ANY(pg_blocking_pids(pid)))",
            observer
        );
        command.Parameters.AddWithValue("blocker", blockerId);
        var deadline = DateTime.UtcNow.AddSeconds(15);
        while (DateTime.UtcNow < deadline)
        {
            if ((bool)(await command.ExecuteScalarAsync())!)
                return;
            await Task.Delay(50);
        }
        throw new TimeoutException("The removal did not reach the locked membership row.");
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
