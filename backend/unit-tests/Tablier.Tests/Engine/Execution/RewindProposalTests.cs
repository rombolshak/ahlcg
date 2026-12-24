using Tablier.Games.State;

namespace Tablier.Tests.Engine.Execution;

public class RewindProposalTests
{
    [Fact]
    public void Answer_RequiredVotes_QuorumRemainsPendingUntilConfirmed()
    {
        var proposal = Create();
        var first = proposal.Answer("one", approve: true);
        var repeated = first.Proposal.Answer("one", approve: true);
        var second = repeated.Proposal.Answer("two", approve: true);

        Assert.Equal(ProposalChange.Changed, first.Change);
        Assert.Equal(ProposalChange.Unchanged, repeated.Change);
        Assert.True(second.Proposal.HasAllApprovals());
        Assert.Equal("pending", second.Proposal.Status);
        Assert.Equal("rewound", second.Proposal.ConfirmRewind().Proposal.Status);
        Assert.Empty(proposal.ApprovedVoterIds);
    }

    [Fact]
    public void Answer_PreviousApproverRejects_RecordsRejector()
    {
        var proposal = Create().Answer("one", approve: true).Proposal;

        var answer = proposal.Answer("one", approve: false);

        Assert.Equal(ProposalChange.Changed, answer.Change);
        Assert.Equal("rejected", answer.Proposal.Status);
        Assert.Equal("one", answer.Proposal.RejectedByUserId);
        Assert.Equal(ProposalChange.Refused, answer.Proposal.Answer("two", approve: true).Change);
    }

    [Fact]
    public void Answer_RequesterCancels_RecordsRequesterAsRejector()
    {
        var proposal = Create();

        Assert.Equal(ProposalChange.Refused, proposal.Answer("requester", approve: true).Change);
        Assert.Equal(ProposalChange.Refused, proposal.Answer("stranger", approve: false).Change);
        var cancelled = proposal.Answer("requester", approve: false).Proposal;
        Assert.Equal("rejected", cancelled.Status);
        Assert.Equal("requester", cancelled.RejectedByUserId);
        Assert.Equal(ProposalChange.Unchanged, cancelled.Invalidate().Change);
        Assert.Equal(ProposalChange.Refused, proposal.ConfirmRewind().Change);
        Assert.Equal("invalidated", proposal.Invalidate().Proposal.Status);
    }

    private static RewindProposal Create() =>
        new(
            Guid.NewGuid(),
            4,
            "requester",
            new RewindDestination("turn", 2),
            ["one", "two"],
            [],
            "pending",
            RejectedByUserId: null,
            DateTimeOffset.UnixEpoch
        );
}
