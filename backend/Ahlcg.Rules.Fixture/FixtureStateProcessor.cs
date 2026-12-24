using System.Collections.Frozen;
using Ahlcg.Rules.Fixture.Turns;
using Tablier.Contract;

namespace Ahlcg.Rules.Fixture;

public sealed class FixtureStateProcessor : IGameStateProcessor<FixtureState>
{
    public IReadOnlySet<string> GetMembers(FixtureState state) => state.Secrets.Keys.ToFrozenSet();

    public IReadOnlyDictionary<string, IReadOnlySet<string>> GetMembersActions(FixtureState state)
    {
        var actor = GetActingMembers(state).FirstOrDefault();
        if (actor is null)
            return new Dictionary<string, IReadOnlySet<string>>();
        var actions = FixtureActions.All.AsEnumerable();
        if (state.DelegatedPlayerId is null)
            actions = actions.Concat(
                state
                    .JoiningOrder.Where(member => member != actor)
                    .Select(member => FixtureActions.DelegatePrefix + member)
            );
        return new Dictionary<string, IReadOnlySet<string>> { [actor] = actions.ToFrozenSet() };
    }

    public static IEnumerable<string> GetActingMembers(FixtureState state) =>
        state.RevealPending || state.RoundRevealPending || state.TurnStartPending || state.TurnOwnerId is null
            ? []
            : [state.DelegatedPlayerId ?? state.TurnOwnerId];

    public StepResult<FixtureState> Execute(FixtureState state, string member, string action)
    {
        if (!GetMembersActions(state).TryGetValue(member, out var offered) || !offered.Contains(action))
            throw new ArgumentException($"Action '{action}' is not offered to member '{member}'.", nameof(action));

        if (action.StartsWith(FixtureActions.DelegatePrefix, StringComparison.Ordinal))
            return new StepResult<FixtureState>(
                state with
                {
                    DelegatedPlayerId = action[FixtureActions.DelegatePrefix.Length..],
                    ActionsRemaining = state.ActionsRemaining - 1,
                }
            );

        var guest = state.DelegatedPlayerId is not null;
        var next = state with { ActionsRemaining = state.ActionsRemaining - (guest ? 0 : 1), DelegatedPlayerId = null };
        next = action switch
        {
            FixtureActions.SharedIncrement => next with { Shared = next.Shared + 1 },
            FixtureActions.SharedDecrement => next with { Shared = next.Shared - 1 },
            FixtureActions.SecretIncrement => next with
            {
                Secrets = next.Secrets.SetItem(member, next.Secrets[member] + 1),
            },
            FixtureActions.SecretDecrement => next with
            {
                Secrets = next.Secrets.SetItem(member, next.Secrets[member] - 1),
            },
            _ => next with { RevealPending = true, RevealActorId = member },
        };
        if (!next.RevealPending)
            next = FixtureTurns.FinishAction(FixtureTurns.AddBonus(next, member));
        return new StepResult<FixtureState>(next);
    }

    public StepResult<FixtureState> Advance(FixtureState state)
    {
        if (state.TurnStartPending && !state.RevealPending)
            return new StepResult<FixtureState>(
                state with
                {
                    TurnStartPending = false,
                    ActionsRemaining = 3,
                },
                [$"turn:{state.TurnOwnerId}"]
            );
        if (!state.RevealPending && !state.RoundRevealPending)
            throw new InvalidOperationException("Nothing is pending; members still hold actions.");

        var (value, random) = state.Random.Next(-10, 11);
        var entry = new FixtureJournalEntry("fixture.revealed", new Dictionary<string, object?> { ["value"] = value });
        var next = state with
        {
            Revealed = value,
            RevealPending = false,
            Journal = state.Journal.Add(entry),
            Random = random,
        };
        if (state.RoundRevealPending && !state.RevealPending)
        {
            var distance = next.Secrets.Min(secret => Math.Abs((long)secret.Value + next.Shared - value));
            foreach (
                var secret in next.Secrets.Where(secret =>
                    Math.Abs((long)secret.Value + next.Shared - value) == distance
                )
            )
                next = next with { Scores = next.Scores.SetItem(secret.Key, next.Scores[secret.Key] + 1) };
            next = next with
            {
                Round = next.Round + 1,
                RoundParticipants = next.JoiningOrder,
                TurnOwnerId = next.JoiningOrder[0],
                RoundRevealPending = false,
                TurnStartPending = true,
            };
        }
        else
        {
            next = next with { RevealActorId = null };
            if (state.RevealActorId is not null && next.Secrets.ContainsKey(state.RevealActorId))
                next = FixtureTurns.AddBonus(next, state.RevealActorId);
            if (!next.TurnStartPending && !next.RoundRevealPending)
                next = FixtureTurns.FinishAction(next);
        }
        return new StepResult<FixtureState>(next, [], IsIrreversible: true);
    }

    public StepResult<FixtureState> AddMember(FixtureState state, string member)
    {
        if (state.Secrets.ContainsKey(member))
            throw new ArgumentException($"Member '{member}' is already in the game.", nameof(member));
        return new StepResult<FixtureState>(
            state with
            {
                Secrets = state.Secrets.Add(member, 0),
                Scores = state.Scores.Add(member, 0),
                JoiningOrder = state.JoiningOrder.Add(member),
            },
            [],
            IsIrreversible: true
        );
    }

    public StepResult<FixtureState> RemoveMember(FixtureState state, string member)
    {
        if (!state.Secrets.ContainsKey(member))
            throw new ArgumentException($"Member '{member}' is not in the game.", nameof(member));
        var next = state with
        {
            Secrets = state.Secrets.Remove(member),
            Scores = state.Scores.Remove(member),
            JoiningOrder = state.JoiningOrder.Remove(member),
        };
        if (state.TurnOwnerId == member)
            next = FixtureTurns.AdvanceTurn(next with { DelegatedPlayerId = null, ActionsRemaining = 0 });
        else if (state.DelegatedPlayerId == member)
            next = next with { DelegatedPlayerId = null, ActionsRemaining = next.ActionsRemaining + 1 };
        next = next with { RoundParticipants = next.RoundParticipants.Remove(member) };
        return new StepResult<FixtureState>(next, [], IsIrreversible: true);
    }
}
