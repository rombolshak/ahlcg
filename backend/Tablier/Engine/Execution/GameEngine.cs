using System.Text.Json;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Options;
using Tablier.Contract;
using Tablier.Data;
using Tablier.Engine.Execution.Contracts;
using Tablier.Engine.History;
using Tablier.Games;
using Tablier.Games.Sessions;
using Tablier.Games.State;

namespace Tablier.Engine.Execution;

internal sealed class GameEngine<TConfiguration, TState, TView> : IGameEngine
    where TState : ISchemaVersioned
{
    private readonly GameGameplay<TConfiguration, TState, TView> _gameplay;
    private readonly GameMembership<TConfiguration, TState, TView> _membership;

    public GameEngine(
        GameRules<TConfiguration, TState, TView> rules,
        IGameHistory<TState> history,
        IGameStateCache<TState> cache,
        GameMutationGate mutationGate,
        ApplicationDbContext db,
        IHubContext<GameHub, IGameClient> hub,
        IOptions<JsonHubProtocolOptions> hubOptions,
        GameSessions sessions,
        TimeProvider timeProvider,
        ILogger<GameEngine<TConfiguration, TState, TView>> logger
    )
    {
        var envelopes = new GameEnvelopes<TConfiguration, TState, TView>(
            rules,
            history,
            cache,
            db,
            hub,
            hubOptions,
            sessions,
            logger
        );
        _gameplay = new(rules, history, mutationGate, hub, sessions, envelopes, logger);
        _membership = new(rules, history, mutationGate, db, hub, sessions, timeProvider, _gameplay, envelopes, logger);
    }

    public Task<CreateGameResult> Create(
        string owner,
        string idempotencyKey,
        JsonElement configuration,
        CancellationToken ct = default
    ) => _membership.Create(owner, idempotencyKey, configuration, ct);

    public Task<JoinGameResult> Join(string member, string code, CancellationToken ct = default) =>
        _membership.Join(member, code, ct);

    public Task<bool> Connect(GameConnection connection, Action abort, CancellationToken ct = default) =>
        _membership.Connect(connection, abort, ct);

    public Task Disconnect(GameConnection connection) => _membership.Disconnect(connection);

    public Task<IReadOnlyList<MemberDto>?> GetMembers(GameConnection connection, CancellationToken ct = default) =>
        _membership.GetMembers(connection, ct);

    public Task<MemberCommandRefusal?> RemoveMember(
        GameConnection connection,
        string member,
        KnownState knownState,
        CancellationToken ct = default
    ) => _membership.RemoveMember(connection, member, knownState, ct);

    public Task<MemberCommandRefusal?> SetMemberCount(
        GameConnection connection,
        int count,
        KnownState knownState,
        CancellationToken ct = default
    ) => _membership.SetMemberCount(connection, count, knownState, ct);

    public Task<MemberSnapshot?> GetSnapshot(
        GameConnection connection,
        KnownState? knownState,
        CancellationToken ct = default
    ) => _gameplay.GetSnapshot(connection, knownState, ct);

    public Task<bool> Execute(
        GameConnection connection,
        string action,
        KnownState knownState,
        CancellationToken ct = default
    ) => _gameplay.Execute(connection, action, knownState, ct);
}
