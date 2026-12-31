using System.Data;
using Microsoft.EntityFrameworkCore;
using Tablier.Contract;
using Tablier.Data;
using Tablier.Games.State;
using Tablier.Telemetry;

namespace Tablier.Engine.History;

internal sealed class RewindExecution<TState>(
    IGameStateProcessor<TState> processor,
    IGameHistory<TState> history,
    ApplicationDbContext db,
    TimeProvider time,
    TablierMetrics metrics
)
    where TState : ISchemaVersioned
{
    public RewindProposal.Open Open(
        int sourceVersion,
        string requester,
        RewindDestination destination,
        IReadOnlySet<string> actors
    ) =>
        new(
            Guid.NewGuid(),
            sourceVersion,
            requester,
            destination,
            actors.Distinct(StringComparer.Ordinal).ToList(),
            actors.Contains(requester, StringComparer.Ordinal) ? [requester] : [],
            time.GetUtcNow()
        );

    public async Task<HashSet<string>> ReadRoster(Guid gameId, CancellationToken ct) =>
        (
            await db
                .GameMembers.AsNoTracking()
                .Where(member => member.GameId == gameId)
                .Select(member => member.UserId)
                .ToListAsync(ct)
        ).ToHashSet(StringComparer.Ordinal);

    public bool RosterMatches(TState source, TState destination, HashSet<string> roster) =>
        roster.SetEquals(processor.GetMembers(source)) && roster.SetEquals(processor.GetMembers(destination));

    public async Task<StoredState<TState>?> Commit(
        Guid gameId,
        GameEnvelope<TState> envelope,
        StoredState<TState> destination,
        HashSet<string> roster,
        CancellationToken ct
    )
    {
        var started = time.GetTimestamp();
        var attempted = false;
        StoredState<TState>? committed;
        try
        {
            committed = await db
                .Database.CreateExecutionStrategy()
                .ExecuteAsync(async () =>
                {
                    if (attempted)
                        throw new InvalidOperationException(
                            "A rewind commit outcome must be verified before another attempt."
                        );
                    attempted = true;
                    return await Append(gameId, envelope, destination, roster, ct);
                });
        }
        catch (GameHistoryRewindConflictException)
        {
            throw;
        }
        catch
        {
            if (
                !attempted
                || !await history.IsRewindCommitted(
                    gameId,
                    envelope.Engine.GameVersion,
                    destination.Version,
                    envelope.Game,
                    destination.State,
                    CancellationToken.None
                )
            )
                throw;
            committed = new StoredState<TState>(envelope.Engine.GameVersion + 1, destination.State);
        }
        if (committed is not null)
        {
            metrics.RewindCount.Add(1);
            metrics.RewindDuration.Record(time.GetElapsedTime(started).TotalSeconds);
        }
        return committed;
    }

    private async Task<StoredState<TState>?> Append(
        Guid gameId,
        GameEnvelope<TState> envelope,
        StoredState<TState> destination,
        HashSet<string> roster,
        CancellationToken ct
    )
    {
        await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct);
        var persisted = await db
            .GameMembers.FromSql($"SELECT * FROM \"GameMembers\" WHERE \"GameId\" = {gameId} FOR KEY SHARE")
            .AsNoTracking()
            .ToListAsync(ct);
        var lockedRoster = persisted.Select(member => member.UserId).ToHashSet(StringComparer.Ordinal);
        if (!roster.SetEquals(lockedRoster) || !RosterMatches(envelope.Game, destination.State, lockedRoster))
            return null;
        var result = await history.Rewind(gameId, envelope.Engine.GameVersion, destination.Version, ct);
        await transaction.CommitAsync(CancellationToken.None);
        return result;
    }
}
