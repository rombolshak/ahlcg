using System.Text.Json;
using Ahlcg.ApiService.IntegrationTests.Fixture;
using Ahlcg.Rules.Fixture;
using Microsoft.Extensions.Options;
using StackExchange.Redis;
using Tablier.Engine.History.Live;
using Tablier.Games.State;

namespace Ahlcg.ApiService.IntegrationTests.Games.State;

[Collection(AppCollection.Name)]
public class GameStateCacheTests(AppFixture fixture)
{
    [Fact]
    public async Task Read_WriteAndEviction_RoundTripsTheCompleteEnvelope()
    {
        await using var redis = await ConnectionMultiplexer.ConnectAsync(fixture.CacheConnectionString);
        var cache = new GameStateCache<TestState>(redis, Options.Create(new GameStateCacheOptions()));
        var gameId = Guid.NewGuid();
        var summary = new RewindSummary(
            3,
            1,
            new Dictionary<string, int> { ["turn"] = 2 },
            new HistoryAction(3, 3, "member", "action")
        );
        var state = new GameEnvelope<TestState>(
            Guid.CreateVersion7(),
            7,
            new EngineState(
                3,
                "invite",
                [new MemberSlot("member", IsOnline: true), new MemberSlot(UserId: null, IsOnline: false)],
                summary
            ),
            new TestState(42)
        );

        Assert.Null(await cache.Read(gameId));
        await cache.Write(gameId, state);
        var loaded = await cache.Read(gameId);
        Assert.NotNull(loaded);
        Assert.Equal(state.SyncId, loaded.SyncId);
        Assert.Equal(state.Version, loaded.Version);
        Assert.Equal(state.Game, loaded.Game);
        Assert.Equal(state.Engine.GameVersion, loaded.Engine.GameVersion);
        Assert.Equal(state.Engine.InviteCode, loaded.Engine.InviteCode);
        Assert.Equal(state.Engine.Members, loaded.Engine.Members);
        Assert.Equal(summary.Checkpoints, loaded.Engine.Rewind.Checkpoints);
        Assert.Equal(summary.LastAction, loaded.Engine.Rewind.LastAction);

        await cache.Remove(gameId);
        Assert.Null(await cache.Read(gameId));
        Assert.Equal(42, loaded.Game.Value);
    }

    [Fact]
    public async Task Read_MissingRequiredGameProperty_RejectsCachedValue()
    {
        await using var redis = await ConnectionMultiplexer.ConnectAsync(fixture.CacheConnectionString);
        var cache = new GameStateCache<TestState>(redis, Options.Create(new GameStateCacheOptions()));
        var gameId = Guid.NewGuid();
        var state = new GameEnvelope<TestState>(
            Guid.CreateVersion7(),
            0,
            new EngineState(0, InviteCode: null, [], RewindSummary.Empty),
            new TestState(42)
        );
        await cache.Write(gameId, state);
        var database = redis.GetDatabase();
        var key = await FindCacheKey(redis, gameId);
        var json = (string)(await database.StringGetAsync(key))!;
        await database.StringSetAsync(key, json.Replace("\"Value\":42", "\"Other\":42", StringComparison.Ordinal));

        await Assert.ThrowsAsync<JsonException>(() => cache.Read(gameId));
        await cache.Remove(gameId);
    }

    [Fact]
    public async Task Read_MissingNestedRulesProperty_RejectsCachedValue()
    {
        await using var redis = await ConnectionMultiplexer.ConnectAsync(fixture.CacheConnectionString);
        var cache = new GameStateCache<FixtureState>(redis, Options.Create(new GameStateCacheOptions()));
        var gameId = Guid.NewGuid();
        var state = new GameEnvelope<FixtureState>(
            Guid.CreateVersion7(),
            0,
            new EngineState(0, InviteCode: null, [], RewindSummary.Empty),
            new FixtureConfigurator().InitializeGame(new FixtureConfiguration(), ["member"], seed: 1)
        );
        await cache.Write(gameId, state);
        var database = redis.GetDatabase();
        var key = await FindCacheKey(redis, gameId);
        var json = (string)(await database.StringGetAsync(key))!;
        var node = System.Text.Json.Nodes.JsonNode.Parse(json)!;
        Assert.True(node["Game"]!["Random"]!.AsObject().Remove("S0"));
        await database.StringSetAsync(key, node.ToJsonString());

        await Assert.ThrowsAsync<JsonException>(() => cache.Read(gameId));
        await cache.Remove(gameId);
    }

    [Theory]
    [InlineData("Secrets", "null")]
    [InlineData("Journal", "[null]")]
    public async Task Read_NullNonNullableRulesValue_RejectsCachedValue(string property, string invalidJson)
    {
        await using var redis = await ConnectionMultiplexer.ConnectAsync(fixture.CacheConnectionString);
        var cache = new GameStateCache<FixtureState>(redis, Options.Create(new GameStateCacheOptions()));
        var gameId = Guid.NewGuid();
        var state = new GameEnvelope<FixtureState>(
            Guid.CreateVersion7(),
            0,
            new EngineState(0, InviteCode: null, [], RewindSummary.Empty),
            new FixtureConfigurator().InitializeGame(new FixtureConfiguration(), ["member"], seed: 1)
        );
        await cache.Write(gameId, state);
        var valid = await cache.Read(gameId);
        Assert.NotNull(valid);
        Assert.Null(valid.Engine.InviteCode);
        Assert.Null(valid.Game.Revealed);
        var database = redis.GetDatabase();
        var key = await FindCacheKey(redis, gameId);
        var json = (string)(await database.StringGetAsync(key))!;
        var node = System.Text.Json.Nodes.JsonNode.Parse(json)!;
        node["Game"]![property] = System.Text.Json.Nodes.JsonNode.Parse(invalidJson);
        await database.StringSetAsync(key, node.ToJsonString());

        await Assert.ThrowsAsync<JsonException>(() => cache.Read(gameId));
        await cache.Remove(gameId);
    }

    internal static async Task<RedisKey> FindCacheKey(IConnectionMultiplexer redis, Guid gameId)
    {
        var server = redis.GetServer(redis.GetEndPoints()[0]);
        var keys = new List<RedisKey>();
        await foreach (var key in server.KeysAsync(pattern: $"game-state:*:{gameId}"))
            keys.Add(key);
        return Assert.Single(keys);
    }

    [Fact]
    public async Task Write_ConfiguredExpiration_UsesConfiguredLifetime()
    {
        await using var redis = await ConnectionMultiplexer.ConnectAsync(fixture.CacheConnectionString);
        var cache = new GameStateCache<TestState>(
            redis,
            Options.Create(new GameStateCacheOptions { Expiration = TimeSpan.FromMinutes(5) })
        );
        var gameId = Guid.NewGuid();
        await cache.Write(
            gameId,
            new GameEnvelope<TestState>(
                Guid.CreateVersion7(),
                0,
                new EngineState(0, InviteCode: null, [], RewindSummary.Empty),
                new TestState(42)
            )
        );
        var key = await FindCacheKey(redis, gameId);
        var remaining = await redis.GetDatabase().KeyTimeToLiveAsync(key);
        Assert.NotNull(remaining);
        Assert.InRange(remaining.Value, TimeSpan.FromMinutes(4), TimeSpan.FromMinutes(5));
        await cache.Remove(gameId);
    }

    private sealed record TestState(int Value);
}
