using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.SignalR;
using Tablier.Engine;
using Tablier.Engine.Execution.Contracts;

namespace Tablier.Games;

[Authorize]
internal sealed class GameHub(IGameEngine engine, TimeProvider timeProvider) : Hub<IGameClient>
{
    public Task<DateTime> Ping() => Task.FromResult(timeProvider.GetUtcNow().UtcDateTime);

    public Task<MemberSnapshot?> GetState(KnownState? knownState = null) =>
        engine.GetSnapshot(GetConnection(), knownState, Context.ConnectionAborted);

    public Task<int> Execute(string action, KnownState knownState) =>
        engine.Execute(GetConnection(), action, knownState, Context.ConnectionAborted);

    public Task<bool> RequestRewind(string checkpointId, KnownState knownState) =>
        engine.RequestRewind(GetConnection(), checkpointId, knownState, Context.ConnectionAborted);

    public Task<bool> AnswerRewind(Guid proposalId, bool approve, KnownState knownState) =>
        engine.AnswerRewind(GetConnection(), proposalId, approve, knownState, Context.ConnectionAborted);

    public Task<IReadOnlyList<MemberDto>?> GetMembers() =>
        engine.GetMembers(GetConnection(), Context.ConnectionAborted);

    public Task<MemberCommandRefusal?> RemoveMember(string userId, KnownState knownState) =>
        engine.RemoveMember(GetConnection(), userId, knownState, Context.ConnectionAborted);

    public Task<MemberCommandRefusal?> SetMemberCount(int count, KnownState knownState) =>
        engine.SetMemberCount(GetConnection(), count, knownState, Context.ConnectionAborted);

    public static string GetMemberGroupName(Guid gameId, string userId) => $"{gameId}:{userId}";

    public static Guid? ParseGameId(HttpContext? httpContext) =>
        Guid.TryParse(httpContext?.Request.Query["gameId"].ToString(), out var gameId) ? gameId : null;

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
