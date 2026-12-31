using Tablier.Contract;
using Tablier.Engine.History.Live;
using Tablier.Telemetry;

namespace Tablier.Engine.History;

internal sealed class MeteredGameHistory<TState>(
    [FromKeyedServices("store")] IGameHistory<TState> inner,
    TablierMetrics metrics,
    TimeProvider time
) : MeteredDecorator(metrics.HistoryDuration, time), IGameHistory<TState>
    where TState : ISchemaVersioned
{
    public Task<StoredState<TState>> Begin(Guid gameId, TState initial, CancellationToken ct = default) =>
        MeasureAsync("begin", () => inner.Begin(gameId, initial, ct), _ => OutcomeOk);

    public Task<StoredState<TState>?> Append(
        Guid gameId,
        int previousVersion,
        TState previousState,
        StepResult<TState> result,
        PlayerChoice? choice,
        CancellationToken ct = default
    ) =>
        MeasureAsync(
            "append",
            () => inner.Append(gameId, previousVersion, previousState, result, choice, ct),
            OkOr(OutcomeRefused)
        );

    public Task<StoredState<TState>?> LoadCurrent(Guid gameId, CancellationToken ct = default) =>
        MeasureAsync("load_current", () => inner.LoadCurrent(gameId, ct), OkOr(OutcomeMissing));

    public Task<int?> GetHead(Guid gameId, CancellationToken ct = default) =>
        MeasureAsync("get_head", () => inner.GetHead(gameId, ct), _ => OutcomeOk);

    public Task<bool> IsAppendCommitted(
        Guid gameId,
        int previousVersion,
        TState previousState,
        StepResult<TState> result,
        PlayerChoice? choice,
        CancellationToken ct = default
    ) =>
        MeasureAsync(
            "verify_append",
            () => inner.IsAppendCommitted(gameId, previousVersion, previousState, result, choice, ct),
            _ => OutcomeOk
        );

    public Task<StoredState<TState>> LoadAt(Guid gameId, int version, CancellationToken ct = default) =>
        MeasureAsync("load_at", () => inner.LoadAt(gameId, version, ct), _ => OutcomeOk);

    public Task<StoredState<TState>> Rewind(
        Guid gameId,
        int expectedVersion,
        int targetVersion,
        CancellationToken ct = default
    ) => MeasureAsync("rewind", () => inner.Rewind(gameId, expectedVersion, targetVersion, ct), _ => OutcomeOk);

    public Task<bool> IsRewindCommitted(
        Guid gameId,
        int expectedVersion,
        int targetVersion,
        TState source,
        TState destination,
        CancellationToken ct = default
    ) =>
        MeasureAsync(
            "verify_rewind",
            () => inner.IsRewindCommitted(gameId, expectedVersion, targetVersion, source, destination, ct),
            _ => OutcomeOk
        );

    public Task<RewindSummary> GetRewindSummary(Guid gameId, int version, CancellationToken ct = default) =>
        MeasureAsync("get_history_summary", () => inner.GetRewindSummary(gameId, version, ct), _ => OutcomeOk);

    public Task<IReadOnlySet<string>> GetActorsForRange(
        Guid gameId,
        int lowerExclusiveVersion,
        int upperInclusiveVersion,
        CancellationToken ct = default
    ) =>
        MeasureAsync(
            "get_actors_for_range",
            () => inner.GetActorsForRange(gameId, lowerExclusiveVersion, upperInclusiveVersion, ct),
            _ => OutcomeOk
        );

    private static Func<StoredState<TState>?, string> OkOr(string nullOutcome) =>
        stored => stored is null ? nullOutcome : OutcomeOk;
}
