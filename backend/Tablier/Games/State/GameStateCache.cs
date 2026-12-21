using System.Text.Json;
using Microsoft.Extensions.Options;
using StackExchange.Redis;

namespace Tablier.Games.State;

internal sealed class GameStateCache<TState>(IConnectionMultiplexer redis, IOptions<GameStateCacheOptions> options)
    : IGameStateCache<TState>
{
    private static readonly string ProcessId = Guid.NewGuid().ToString();
    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        RespectRequiredConstructorParameters = true,
        RespectNullableAnnotations = true,
    };

    public async Task<GameEnvelope<TState>?> Read(Guid gameId, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var value = await redis.GetDatabase().StringGetAsync(GetKey(gameId));
        if (!value.HasValue)
            return null;
        var state = JsonSerializer.Deserialize<GameEnvelope<TState>>((string)value!, SerializerOptions)
            ?? throw new JsonException("A cached game state cannot be null.");
        return state;
    }

    public async Task Write(Guid gameId, GameEnvelope<TState> state, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (
            !await redis
                .GetDatabase()
                .StringSetAsync(GetKey(gameId), JsonSerializer.Serialize(state), options.Value.Expiration)
        )
            throw new InvalidOperationException("The game state cache write was not accepted.");
    }

    public async Task Remove(Guid gameId, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        await redis.GetDatabase().KeyDeleteAsync(GetKey(gameId));
    }

    private static string GetKey(Guid gameId) => $"game-state:{ProcessId}:{gameId}";
}
