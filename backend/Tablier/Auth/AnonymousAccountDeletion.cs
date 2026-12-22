using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Tablier.Data;
using Tablier.Engine.Execution;
using Tablier.Engine.Execution.Envelopes;

namespace Tablier.Auth;

internal sealed partial class AnonymousAccountDeletion(
    ApplicationDbContext db,
    GameMutationGate gate,
    GameEnvelopeRecovery recovery,
    ILogger<AnonymousAccountDeletion> logger
) : IAnonymousAccountDeletion
{
    public Task Delete(UserManager<AppUser> userManager, AppUser user) => gate.RunForOwner(user.Id, async () =>
        {
            var gameIds = await db
                .Games.AsNoTracking()
                .Where(game => game.OwnerId == user.Id)
                .Select(game => game.Id)
                .ToListAsync();
            try
            {
                await userManager.DeleteAsync(user);
            }
            finally
            {
                foreach (var gameId in gameIds)
                    await gate.Run(gameId, () =>
                    {
                        recovery.Invalidate(gameId);
                        LogGameInvalidatedAfterDeletionAttempt(logger, gameId);
                        return Task.FromResult(true);
                    });
            }
            return true;
        });

    [LoggerMessage(LogLevel.Debug, "Cached envelope invalidated for game {GameId} after account deletion attempt")]
    private static partial void LogGameInvalidatedAfterDeletionAttempt(ILogger logger, Guid gameId);
}
