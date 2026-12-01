namespace Tablier.Engine.Execution;

internal static class GameMutationGate
{
    private static readonly Dictionary<Guid, MutationGate> _mutationGates = [];
    private static readonly Lock _mutationGatesLock = new();

    private sealed class MutationGate
    {
        public SemaphoreSlim Semaphore { get; } = new(1, 1);
        public int Users { get; set; }
    }

    internal static async Task<TResult> Run<TResult>(
        Guid gameId,
        Func<Task<TResult>> operation,
        CancellationToken ct = default
    )
    {
        MutationGate gate;
        lock (_mutationGatesLock)
        {
            if (!_mutationGates.TryGetValue(gameId, out gate!))
            {
                gate = new MutationGate();
                _mutationGates.Add(gameId, gate);
            }
            gate.Users++;
        }
        var entered = false;
        try
        {
            await gate.Semaphore.WaitAsync(ct);
            entered = true;
            return await operation();
        }
        finally
        {
            lock (_mutationGatesLock)
            {
                if (entered)
                    gate.Semaphore.Release();
                if (--gate.Users == 0)
                {
                    _mutationGates.Remove(gameId);
                    gate.Semaphore.Dispose();
                }
            }
        }
    }
}
