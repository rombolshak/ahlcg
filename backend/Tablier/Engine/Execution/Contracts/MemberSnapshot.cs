using System.Text.Json.Nodes;
using Json.Patch;
using Tablier.Games.State;

namespace Tablier.Engine.Execution.Contracts;

#pragma warning disable MA0048
public sealed record KnownState(Guid SyncId, int Version, int GameVersion);

public sealed record EngineView(
    int GameVersion,
    string? InviteCode,
    IReadOnlyList<MemberSlot> Members,
    RewindView Rewind
);

public sealed record RewindTargetView(string CheckpointId, int Version);

public sealed record RewindProposalView(
    Guid Id,
    int SourceGameVersion,
    string RequesterId,
    RewindTargetView Destination,
    IReadOnlyList<string> RequiredVoterIds,
    IReadOnlyList<string> ApprovedVoterIds,
    string Status,
    string? RejectedByUserId
);

public sealed record RewindView(IReadOnlyList<RewindTargetView> Targets, RewindProposalView? Proposal);

public sealed record MemberEnvelope(Guid SyncId, int Version, EngineView Engine, JsonNode Game);

public sealed record MemberSnapshot(MemberEnvelope Envelope, IReadOnlyDictionary<string, JsonPatch> Actions);

public sealed record EnvelopeDelta(
    Guid SyncId,
    int Version,
    JsonPatch EnginePatch,
    JsonPatch GamePatch,
    IReadOnlyDictionary<string, JsonPatch>? Actions
);
#pragma warning restore MA0048
