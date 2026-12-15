using System.Text.Json;
using System.Text.Json.Nodes;
using Json.Patch;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Options;
using Tablier.Contract;
using Tablier.Engine.Execution.Contracts;
using Tablier.Games.State;

namespace Tablier.Engine.Execution;

internal sealed class MemberViewProjection<TState, TView>(
    IGameStateProcessor<TState> processor,
    IGameViewProjector<TState, TView> projector,
    IOptions<JsonHubProtocolOptions> hubOptions
)
    where TState : ISchemaVersioned
{
    private readonly JsonSerializerOptions _wireOptions = hubOptions.Value.PayloadSerializerOptions;

    public MemberSnapshot ProjectSnapshot(GameEnvelope<TState> envelope, string member)
    {
        var view = ProjectGameView(envelope, member);
        return new MemberSnapshot(
            new MemberEnvelope(envelope.SyncId, envelope.Version, ProjectEngineView(envelope), view),
            ComputeActionPatches(envelope, member, view)
        );
    }

    public JsonPatch CreateEnginePatch(GameEnvelope<TState> before, GameEnvelope<TState> after) =>
        SerializeEngineView(before).CreatePatch(SerializeEngineView(after));

    public EnvelopeDelta ProjectDelta(
        GameEnvelope<TState> before,
        GameEnvelope<TState> after,
        string member,
        JsonPatch enginePatch
    )
    {
        var beforeView = ProjectGameView(before, member);
        var afterView = ProjectGameView(after, member);
        return new EnvelopeDelta(
            after.SyncId,
            after.Version,
            enginePatch,
            beforeView.CreatePatch(afterView),
            before.Engine.GameVersion == after.Engine.GameVersion
                ? null
                : ComputeActionPatches(after, member, afterView)
        );
    }

    private static EngineView ProjectEngineView(GameEnvelope<TState> envelope)
    {
        var engine = envelope.Engine;
        return new EngineView(engine.GameVersion, engine.InviteCode, engine.Members, engine.Rewind.GetTargets());
    }

    private JsonNode SerializeEngineView(GameEnvelope<TState> envelope) =>
        JsonSerializer.SerializeToNode(ProjectEngineView(envelope), _wireOptions)
        ?? throw new InvalidOperationException("An engine view cannot be null.");

    private JsonNode ProjectGameView(GameEnvelope<TState> envelope, string member) =>
        ProjectView(envelope.Game, member);

    private Dictionary<string, JsonPatch> ComputeActionPatches(
        GameEnvelope<TState> envelope,
        string member,
        JsonNode view
    )
    {
        var state = envelope.Game;
        var offered = processor.GetMembersActions(state).GetValueOrDefault(member) ?? new HashSet<string>();
        return offered.ToDictionary(
            action => action,
            action => view.CreatePatch(ProjectView(processor.Execute(state, member, action).State, member)),
            StringComparer.Ordinal
        );
    }

    private JsonNode ProjectView(TState state, string member) =>
        JsonSerializer.SerializeToNode(projector.GetMemberView(state, member), _wireOptions)
        ?? throw new InvalidOperationException("A view cannot be null.");
}
