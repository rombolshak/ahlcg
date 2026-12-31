using Tablier.Contract;
using Tablier.Engine.History.Live;

namespace Tablier.Engine.History;

internal interface IGameHistory<TState>
    where TState : ISchemaVersioned
{
    Task<StoredState<TState>> Begin(Guid gameId, TState initial, CancellationToken ct = default);

    /// <summary>Returns null only for a stale or concurrently committed append; the caller may reload and retry.</summary>
    Task<StoredState<TState>?> Append(
        Guid gameId,
        int previousVersion,
        TState previousState,
        StepResult<TState> result,
        PlayerChoice? choice,
        CancellationToken ct = default
    );

    /// <summary>Returns null only when no history has been initialized.</summary>
    Task<StoredState<TState>?> LoadCurrent(Guid gameId, CancellationToken ct = default);

    Task<int?> GetHead(Guid gameId, CancellationToken ct = default);

    Task<bool> IsAppendCommitted(
        Guid gameId,
        int previousVersion,
        TState previousState,
        StepResult<TState> result,
        PlayerChoice? choice,
        CancellationToken ct = default
    );

    Task<StoredState<TState>> LoadAt(Guid gameId, int version, CancellationToken ct = default);

    Task<StoredState<TState>> Rewind(
        Guid gameId,
        int expectedVersion,
        int targetVersion,
        CancellationToken ct = default
    );

    Task<bool> IsRewindCommitted(
        Guid gameId,
        int expectedVersion,
        int targetVersion,
        TState source,
        TState destination,
        CancellationToken ct = default
    );

    Task<RewindSummary> GetRewindSummary(Guid gameId, int version, CancellationToken ct = default);

    Task<IReadOnlySet<string>> GetActorsForRange(
        Guid gameId,
        int lowerExclusiveVersion,
        int upperInclusiveVersion,
        CancellationToken ct = default
    );
}
