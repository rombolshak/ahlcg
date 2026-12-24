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

internal sealed record RewindDestination(string CheckpointId, int Version);

internal sealed record RewindProposal(
    Guid Id,
    int SourceGameVersion,
    string RequesterId,
    RewindDestination Destination,
    IReadOnlyList<string> RequiredVoterIds,
    IReadOnlyList<string> ApprovedVoterIds,
    string Status,
    string? RejectedByUserId,
    DateTimeOffset OpenedAt
)
{
    public (ProposalChange Change, RewindProposal Proposal) Answer(string userId, bool approve)
    {
        if (Status != "pending")
            return (ProposalChange.Refused, this);
        if (userId == RequesterId)
            return approve
                ? (ProposalChange.Refused, this)
                : (ProposalChange.Changed, this with { Status = "rejected", RejectedByUserId = userId });
        if (!RequiredVoterIds.Contains(userId, StringComparer.Ordinal))
            return (ProposalChange.Refused, this);
        if (!approve)
            return (ProposalChange.Changed, this with { Status = "rejected", RejectedByUserId = userId });
        if (ApprovedVoterIds.Contains(userId, StringComparer.Ordinal))
            return (ProposalChange.Unchanged, this);
        return (ProposalChange.Changed, this with { ApprovedVoterIds = [.. ApprovedVoterIds, userId] });
    }

    public bool HasAllApprovals() => RequiredVoterIds.All(id => ApprovedVoterIds.Contains(id, StringComparer.Ordinal));

    public (ProposalChange Change, RewindProposal Proposal) ConfirmRewind() =>
        Status == "pending" && HasAllApprovals()
            ? (ProposalChange.Changed, this with { Status = "rewound" })
            : (ProposalChange.Refused, this);

    public (ProposalChange Change, RewindProposal Proposal) Invalidate() =>
        Status == "pending"
            ? (ProposalChange.Changed, this with { Status = "invalidated" })
            : (ProposalChange.Unchanged, this);
}
#pragma warning restore MA0048
