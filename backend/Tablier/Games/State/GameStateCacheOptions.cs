namespace Tablier.Games.State;

internal sealed class GameStateCacheOptions
{
    public const string SectionName = "GameStateCache";

    public TimeSpan Expiration { get; set; } = TimeSpan.FromHours(1);
}
