using System.Text.Json;
using Tablier.Contract;
using Tablier.Engine.Execution;
using Tablier.Engine.Execution.Contracts;
using Tablier.Telemetry;

namespace Tablier.Engine;

internal sealed class MeteredGameEngine<TConfiguration, TState, TView>(
    GameMembership<TConfiguration, TState, TView> membership,
    GameGameplay<TConfiguration, TState, TView> gameplay,
    TablierMetrics metrics,
    TimeProvider time
) : MeteredDecorator(metrics.EngineDuration, time), IGameEngine
    where TState : ISchemaVersioned
{
    public Task<CreateGameResult> Create(
        string owner,
        string idempotencyKey,
        JsonElement configuration,
        CancellationToken ct = default
    ) =>
        MeasureAsync(
            "create",
            () => membership.Create(owner, idempotencyKey, configuration, ct),
            result => result is CreateGameResult.Created ? OutcomeOk : OutcomeRefused
        );

    public Task<JoinGameResult> Join(string member, string code, CancellationToken ct = default) =>
        MeasureAsync(
            "join",
            () => membership.Join(member, code, ct),
            result => result is JoinGameResult.Joined ? OutcomeOk : OutcomeRefused
        );

    public Task<bool> Connect(GameConnection connection, Action abort, CancellationToken ct = default) =>
        MeasureAsync(
            "connect",
            () => membership.Connect(connection, abort, ct),
            result => result ? OutcomeOk : OutcomeRefused
        );

    public Task Disconnect(GameConnection connection) =>
        MeasureAsync("disconnect", () => membership.Disconnect(connection));

    public Task<IReadOnlyList<MemberDto>?> GetMembers(GameConnection connection, CancellationToken ct = default) =>
        MeasureAsync(
            "get_members",
            () => membership.GetMembers(connection, ct),
            result => result is null ? OutcomeRefused : OutcomeOk
        );

    public Task<MemberSnapshot?> GetSnapshot(
        GameConnection connection,
        KnownState? knownState,
        CancellationToken ct = default
    ) =>
        MeasureAsync(
            "get_member_state",
            () => gameplay.GetSnapshot(connection, knownState, ct),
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
            () => gameplay.Execute(connection, action, knownState, ct),
            version => version > 0 ? OutcomeOk : OutcomeRefused
        );

    public Task<bool> RequestRewind(
        GameConnection connection,
        string checkpointId,
        KnownState knownState,
        CancellationToken ct = default
    ) =>
        MeasureAsync(
            "request_rewind",
            () => gameplay.RequestRewind(connection, checkpointId, knownState, ct),
            result => result ? OutcomeOk : OutcomeRefused
        );

    public Task<bool> AnswerRewind(
        GameConnection connection,
        Guid proposalId,
        bool approve,
        KnownState knownState,
        CancellationToken ct = default
    ) =>
        MeasureAsync(
            "answer_rewind",
            () => gameplay.AnswerRewind(connection, proposalId, approve, knownState, ct),
            result => result ? OutcomeOk : OutcomeRefused
        );

    public Task<MemberCommandRefusal?> RemoveMember(
        GameConnection connection,
        string member,
        KnownState knownState,
        CancellationToken ct = default
    ) =>
        MeasureAsync(
            "remove_member",
            () => membership.RemoveMember(connection, member, knownState, ct),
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
            () => membership.SetMemberCount(connection, count, knownState, ct),
            result => result is null ? OutcomeOk : OutcomeRefused
        );
}
