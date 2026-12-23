using Tablier.Data;

namespace Tablier.Engine.Execution.Contracts;

internal union JoinGameResult(JoinGameResult.Joined, JoinGameResult.UnusableInvite, JoinGameResult.GameFull)
{
    internal sealed record Joined(GameMember Membership);

    internal sealed record UnusableInvite;

    internal sealed record GameFull;
}
