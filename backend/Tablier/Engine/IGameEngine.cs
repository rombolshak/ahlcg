using System.Text.Json;
using Tablier.Engine.Execution.Contracts;

namespace Tablier.Engine;

internal interface IGameEngine
{
    const int ActionRejected = -1;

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

    Task<MemberSnapshot?> GetSnapshot(
        GameConnection connection,
        KnownState? knownState,
        CancellationToken ct = default
    );

    Task<int> Execute(GameConnection connection, string action, KnownState knownState, CancellationToken ct = default);

    Task<bool> RequestRewind(
        GameConnection connection,
        string checkpointId,
        KnownState knownState,
        CancellationToken ct = default
    );

    Task<bool> AnswerRewind(
        GameConnection connection,
        Guid proposalId,
        bool approve,
        KnownState knownState,
        CancellationToken ct = default
    );

    Task<MemberCommandRefusal?> RemoveMember(
        GameConnection connection,
        string member,
        KnownState knownState,
        CancellationToken ct = default
    );

    Task<MemberCommandRefusal?> SetMemberCount(
        GameConnection connection,
        int count,
        KnownState knownState,
        CancellationToken ct = default
    );
}
