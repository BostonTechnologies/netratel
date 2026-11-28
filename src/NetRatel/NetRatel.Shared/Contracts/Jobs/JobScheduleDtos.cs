using System.Text.Json.Serialization;

namespace NetRatel.Shared.Contracts.Jobs;

public sealed record JobScheduleDto(
    bool Enabled,
    string? TimeZoneId = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? TimeOfDay = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<string>? DaysOfWeek = null,
    string? CronExpression = null)
{
    public long Revision { get; init; }
    public JobScheduleActivation Activation { get; init; }
    public DateTimeOffset? NextScheduledAtUtc { get; init; }
    public JobScheduleOccurrenceDto? PreviousOccurrence { get; init; }
    public JobScheduleMisfirePolicy MisfirePolicy { get; init; } = JobScheduleMisfirePolicy.Skip;
    public JobScheduleOverlapPolicy OverlapPolicy { get; init; } = JobScheduleOverlapPolicy.Skip;
}

[JsonConverter(typeof(JsonStringEnumConverter<JobScheduleActivation>))]
public enum JobScheduleActivation { None = 0, PendingActivation = 1, Active = 2, Disabled = 3 }

[JsonConverter(typeof(JsonStringEnumConverter<JobScheduleMisfirePolicy>))]
public enum JobScheduleMisfirePolicy { Skip = 0 }

[JsonConverter(typeof(JsonStringEnumConverter<JobScheduleOverlapPolicy>))]
public enum JobScheduleOverlapPolicy { Skip = 0 }

[JsonConverter(typeof(JsonStringEnumConverter<JobScheduleOutcome>))]
public enum JobScheduleOutcome
{
    Claimed = 0,
    Admitted = 1,
    Missed = 2,
    OverlapSkipped = 3,
    StaleSchedule = 4,
    AuthorityRejected = 5,
    ValidationRejected = 6
}

public sealed record JobScheduleOccurrenceDto(
    long Revision,
    DateTimeOffset ScheduledAtUtc,
    JobScheduleOutcome Outcome,
    string? Reason,
    DateTimeOffset? AdmittedAtUtc,
    DateTimeOffset? MissedThroughUtc,
    [property: JsonNumberHandling(JsonNumberHandling.WriteAsString | JsonNumberHandling.AllowReadingFromString)]
    ulong? ParentRunId);

public sealed record JobSchedulePreviewRequest(JobScheduleDto Schedule, int? TenantId = null);

public sealed record JobSchedulePreviewDto(
    string CronExpression,
    string TimeZoneId,
    string Summary,
    IReadOnlyList<JobSchedulePreviewTime> NextOccurrences,
    int MinimumIntervalSeconds);

public sealed record JobSchedulePreviewTime(DateTimeOffset Local, DateTimeOffset Utc);

public sealed record JobScheduleUpdateRequest(JobScheduleDto Schedule, long? ExpectedRevision = null, bool Reauthorize = false);

public sealed record JobScheduleActivationRequest(long ExpectedRevision, bool Reauthorize = false);

public sealed record JobScheduleHistoryRequest(
    [property: JsonNumberHandling(JsonNumberHandling.AllowReadingFromString)] ulong JobId, int? Limit = null);

public sealed record ManagedJobScheduleUpdateRequest(
    [property: JsonNumberHandling(JsonNumberHandling.AllowReadingFromString)] ulong JobId,
    long ExpectedRevision, JobScheduleDto Schedule, bool Reauthorize = false);

public sealed record ManagedJobScheduleActivationRequest(
    [property: JsonNumberHandling(JsonNumberHandling.AllowReadingFromString)] ulong JobId,
    long ExpectedRevision, bool Reauthorize = false);

public sealed record ScheduledJobRunDto(long Revision, DateTimeOffset ScheduledAtUtc, DateTimeOffset AdmittedAtUtc,
    DateTimeOffset? ExecutionStartedAtUtc)
{
    public double DispatchLagSeconds => (AdmittedAtUtc - ScheduledAtUtc).TotalSeconds;
    public double? ExecutionStartLagSeconds => (ExecutionStartedAtUtc - ScheduledAtUtc)?.TotalSeconds;
}

public static class JobSchedulePresets
{
    public const string Every30Seconds = "*/30 * * * * *";
    public const string EveryMinute = "* * * * *";
    public const string Every5Minutes = "*/5 * * * *";
    public const string Every15Minutes = "*/15 * * * *";
    public const string Every30Minutes = "*/30 * * * *";
    public const string Hourly = "0 * * * *";

    public static string? Describe(string expression) => expression switch
    {
        Every30Seconds => "Every 30 seconds",
        EveryMinute => "Every minute",
        Every5Minutes => "Every 5 minutes",
        Every15Minutes => "Every 15 minutes",
        Every30Minutes => "Every 30 minutes",
        Hourly => "Every hour",
        _ => null
    };
}
