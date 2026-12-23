using Microsoft.AspNetCore.SignalR;
using Tablier.Engine.Execution.Contracts;

namespace Tablier.Games.Sessions;

internal sealed partial class GameMemberRevocation(
    GameSessions sessions,
    IHubContext<GameHub, IGameClient> hub,
    TimeProvider timeProvider,
    ILogger<GameMemberRevocation> logger
)
{
    public async Task Revoke(Guid gameId, string member)
    {
        var session = sessions.Find(gameId);
        if (session is null || !session.Connections.TryGetValue(member, out var ids))
        {
            LogNoConnections(logger, gameId, member);
            return;
        }
        try
        {
            await hub.Clients.Group(GameHub.GetMemberGroupName(gameId, member)).Exit(ExitReason.NotAMember);
        }
        catch (Exception error)
        {
            LogTransportFailure(logger, gameId, member, "Exit", error);
        }
        foreach (var id in ids)
        {
            try
            {
                await RevokeConnection(new GameConnection(gameId, member, id));
            }
            catch (Exception error)
            {
                LogTransportFailure(logger, gameId, member, "RevokeConnection", error);
            }
        }
        LogConnectionsRevoked(logger, gameId, member);
    }

    private async Task RevokeConnection(GameConnection connection)
    {
        sessions.Revoke(connection, out var abort);
        sessions.Leave(connection.GameId, connection.UserId, connection.ConnectionId, timeProvider.GetUtcNow());
        var gameRemoved = await RemoveFromGroup(connection, connection.GameId.ToString());
        var memberRemoved = await RemoveFromGroup(
            connection,
            GameHub.GetMemberGroupName(connection.GameId, connection.UserId)
        );
        if (!gameRemoved || !memberRemoved)
            abort?.Invoke();
    }

    private async Task<bool> RemoveFromGroup(GameConnection connection, string group)
    {
        try
        {
            await hub.Groups.RemoveFromGroupAsync(connection.ConnectionId, group);
            return true;
        }
        catch (Exception error)
        {
            LogTransportFailure(logger, connection.GameId, connection.UserId, "RemoveGroup", error);
            return false;
        }
    }

    [LoggerMessage(LogLevel.Warning, "Game {GameId} user {UserId}: transport {Operation} failed")]
    private static partial void LogTransportFailure(
        ILogger logger,
        Guid gameId,
        string userId,
        string operation,
        Exception error
    );

    [LoggerMessage(LogLevel.Debug, "Game {GameId} user {UserId}: no connections to revoke")]
    private static partial void LogNoConnections(ILogger logger, Guid gameId, string userId);

    [LoggerMessage(LogLevel.Information, "Game {GameId} user {UserId}: connections revoked")]
    private static partial void LogConnectionsRevoked(ILogger logger, Guid gameId, string userId);
}
