using Tablier.Data;

namespace Tablier.Engine.Execution;

internal union CreateGameResult(CreateGameResult.Created, CreateGameResult.InvalidConfiguration)
{
    internal sealed record Created(Game Game);

    internal sealed record InvalidConfiguration(bool IsMissing);
}
