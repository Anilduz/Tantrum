using System.Diagnostics;
using System.Diagnostics.Metrics;

namespace Tantrum;

/// <summary>Names of the ActivitySource and Meter Tantrum publishes to.</summary>
public static class ChaosTelemetry
{
    /// <summary>Name of the <see cref="ActivitySource"/> and <see cref="Meter"/>: "Tantrum".</summary>
    public const string SourceName = "Tantrum";

    /// <summary>Name of the activity event added for each injected fault.</summary>
    public const string FaultEventName = "tantrum.fault";

    /// <summary>Counter of injected faults, tagged with kind, operation and client.</summary>
    public const string FaultsCounterName = "tantrum.faults";

    /// <summary>Counter of calls seen by chaos clients.</summary>
    public const string CallsCounterName = "tantrum.calls";

    /// <summary>Histogram of injected delays in milliseconds.</summary>
    public const string InjectedDelayHistogramName = "tantrum.injected_delay";

    internal static readonly ActivitySource Source = new(SourceName, typeof(ChaosTelemetry).Assembly.GetName().Version?.ToString());
    internal static readonly Meter Meter = new(SourceName, typeof(ChaosTelemetry).Assembly.GetName().Version?.ToString());
    internal static readonly Counter<long> Faults = Meter.CreateCounter<long>(FaultsCounterName, "{fault}", "Faults injected by Tantrum.");
    internal static readonly Counter<long> Calls = Meter.CreateCounter<long>(CallsCounterName, "{call}", "Calls that went through a Tantrum chaos client.");
    internal static readonly Histogram<double> InjectedDelay = Meter.CreateHistogram<double>(InjectedDelayHistogramName, "ms", "Delay injected by latency and timeout faults.");
}
