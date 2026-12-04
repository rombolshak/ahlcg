using System.Diagnostics.Metrics;

namespace Tablier.Telemetry;

public sealed class TablierMetrics
{
    public const string MeterName = "Tablier";

    public TablierMetrics(IMeterFactory meterFactory)
    {
        var meter = meterFactory.Create(MeterName);
        HistoryDuration = meter.CreateHistogram<double>("tablier.history.duration", unit: "s");
        EngineDuration = meter.CreateHistogram<double>("tablier.engine.duration", unit: "s");
        RulesDuration = meter.CreateHistogram<double>("tablier.rules.duration", unit: "s");
        GateWait = meter.CreateHistogram<double>("tablier.game_gate.wait", unit: "s");
        RebuildDuration = meter.CreateHistogram<double>("tablier.envelope.rebuild.duration", unit: "s");
        PublicationDuration = meter.CreateHistogram<double>("tablier.envelope.publication.duration", unit: "s");
    }

    public Histogram<double> HistoryDuration { get; }

    public Histogram<double> EngineDuration { get; }

    public Histogram<double> RulesDuration { get; }

    public Histogram<double> GateWait { get; }

    public Histogram<double> RebuildDuration { get; }

    public Histogram<double> PublicationDuration { get; }
}
