using Tablier.Games.State;
using Tablier.Telemetry;

namespace Tablier.Engine.Execution.Envelopes;

internal sealed partial class RewindProposalObserver(
    TablierMetrics metrics,
    TimeProvider time,
    ILogger<RewindProposalObserver> logger
)
{
    public void Observe(Guid gameId, RewindProposal? before, RewindProposal? after)
    {
        if (
            before is not RewindProposal.Open pending
            || after is not { } terminal
            || terminal.Id != pending.Id
            || terminal.Status is not (ProposalStatus.Rewound or ProposalStatus.Rejected or ProposalStatus.Invalidated)
        )
            return;

        metrics.RewindProposalDuration.Record(
            (time.GetUtcNow() - pending.OpenedAt).TotalSeconds,
            new KeyValuePair<string, object?>("status", terminal.Status.ToString().ToLowerInvariant())
        );
        if (terminal.Status == ProposalStatus.Invalidated)
            LogRewindProposalInvalidated(logger, gameId, terminal.Id);
    }

    [LoggerMessage(LogLevel.Information, "Rewind proposal {ProposalId} invalidated for game {GameId}")]
    private static partial void LogRewindProposalInvalidated(ILogger logger, Guid gameId, Guid proposalId);
}
