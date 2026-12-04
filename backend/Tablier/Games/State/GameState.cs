namespace Tablier.Games.State;

internal sealed record GameState<TState>(Guid SyncId, int Version, EngineState Engine, TState Game);
