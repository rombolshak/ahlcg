using System.Collections.Immutable;
using System.Text.Json;
using System.Text.Json.Serialization;
using Tablier.Contract;

namespace Ahlcg.Rules.Fixture;

public sealed record FixtureState(
    int Shared,
    int? Revealed,
    bool RevealPending,
    ImmutableDictionary<string, int> Secrets,
    ImmutableList<FixtureJournalEntry> Journal,
    GameRandom Random,
    ImmutableList<string> JoiningOrder,
    ImmutableList<string> RoundParticipants,
    int Round,
    string? TurnOwnerId,
    int ActionsRemaining,
    string? DelegatedPlayerId,
    string? RevealActorId,
    bool TurnStartPending,
    bool RoundRevealPending,
    ImmutableDictionary<string, int> Scores
) : ISchemaVersioned, IJsonOnDeserialized
{
    public int SchemaVersion => 2;

    void IJsonOnDeserialized.OnDeserialized()
    {
        if (
            Journal is null
            || Journal.Any(entry => entry is null)
            || JoiningOrder is null
            || RoundParticipants is null
            || Scores is null
            || Round < 1
        )
            throw new JsonException("Fixture state is incompatible or incomplete.");
    }
}
