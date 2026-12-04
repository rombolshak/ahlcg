using Ahlcg.ApiService.IntegrationTests.Fixture;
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
        var cache = new GameStateCache<TestState>(redis);
        var gameId = Guid.NewGuid();
        var summary = new HistorySummary(
            3,
            1,
            new Dictionary<string, int> { ["turn"] = 2 },
            new HistoryAction(3, 3, "member", "action")
        );
        var state = new GameState<TestState>(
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
        Assert.Equal(state.Engine.Slots, loaded.Engine.Slots);
        Assert.Equal(summary.Checkpoints, loaded.Engine.History.Checkpoints);
        Assert.Equal(summary.LastAction, loaded.Engine.History.LastAction);

        await cache.Remove(gameId);
        Assert.Null(await cache.Read(gameId));
        Assert.Equal(42, loaded.Game.Value);
    }

    private sealed record TestState(int Value);
}
