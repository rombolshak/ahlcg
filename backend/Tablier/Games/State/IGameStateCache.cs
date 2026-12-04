namespace Tablier.Games.State;

internal interface IGameStateCache<TState>
{
    Task<GameState<TState>?> Read(Guid gameId, CancellationToken ct = default);

    Task Write(Guid gameId, GameState<TState> state, CancellationToken ct = default);

    Task Remove(Guid gameId, CancellationToken ct = default);
}
