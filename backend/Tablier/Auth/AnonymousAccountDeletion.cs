using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using Tablier.Data;
using Tablier.Engine.Execution;
using Tablier.Engine.Execution.Envelopes;
using Tablier.Games;
using Tablier.Games.Sessions;

namespace Tablier.Auth;

internal sealed partial class AnonymousAccountDeletion(
    ApplicationDbContext db,
    GameMutationGate gate,
    GameEnvelopeRecovery recovery,
    GameMemberRevocation revocation,
    GameSessions sessions,
    IHubContext<GameHub, IGameClient> hub,
    ILogger<AnonymousAccountDeletion> logger
) : IAnonymousAccountDeletion
{
    public Task Delete(UserManager<AppUser> userManager, AppUser user) => gate.RunForUser(user.Id, async () =>
        {
            var gameIds = await db
                .Games.AsNoTracking()
                .Where(game => game.OwnerId == user.Id || game.Members.Any(member => member.UserId == user.Id))
                .Select(game => game.Id)
                .ToListAsync();
            var affectedGames = gameIds.Union(sessions.FindGamesForMember(user.Id)).ToList();
            try
            {
                await userManager.DeleteAsync(user);
            }
            finally
            {
                foreach (var gameId in affectedGames)
                    await gate.Run(gameId, async () =>
                    {
                        recovery.Invalidate(gameId);
                        LogGameInvalidatedAfterDeletionAttempt(logger, gameId);
                        await revocation.Revoke(gameId, user.Id);
                        try
                        {
                            await hub.Clients.Group(gameId.ToString()).ResetRequired();
                            LogResetRequested(logger, gameId);
                        }
                        catch (Exception error)
                        {
                            LogResetFailed(logger, gameId, error);
                        }
                        return true;
                    });
            }
            return true;
        });

    [LoggerMessage(LogLevel.Debug, "Cached envelope invalidated for game {GameId} after account deletion attempt")]
    private static partial void LogGameInvalidatedAfterDeletionAttempt(ILogger logger, Guid gameId);

    [LoggerMessage(LogLevel.Debug, "Requested resynchronization for game {GameId}")]
    private static partial void LogResetRequested(ILogger logger, Guid gameId);

    [LoggerMessage(LogLevel.Warning, "Reset request failed for game {GameId}")]
    private static partial void LogResetFailed(ILogger logger, Guid gameId, Exception error);
}
