namespace Tablier.Contract;

public interface IGameConfigurator<in TConfiguration, out TState>
{
    MemberCountLimits MemberCountLimits { get; }

    TState InitializeGame(TConfiguration configuration, IReadOnlyList<string> members, ulong seed);
}
