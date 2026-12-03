using System.Text.Json;
using Tablier.Engine.Execution;
using Tablier.Games;

namespace Tablier.Engine;

internal interface IGameEngine
{
    Task<CreateGameResult> Create(
        string owner,
        string idempotencyKey,
        JsonElement configuration,
        CancellationToken ct = default
    );

    Task<JoinGameResult> Join(string member, string code, CancellationToken ct = default);

    Task<bool> Connect(GameConnection connection, Action abort, CancellationToken ct = default);

    Task Disconnect(GameConnection connection);

    Task<IReadOnlyList<MemberDto>?> GetMembers(GameConnection connection, CancellationToken ct = default);

    Task<string?> RemoveMember(GameConnection connection, string member, CancellationToken ct = default);

    Task<string?> SetMemberCount(GameConnection connection, int count, CancellationToken ct = default);

    /// <summary>Returns null when the member has no view in the game state.</summary>
    Task<MemberState?> GetMemberState(GameConnection connection, CancellationToken ct = default);

    /// <summary>Returns null when the action was not committed and its optimistic result must be discarded.</summary>
    Task<int?> Execute(GameConnection connection, string action, CancellationToken ct = default);
}
