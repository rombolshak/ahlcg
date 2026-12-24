namespace Ahlcg.Rules.Fixture.Turns;

internal static class FixtureTurns
{
    public static FixtureState FinishAction(FixtureState state)
    {
        if (state.ActionsRemaining > 0 || state.DelegatedPlayerId is not null || state.RevealPending)
            return state;
        return AdvanceTurn(state);
    }

    public static FixtureState AdvanceTurn(FixtureState state)
    {
        var index = state.RoundParticipants.IndexOf(state.TurnOwnerId!);
        var next = state.RoundParticipants.Skip(index + 1).FirstOrDefault(state.Secrets.ContainsKey);
        return next is null
            ? state with
            {
                TurnOwnerId = null,
                RoundRevealPending = true,
                TurnStartPending = false,
            }
            : state with
            {
                TurnOwnerId = next,
                TurnStartPending = true,
            };
    }

    public static FixtureState AddBonus(FixtureState state, string actor) =>
        state.Revealed is not null && (long)state.Shared + state.Secrets[actor] + state.Revealed == 0
            ? state with
            {
                Scores = state.Scores.SetItem(actor, state.Scores[actor] + 1),
            }
            : state;
}
