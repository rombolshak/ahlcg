namespace Tablier.Games.State;

internal interface IGameStateCache<TState>
{
    Task<GameEnvelope<TState>?> Read(Guid gameId, CancellationToken ct = default);

    Task Write(Guid gameId, GameEnvelope<TState> state, CancellationToken ct = default);

    Task Remove(Guid gameId, CancellationToken ct = default);
}
