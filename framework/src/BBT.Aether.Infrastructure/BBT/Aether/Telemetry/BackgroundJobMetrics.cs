using System.Collections.Generic;
using System.Diagnostics.Metrics;

namespace BBT.Aether.Telemetry;

/// <summary>
/// Metrics of the background-job infrastructure, published on the
/// <see cref="MeterName"/> meter.
/// </summary>
public static class BackgroundJobMetrics
{
    /// <summary>Name of the meter (same as the infrastructure activity source).</summary>
    public const string MeterName = InfrastructureActivitySource.SourceName;

    private static readonly Meter Meter = new(MeterName, InfrastructureActivitySource.Version);

    /// <summary>
    /// Counts one-shot jobs the arming poller found still Scheduled after their due time plus the
    /// grace period and armed again (an immediate arm that never reached the scheduler).
    /// Tagged with <c>job.handler_name</c>.
    /// </summary>
    public static readonly Counter<long> ScheduledRearmed = Meter.CreateCounter<long>(
        "aether.background_job.scheduled_rearmed",
        unit: "{job}",
        description: "One-shot jobs re-armed because they were still Scheduled after their due time and grace period.");

    internal static void RecordScheduledRearmed(string handlerName) =>
        ScheduledRearmed.Add(1, new KeyValuePair<string, object?>("job.handler_name", handlerName));
}
