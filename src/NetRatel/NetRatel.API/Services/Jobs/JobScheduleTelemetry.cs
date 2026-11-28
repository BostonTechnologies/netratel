using System.Diagnostics.Metrics;
using NetRatel.Shared.Contracts.Jobs;

namespace NetRatel.API.Services.Jobs;

internal static class JobScheduleTelemetry
{
    private static readonly Meter Meter = new("NetRatel");
    private static readonly Counter<long> Occurrences = Meter.CreateCounter<long>("netratel.jobs.scheduler.occurrences");
    private static readonly Counter<long> ExpiredClaims = Meter.CreateCounter<long>("netratel.jobs.scheduler.claims.expired");
    private static readonly Counter<long> Duplicates = Meter.CreateCounter<long>("netratel.jobs.scheduler.duplicates.suppressed");
    private static readonly Counter<long> Errors = Meter.CreateCounter<long>("netratel.jobs.scheduler.errors");
    private static readonly Gauge<int> Backlog = Meter.CreateGauge<int>("netratel.jobs.scheduler.backlog");
    private static readonly Gauge<int> Healthy = Meter.CreateGauge<int>("netratel.jobs.scheduler.healthy");
    private static readonly Histogram<double> Admission = Meter.CreateHistogram<double>("netratel.jobs.scheduler.admission.delay", "s");
    private static readonly Histogram<double> ExecutionStart = Meter.CreateHistogram<double>("netratel.jobs.scheduler.execution_start.delay", "s");

    internal static void RecordOutcome(JobScheduleOutcome outcome) => Occurrences.Add(1, new KeyValuePair<string, object?>("outcome", outcome.ToString()));
    internal static void RecordExpired(int count) { if (count != 0) ExpiredClaims.Add(count); }
    internal static void RecordDuplicate() => Duplicates.Add(1);
    internal static void RecordError() { Errors.Add(1); Healthy.Record(0); }
    internal static void RecordHealthy(int pending) { Backlog.Record(pending); Healthy.Record(1); }
    internal static void RecordAdmission(ScheduledJobRunDto timing) => Admission.Record(timing.DispatchLagSeconds);
    internal static void RecordExecutionStart(ScheduledJobRunDto timing)
    {
        if (timing.ExecutionStartLagSeconds is { } lag) ExecutionStart.Record(lag);
    }
}
