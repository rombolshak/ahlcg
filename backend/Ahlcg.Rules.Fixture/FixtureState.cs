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
    GameRandom Random
) : ISchemaVersioned, IJsonOnDeserialized
{
    public int SchemaVersion => 1;

    void IJsonOnDeserialized.OnDeserialized()
    {
        if (Journal is null || Journal.Any(entry => entry is null))
            throw new JsonException("Fixture journal entries must be non-null.");
    }
}
