using System.Collections.Generic;
using NetRatel.Shared;
using NetRatel.Shared.Contracts.Secrets;

namespace NetRatel.Shared.Contracts.Jobs;

public enum JobRunStatusDto
{
    Pending = 0,
    Running = 1,
    Succeeded = 2,
    Failed = 3,
    Cancelled = 4,
    TimedOut = 5,
    Unknown = 6
}

public enum JobStepRunStatusDto
{
    Pending = 0,
    Running = 1,
    Succeeded = 2,
    Failed = 3,
    Skipped = 4,
    Cancelled = 5,
    TimedOut = 6,
    Unknown = 7
}

public sealed record JobRunOptionDto(string Name, string Value, string? Source = null);

public sealed record JobProviderInput(string ParameterName, SecretReference Reference);

public record JobRunDto(
    [property: System.Text.Json.Serialization.JsonNumberHandling(System.Text.Json.Serialization.JsonNumberHandling.WriteAsString | System.Text.Json.Serialization.JsonNumberHandling.AllowReadingFromString)] ulong Id,
    [property: System.Text.Json.Serialization.JsonNumberHandling(System.Text.Json.Serialization.JsonNumberHandling.WriteAsString | System.Text.Json.Serialization.JsonNumberHandling.AllowReadingFromString)] ulong JobId,
    string JobName,
    int? TenantId,
    string ClientIdentity,
    string StartedBy,
    JobRunStatusDto Status,
    int CurrentStepOrdinal,
    long CreatedAtMicros,
    long? StartedAtMicros,
    long? CompletedAtMicros,
    string? Error,
    string? InputsJson,
    IReadOnlyList<JobRunOptionDto>? Options = null,
    string? TenantDisplayName = null,
    string? ClientDisplayName = null,
    ClientEnvironment? Environment = null,
    Guid? AgentId = null,
    string? TargetDisplayName = null,
    string? TargetHostName = null,
    string? TargetName = null,
    string? InputProtectionStatus = null,
    string? SubmittedDefinitionRevision = null
)
{
    public bool CanManage { get; init; } = true;
    public bool IsAggregate { get; init; }
    [System.Text.Json.Serialization.JsonNumberHandling(System.Text.Json.Serialization.JsonNumberHandling.WriteAsString | System.Text.Json.Serialization.JsonNumberHandling.AllowReadingFromString)]
    public ulong? ParentRunId { get; init; }
    public string? TargetPlanDigest { get; init; }
    public string? DefinitionDigest { get; init; }
    public JobTargetSource? TargetSource { get; init; }
    public JobExecutionPolicy? ExecutionPolicy { get; init; }
    public int TargetCount { get; init; }
    public int EffectiveConcurrency { get; init; }
    public JobRunNodeCountsDto? NodeCounts { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public ScheduledJobRunDto? Scheduling { get; init; }
    public IReadOnlyList<JobRunNodeDto>? Nodes { get; init; }
    public int NodesTotalCount { get; init; }
}


public record JobStepRunDto(
    [property: System.Text.Json.Serialization.JsonNumberHandling(System.Text.Json.Serialization.JsonNumberHandling.WriteAsString | System.Text.Json.Serialization.JsonNumberHandling.AllowReadingFromString)] ulong Id,
    [property: System.Text.Json.Serialization.JsonNumberHandling(System.Text.Json.Serialization.JsonNumberHandling.WriteAsString | System.Text.Json.Serialization.JsonNumberHandling.AllowReadingFromString)] ulong JobRunId,
    [property: System.Text.Json.Serialization.JsonNumberHandling(System.Text.Json.Serialization.JsonNumberHandling.WriteAsString | System.Text.Json.Serialization.JsonNumberHandling.AllowReadingFromString)] ulong? JobStepId,
    JobStepRunStatusDto Status,
    int Ordinal,
    string? TaskRequestId,
    long? StartedAtMicros,
    long? CompletedAtMicros,
    string? Error,
    string? LogText = null,
    string? ScriptName = null,
    string? ScriptType = null,
    string? CommandLabel = null,
    int? ExitCode = null
)
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public ObservedExecutionIdentity? ObservedIdentity { get; init; }
    public string? RequestedExecutor { get; init; }
    public string? ResolvedEngine { get; init; }
}

public sealed record PagedJobRunsDto(
    IReadOnlyList<JobRunDto> Items,
    int TotalCount);

/// <summary>
/// Request to run a job. InputsJson is the resolved Job inputs (e.g. map of JobParam.Name → value).
/// ClientIdentityOverride allows directing to a specific client; otherwise Job.ClientIdentity is used.
/// </summary>
public record RunJobRequest(
    string StartedBy,
    string? InputsJson,
    string? ClientIdentityOverride,
    int? ExpectedRuntimeSeconds = null,
    int? GraceSeconds = null,
    int? HardTimeoutSeconds = null,
    ClientEnvironment? Environment = null
)
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public JobRuntimeTargetInput? RuntimeTarget { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? ExpectedTargetPlanDigest { get; init; }
    /// <summary>Optional invocation-only subset of the complete resolved target set.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<Guid>? SelectedTargetAgentIds { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<JobProviderInput>? ProviderInputs { get; init; }
}
