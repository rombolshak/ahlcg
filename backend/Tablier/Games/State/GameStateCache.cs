using System.Text.Json;
using StackExchange.Redis;

namespace Tablier.Games.State;

internal sealed class GameStateCache<TState>(IConnectionMultiplexer redis) : IGameStateCache<TState>
{
    private static readonly TimeSpan Expiration = TimeSpan.FromHours(1);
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
        if (
            state.SyncId == Guid.Empty
            || state.Version < 0
            || state.Game is null
            || state.Engine is null
            || state.Engine.GameVersion < 0
            || state.Engine.Members is null
            || state.Engine.Rewind is null
            || state.Engine.Rewind.Checkpoints is null
            || state.Engine.Rewind.GameVersion != state.Engine.GameVersion
            || state.Engine.Members.Any(slot => slot is null || (slot.UserId is null && slot.IsOnline))
        )
            throw new JsonException("The cached game state is incomplete or inconsistent.");
        return state;
    }

    public async Task Write(Guid gameId, GameEnvelope<TState> state, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (!await redis.GetDatabase().StringSetAsync(GetKey(gameId), JsonSerializer.Serialize(state), Expiration))
            throw new InvalidOperationException("The game state cache write was not accepted.");
    }

    public async Task Remove(Guid gameId, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        await redis.GetDatabase().KeyDeleteAsync(GetKey(gameId));
    }

    internal static string GetKey(Guid gameId) => $"game-state:{ProcessId}:{gameId}";
}
