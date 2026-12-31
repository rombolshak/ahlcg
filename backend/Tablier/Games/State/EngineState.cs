using System.Text.Json.Serialization;
using Tablier.Engine.History.Live;

namespace Tablier.Games.State;

internal sealed record EngineState(
    int GameVersion,
    string? InviteCode,
    IReadOnlyList<MemberSlot> Members,
    RewindSummary Rewind,
    RewindProposal? Proposal = null
);

#pragma warning disable MA0048
internal enum ProposalChange
{
    Refused,
    Unchanged,
    Changed,
}

internal enum ProposalStatus
{
    Pending,
    Rewound,
    Rejected,
    Invalidated,
}

internal sealed record RewindDestination(string CheckpointId, int Version);

[JsonPolymorphic(TypeDiscriminatorPropertyName = "$type")]
[JsonDerivedType(typeof(RewindProposal.Open), "open")]
[JsonDerivedType(typeof(RewindProposal.Rewound), "rewound")]
[JsonDerivedType(typeof(RewindProposal.Rejected), "rejected")]
[JsonDerivedType(typeof(RewindProposal.Invalidated), "invalidated")]
internal abstract class RewindProposal
{
    private RewindProposal(
        Guid id,
        int sourceGameVersion,
        string requesterId,
        RewindDestination destination,
        IReadOnlyList<string> requiredVoterIds,
        IReadOnlyList<string> approvedVoterIds
    )
    {
        Id = id;
        SourceGameVersion = sourceGameVersion;
        RequesterId = requesterId;
        Destination = destination;
        RequiredVoterIds = Array.AsReadOnly(requiredVoterIds.ToArray());
        ApprovedVoterIds = Array.AsReadOnly(approvedVoterIds.ToArray());
    }

    public Guid Id { get; }
    public int SourceGameVersion { get; }
    public string RequesterId { get; }
    public RewindDestination Destination { get; }
    public IReadOnlyList<string> RequiredVoterIds { get; }
    public IReadOnlyList<string> ApprovedVoterIds { get; }

    [JsonIgnore]
    public abstract ProposalStatus Status { get; }

    public sealed class Open(
        Guid id,
        int sourceGameVersion,
        string requesterId,
        RewindDestination destination,
        IReadOnlyList<string> requiredVoterIds,
        IReadOnlyList<string> approvedVoterIds,
        DateTimeOffset openedAt
    ) : RewindProposal(id, sourceGameVersion, requesterId, destination, requiredVoterIds, approvedVoterIds)
    {
        public DateTimeOffset OpenedAt { get; } = openedAt;
        public override ProposalStatus Status => ProposalStatus.Pending;

        public override (ProposalChange Change, RewindProposal Proposal) Answer(string userId, bool approve)
        {
            if (!approve && (userId == RequesterId || RequiredVoterIds.Contains(userId, StringComparer.Ordinal)))
                return (
                    ProposalChange.Changed,
                    new Rejected(
                        Id,
                        SourceGameVersion,
                        RequesterId,
                        Destination,
                        RequiredVoterIds,
                        ApprovedVoterIds,
                        userId
                    )
                );
            if (!RequiredVoterIds.Contains(userId, StringComparer.Ordinal))
                return (ProposalChange.Refused, this);
            if (ApprovedVoterIds.Contains(userId, StringComparer.Ordinal))
                return (ProposalChange.Unchanged, this);
            return (
                ProposalChange.Changed,
                new Open(
                    Id,
                    SourceGameVersion,
                    RequesterId,
                    Destination,
                    RequiredVoterIds,
                    [.. ApprovedVoterIds, userId],
                    OpenedAt
                )
            );
        }

        public override (ProposalChange Change, RewindProposal Proposal) ConfirmRewind() =>
            HasAllApprovals()
                ? (
                    ProposalChange.Changed,
                    new Rewound(Id, SourceGameVersion, RequesterId, Destination, RequiredVoterIds, ApprovedVoterIds)
                )
                : (ProposalChange.Refused, this);

        public override (ProposalChange Change, RewindProposal Proposal) Invalidate() =>
            (
                ProposalChange.Changed,
                new Invalidated(Id, SourceGameVersion, RequesterId, Destination, RequiredVoterIds, ApprovedVoterIds)
            );
    }

    public sealed class Rewound(
        Guid id,
        int sourceGameVersion,
        string requesterId,
        RewindDestination destination,
        IReadOnlyList<string> requiredVoterIds,
        IReadOnlyList<string> approvedVoterIds
    ) : RewindProposal(id, sourceGameVersion, requesterId, destination, requiredVoterIds, approvedVoterIds)
    {
        public override ProposalStatus Status => ProposalStatus.Rewound;
    }

    public sealed class Rejected(
        Guid id,
        int sourceGameVersion,
        string requesterId,
        RewindDestination destination,
        IReadOnlyList<string> requiredVoterIds,
        IReadOnlyList<string> approvedVoterIds,
        string rejectedByUserId
    ) : RewindProposal(id, sourceGameVersion, requesterId, destination, requiredVoterIds, approvedVoterIds)
    {
        public string RejectedByUserId { get; } = rejectedByUserId;
        public override ProposalStatus Status => ProposalStatus.Rejected;
    }

    public sealed class Invalidated(
        Guid id,
        int sourceGameVersion,
        string requesterId,
        RewindDestination destination,
        IReadOnlyList<string> requiredVoterIds,
        IReadOnlyList<string> approvedVoterIds
    ) : RewindProposal(id, sourceGameVersion, requesterId, destination, requiredVoterIds, approvedVoterIds)
    {
        public override ProposalStatus Status => ProposalStatus.Invalidated;
    }

    public bool HasAllApprovals() => RequiredVoterIds.All(id => ApprovedVoterIds.Contains(id, StringComparer.Ordinal));

    public virtual (ProposalChange Change, RewindProposal Proposal) Answer(string userId, bool approve) =>
        (ProposalChange.Refused, this);

    public virtual (ProposalChange Change, RewindProposal Proposal) ConfirmRewind() => (ProposalChange.Refused, this);

    public virtual (ProposalChange Change, RewindProposal Proposal) Invalidate() => (ProposalChange.Unchanged, this);
}
#pragma warning restore MA0048
