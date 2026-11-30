using System.Diagnostics.Metrics;
using NetRatel.Shared.Contracts.Sensors;

namespace NetRatel.API.Services.Sensors;

internal static class SensorTelemetry
{
    internal const string MeterName = "NetRatel.Sensors";
    private static readonly Meter Meter = new(MeterName);
    private static readonly Counter<long> Results = Meter.CreateCounter<long>("netratel.sensors.results");
    private static readonly Counter<long> WorkerErrors = Meter.CreateCounter<long>("netratel.sensors.scheduler.errors");
    private static readonly Histogram<double> ScheduleLag = Meter.CreateHistogram<double>("netratel.sensors.scheduler.lag", "ms");
    private static readonly UpDownCounter<long> ActiveWork = Meter.CreateUpDownCounter<long>("netratel.sensors.server.active");

    internal static void Completed(SensorOutcome outcome, SensorSourceKind source) =>
        Results.Add(1, new KeyValuePair<string, object?>("outcome", outcome.ToString()), new("source", source.ToString()));

    internal static void Failed() => WorkerErrors.Add(1);
    internal static void Lag(double milliseconds) => ScheduleLag.Record(Math.Max(0, milliseconds));
    internal static void Active(int change) => ActiveWork.Add(change);
}
