using System.Collections.Immutable;
using Tablier.Contract;

namespace Ahlcg.Rules.Fixture;

public sealed class FixtureConfigurator : IGameConfigurator<FixtureConfiguration, FixtureState>
{
    public MemberCountLimits MemberCountLimits { get; } = new(1, 128);

    public FixtureState InitializeGame(FixtureConfiguration configuration, IReadOnlyList<string> members, ulong seed) =>
        new(
            0,
            Revealed: null,
            RevealPending: false,
            members.ToImmutableDictionary(member => member, _ => 0),
            [],
            GameRandom.FromSeed(seed),
            members.ToImmutableList(),
            members.ToImmutableList(),
            1,
            members[0],
            0,
            DelegatedPlayerId: null,
            RevealActorId: null,
            TurnStartPending: true,
            RoundRevealPending: false,
            members.ToImmutableDictionary(member => member, _ => 0)
        );
}
