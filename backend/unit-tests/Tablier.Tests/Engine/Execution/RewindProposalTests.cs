using System.Reflection;
using System.Text.Json;
using Tablier.Contract;
using Tablier.Engine.History;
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
        Assert.Equal(ProposalStatus.Pending, second.Proposal.Status);
        Assert.Equal(ProposalStatus.Rewound, second.Proposal.ConfirmRewind().Proposal.Status);
        Assert.Empty(proposal.ApprovedVoterIds);
    }

    [Fact]
    public void Answer_PreviousApproverRejects_RecordsRejector()
    {
        var proposal = Create().Answer("one", approve: true).Proposal;

        var answer = proposal.Answer("one", approve: false);

        Assert.Equal(ProposalChange.Changed, answer.Change);
        Assert.Equal(ProposalStatus.Rejected, answer.Proposal.Status);
        Assert.Equal("one", Assert.IsType<RewindProposal.Rejected>(answer.Proposal).RejectedByUserId);
        Assert.Equal(ProposalChange.Refused, answer.Proposal.Answer("two", approve: true).Change);
    }

    [Fact]
    public void Answer_RequesterCancels_RecordsRequesterAsRejector()
    {
        var proposal = Create();

        Assert.Equal(ProposalChange.Refused, proposal.Answer("requester", approve: true).Change);
        Assert.Equal(ProposalChange.Refused, proposal.Answer("stranger", approve: false).Change);
        var cancelled = proposal.Answer("requester", approve: false).Proposal;
        Assert.Equal(ProposalStatus.Rejected, cancelled.Status);
        Assert.Equal("requester", Assert.IsType<RewindProposal.Rejected>(cancelled).RejectedByUserId);
        Assert.Equal(ProposalChange.Unchanged, cancelled.Invalidate().Change);
        Assert.Equal(ProposalChange.Refused, proposal.ConfirmRewind().Change);
        Assert.Equal(ProposalStatus.Invalidated, proposal.Invalidate().Proposal.Status);
    }

    [Fact]
    public void Answer_PreapprovedRequester_CanRepeatApprovalOrCancel()
    {
        var proposal = new RewindProposal.Open(
            Guid.NewGuid(),
            4,
            "requester",
            new RewindDestination("turn", 2),
            ["requester", "one"],
            ["requester"],
            DateTimeOffset.UnixEpoch
        );

        Assert.Equal(ProposalChange.Unchanged, proposal.Answer("requester", approve: true).Change);
        var cancellation = proposal.Answer("requester", approve: false);
        Assert.Equal(ProposalChange.Changed, cancellation.Change);
        Assert.Equal("requester", Assert.IsType<RewindProposal.Rejected>(cancellation.Proposal).RejectedByUserId);
    }

    [Fact]
    public void TerminalProposals_Transitions_RefuseAnswersAndConfirmationAndKeepInvalidation()
    {
        var open = Create();
        var approved = open.Answer("one", approve: true).Proposal.Answer("two", approve: true).Proposal;
        RewindProposal[] terminal =
        [
            approved.ConfirmRewind().Proposal,
            open.Answer("one", approve: false).Proposal,
            open.Invalidate().Proposal,
        ];

        foreach (var proposal in terminal)
        {
            Assert.Equal(ProposalChange.Refused, proposal.Answer("one", approve: true).Change);
            Assert.Equal(ProposalChange.Refused, proposal.Answer("requester", approve: false).Change);
            Assert.Equal(ProposalChange.Refused, proposal.ConfirmRewind().Change);
            var invalidation = proposal.Invalidate();
            Assert.Equal(ProposalChange.Unchanged, invalidation.Change);
            Assert.Same(proposal, invalidation.Proposal);
        }
    }

    [Fact]
    public void CacheSerialization_ProposalCases_RoundTripTheirState()
    {
        var open = Create();
        var approved = open.Answer("one", approve: true).Proposal.Answer("two", approve: true).Proposal;
        RewindProposal[] proposals =
        [
            open,
            approved.ConfirmRewind().Proposal,
            open.Answer("one", approve: false).Proposal,
            open.Invalidate().Proposal,
        ];
        var options = new JsonSerializerOptions
        {
            RespectRequiredConstructorParameters = true,
            RespectNullableAnnotations = true,
        };

        foreach (var proposal in proposals)
        {
            var json = JsonSerializer.Serialize(proposal);
            var restored = JsonSerializer.Deserialize<RewindProposal>(json, options);

            Assert.NotNull(restored);
            Assert.Equal(proposal.GetType(), restored.GetType());
            Assert.Equal(proposal.Status, restored.Status);
            Assert.Equal(proposal.Id, restored.Id);
            Assert.Equal(proposal.SourceGameVersion, restored.SourceGameVersion);
            Assert.Equal(proposal.RequesterId, restored.RequesterId);
            Assert.Equal(proposal.Destination, restored.Destination);
            Assert.Equal(proposal.RequiredVoterIds, restored.RequiredVoterIds);
            Assert.Equal(proposal.ApprovedVoterIds, restored.ApprovedVoterIds);
            if (proposal is RewindProposal.Open pending)
                Assert.Equal(pending.OpenedAt, Assert.IsType<RewindProposal.Open>(restored).OpenedAt);
            if (proposal is RewindProposal.Rejected rejected)
                Assert.Equal(
                    rejected.RejectedByUserId,
                    Assert.IsType<RewindProposal.Rejected>(restored).RejectedByUserId
                );
        }
    }

    [Fact]
    public void Proposal_Construction_ClosesHierarchyAndCopiesVotingLists()
    {
        var required = new List<string> { "one" };
        var approved = new List<string>();
        var proposal = new RewindProposal.Open(
            Guid.NewGuid(),
            4,
            "requester",
            new RewindDestination("turn", 2),
            required,
            approved,
            DateTimeOffset.UnixEpoch
        );

        required.Add("two");
        approved.Add("one");

        Assert.All(
            typeof(RewindProposal).GetConstructors(
                BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic
            ),
            constructor => Assert.True(constructor.IsPrivate)
        );
        Assert.Equal(["one"], proposal.RequiredVoterIds);
        Assert.Empty(proposal.ApprovedVoterIds);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Open_ActorRange_IncludesAndPreapprovesRequesterOnlyWhenPresent(bool requesterActed)
    {
        var execution = new RewindExecution<TestState>(null!, null!, null!, TimeProvider.System, null!);
        var actors = new HashSet<string>(StringComparer.Ordinal) { "other" };
        if (requesterActed)
            actors.Add("requester");

        var proposal = execution.Open(4, "requester", new RewindDestination("turn", 2), actors);

        Assert.Equal(actors.Count, proposal.RequiredVoterIds.Count);
        Assert.Equal(requesterActed, proposal.RequiredVoterIds.Contains("requester", StringComparer.Ordinal));
        Assert.Equal(requesterActed, proposal.ApprovedVoterIds.Contains("requester", StringComparer.Ordinal));
        Assert.Equal(
            requesterActed ? ProposalChange.Unchanged : ProposalChange.Refused,
            proposal.Answer("requester", approve: true).Change
        );
        Assert.Equal(ProposalChange.Changed, proposal.Answer("requester", approve: false).Change);
    }

    private sealed record TestState : ISchemaVersioned
    {
        public int SchemaVersion => 1;
    }

    private static RewindProposal.Open Create() =>
        new(
            Guid.NewGuid(),
            4,
            "requester",
            new RewindDestination("turn", 2),
            ["one", "two"],
            [],
            DateTimeOffset.UnixEpoch
        );
}
