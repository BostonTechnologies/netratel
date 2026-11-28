namespace NetRatel.Infrastructure.Persistence;

public sealed class JobRunRecord
{
    public long Id { get; set; }
    public long JobId { get; set; }
    public long? ParentRunId { get; set; }
    public bool IsAggregate { get; set; }
    public string? TargetPlanJson { get; set; }
    public string? TargetPlanDigest { get; set; }
    public string? DefinitionDigest { get; set; }
    public int? TenantId { get; set; }
    public Guid? AgentId { get; set; }
    // Nullable for historical runs; populated only from accepted invocation context.
    public NetRatel.Shared.ClientEnvironment? Environment { get; set; }
    public string? TargetDisplayName { get; set; }
    public string? TargetHostName { get; set; }
    public string? TargetName { get; set; }
    // Retained only to display historical runs that predate Agent targeting.
    public string ClientIdentity { get; set; } = string.Empty;
    public string StartedBy { get; set; } = string.Empty;
    public int Status { get; set; }
    public int CurrentStepOrdinal { get; set; }
    public DateTimeOffset CreatedAtUtc { get; set; }
    public DateTimeOffset? StartedAtUtc { get; set; }
    public DateTimeOffset? ScheduledForUtc { get; set; }
    public long? ScheduleRevision { get; set; }
    public DateTimeOffset? ScheduledExecutionStartedAtUtc { get; set; }
    public DateTimeOffset? CompletedAtUtc { get; set; }
    public string? Error { get; set; }
    public string? InputsJson { get; set; }
    public string? OptionsJson { get; set; }
    // Only sanitized ordinary projections belong in InputsJson/OptionsJson.
    public string? InputSensitivityJson { get; set; }
    public string? ProtectedExecutionJson { get; set; }
    public JobDefinition? Job { get; set; }
    public List<JobStepRunRecord> Steps { get; set; } = [];
    public List<JobTaskActivityRecord> Activities { get; set; } = [];
}
