using Tablier.Contract;
using Tablier.Engine.History;

namespace Tablier.Games.State;

internal sealed record GameEnvelope<TState>(Guid SyncId, int Version, EngineState Engine, TState Game)
{
    public GameEnvelope<TState> ApplyStep(StepResult<TState> step, PlayerChoice? choice, int gameVersion) =>
        this with
        {
            Game = step.State,
            Engine = Engine with { GameVersion = gameVersion, Rewind = Engine.Rewind.ApplyStep(step, choice) },
        };
}
