namespace Tablier.Games.State;

internal sealed record GameEnvelope<TState>(Guid SyncId, int Version, EngineState Engine, TState Game);
