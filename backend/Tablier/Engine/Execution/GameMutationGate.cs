using Tablier.Engine.Execution.Contracts;
using Tablier.Games.Sessions;

namespace Tablier.Engine.Execution;

internal sealed partial class GameMutationGate(GameSessions sessions, ILogger<GameMutationGate> logger)
{
    private readonly Dictionary<(Guid GameId, string? OwnerId), MutationGate> _mutationGates = [];
    private readonly Lock _mutationGatesLock = new();

    internal Task<T> RunIfAdmitted<T>(
        GameConnection connection,
        Func<Task<T>> operation,
        T refusal,
        CancellationToken ct = default
    ) =>
        Run(
            connection.GameId,
            async () =>
            {
                if (sessions.IsAdmitted(connection))
                    return await operation();
                LogCommandRefusedNotAdmitted(logger, connection.GameId, connection.UserId);
                return refusal;
            },
            ct
        );

    private sealed class MutationGate
    {
        public SemaphoreSlim Semaphore { get; } = new(1, 1);
        public int Users { get; set; }
    }

    internal Task<TResult> Run<TResult>(Guid gameId, Func<Task<TResult>> operation, CancellationToken ct = default) =>
        Run((gameId, null), operation, ct);

    internal Task<TResult> RunForOwner<TResult>(
        string ownerId,
        Func<Task<TResult>> operation,
        CancellationToken ct = default
    ) => Run((Guid.Empty, ownerId), operation, ct);

    private async Task<TResult> Run<TResult>(
        (Guid GameId, string? OwnerId) key,
        Func<Task<TResult>> operation,
        CancellationToken ct
    )
    {
        MutationGate gate;
        lock (_mutationGatesLock)
        {
            if (!_mutationGates.TryGetValue(key, out gate!))
            {
                gate = new MutationGate();
                _mutationGates.Add(key, gate);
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
                    _mutationGates.Remove(key);
                    gate.Semaphore.Dispose();
                }
            }
        }
    }

    [LoggerMessage(LogLevel.Warning, "Game {GameId} user {UserId}: NotAdmitted")]
    private static partial void LogCommandRefusedNotAdmitted(ILogger logger, Guid gameId, string userId);
}
