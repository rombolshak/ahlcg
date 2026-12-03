using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.SignalR;
using Tablier.Engine;
using Tablier.Games.Sessions;

namespace Tablier.Games;

#pragma warning disable MA0048
public readonly record struct GameConnection(Guid GameId, string UserId, string ConnectionId);
#pragma warning restore MA0048

[Authorize]
internal sealed class GameHub(IGameEngine engine, TimeProvider timeProvider) : Hub<IGameClient>
{
    public Task<DateTime> Ping() => Task.FromResult(timeProvider.GetUtcNow().UtcDateTime);

    public Task<MemberState?> GetState() => engine.GetMemberState(GetConnection(), Context.ConnectionAborted);

    public Task<int?> Execute(string action) => engine.Execute(GetConnection(), action, Context.ConnectionAborted);

    public Task<IReadOnlyList<MemberDto>?> GetMembers() =>
        engine.GetMembers(GetConnection(), Context.ConnectionAborted);

    public Task<string?> RemoveMember(string userId) =>
        engine.RemoveMember(GetConnection(), userId, Context.ConnectionAborted);

    public Task<string?> SetMemberCount(int count) =>
        engine.SetMemberCount(GetConnection(), count, Context.ConnectionAborted);

    public static string GetMemberGroupName(Guid gameId, string userId) => $"{gameId}:{userId}";

    public static Guid? ParseGameId(HttpContext? httpContext) =>
        Guid.TryParse(httpContext?.Request.Query["gameId"].ToString(), out var gameId) ? gameId : null;

    public static async Task SendInviteCode(IHubClients<IGameClient> clients, Guid gameId, GameSession? session)
    {
        if (session is not null)
            await clients.Group(gameId.ToString()).InviteCodeChanged(session.InviteCode);
    }

    public override async Task OnConnectedAsync()
    {
        var context = Context;
        if (!await engine.Connect(GetConnection(), context.Abort, context.ConnectionAborted))
        {
            try
            {
                await Clients.Caller.Exit(ExitReason.NotAMember);
            }
            finally
            {
                context.Abort();
            }
            return;
        }
        await base.OnConnectedAsync();
    }

    public override async Task OnDisconnectedAsync(Exception? exception)
    {
        await engine.Disconnect(GetConnection());
        await base.OnDisconnectedAsync(exception);
    }

    private GameConnection GetConnection() =>
        new(
            ParseGameId(Context.GetHttpContext()) ?? throw new HubException("A gameId query parameter is required."),
            Context.UserIdentifier ?? throw new HubException("The connection has no user id."),
            Context.ConnectionId
        );
}
