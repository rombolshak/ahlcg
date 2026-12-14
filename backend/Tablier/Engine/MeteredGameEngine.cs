using System.Text.Json;
using Tablier.Engine.Execution.Contracts;
using Tablier.Telemetry;

namespace Tablier.Engine;

internal sealed class MeteredGameEngine(IGameEngine inner, TablierMetrics metrics, TimeProvider time)
    : MeteredDecorator(metrics.EngineDuration, time),
        IGameEngine
{
    public Task<CreateGameResult> Create(
        string owner,
        string idempotencyKey,
        JsonElement configuration,
        CancellationToken ct = default
    ) =>
        MeasureAsync(
            "create",
            () => inner.Create(owner, idempotencyKey, configuration, ct),
            result => result is CreateGameResult.Created ? OutcomeOk : OutcomeRefused
        );

    public Task<JoinGameResult> Join(string member, string code, CancellationToken ct = default) =>
        MeasureAsync(
            "join",
            () => inner.Join(member, code, ct),
            result => result is JoinGameResult.Joined ? OutcomeOk : OutcomeRefused
        );

    public Task<bool> Connect(GameConnection connection, Action abort, CancellationToken ct = default) =>
        MeasureAsync(
            "connect",
            () => inner.Connect(connection, abort, ct),
            result => result ? OutcomeOk : OutcomeRefused
        );

    public Task Disconnect(GameConnection connection) => MeasureAsync("disconnect", () => inner.Disconnect(connection));

    public Task<IReadOnlyList<MemberDto>?> GetMembers(GameConnection connection, CancellationToken ct = default) =>
        MeasureAsync(
            "get_members",
            () => inner.GetMembers(connection, ct),
            result => result is null ? OutcomeRefused : OutcomeOk
        );

    public Task<MemberSnapshot?> GetSnapshot(
        GameConnection connection,
        KnownState? knownState,
        CancellationToken ct = default
    ) =>
        MeasureAsync(
            "get_member_state",
            () => inner.GetSnapshot(connection, knownState, ct),
            state => state is null ? OutcomeRefused : OutcomeOk
        );

    public Task<int> Execute(
        GameConnection connection,
        string action,
        KnownState knownState,
        CancellationToken ct = default
    ) =>
        MeasureAsync(
            "execute",
            () => inner.Execute(connection, action, knownState, ct),
            version => version > 0 ? OutcomeOk : OutcomeRefused
        );

    public Task<MemberCommandRefusal?> RemoveMember(
        GameConnection connection,
        string member,
        KnownState knownState,
        CancellationToken ct = default
    ) =>
        MeasureAsync(
            "remove_member",
            () => inner.RemoveMember(connection, member, knownState, ct),
            result => result is null ? OutcomeOk : OutcomeRefused
        );

    public Task<MemberCommandRefusal?> SetMemberCount(
        GameConnection connection,
        int count,
        KnownState knownState,
        CancellationToken ct = default
    ) =>
        MeasureAsync(
            "set_member_count",
            () => inner.SetMemberCount(connection, count, knownState, ct),
            result => result is null ? OutcomeOk : OutcomeRefused
        );
}
