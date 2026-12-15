using System.Collections.Immutable;
using System.Text.Json.Serialization;
using NetRatel.Shared.Contracts.Services;
using NetRatel.Shared.Contracts.Flows;

namespace NetRatel.Shared.Contracts.Monitoring;

/// <summary>HTTP configuration view; operator identities are attributed by the server on writes.</summary>
public sealed record MonitoringConfigurationDto(int TenantId, ulong Revision,
    ImmutableArray<MonitoringRuleDto> Rules, ImmutableArray<MonitoringGroupDto> Groups,
    ImmutableArray<MonitoringBypassDto> Bypasses, DateTimeOffset GeneratedAtUtc, bool WatchPolicyUpdatePending = false);

public sealed record MonitoringPermissionsDto(int TenantId, bool CanRead, bool CanManage,
    bool CanAcknowledge, bool CanClear, bool CanBypass, bool CanTargetAll)
{
    public bool? CanReadAlerts { get; init; }
    public bool? CanReadAlertHistory { get; init; }
    public bool? CanReadMetrics { get; init; }
}

public sealed record MonitoringRuleWriteDto(MonitoringRuleDto Rule, ulong ExpectedConfigurationRevision,
    string Reason, MonitoringConditionResetPolicy? ResetPolicy = null)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool ChangeFlowBinding { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool UseCurrentExecutionAuthority { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Guid? ExpectedActiveFlowVersionId { get; init; }
}

public sealed record MonitoringGroupWriteDto(MonitoringGroupDto Group, ulong ExpectedConfigurationRevision, string Reason);

/// <summary>The route supplies the bypass ID; the server supplies the operator and start time.</summary>
public sealed record MonitoringBypassWriteDto(ulong ExpectedConfigurationRevision, string Reason,
    Guid? RuleId = null, Guid? AgentId = null, string? ResourceKey = null,
    DateTimeOffset? ExpiresAtUtc = null, Guid? GroupId = null);

public sealed record MonitoringDeleteDto(ulong ExpectedConfigurationRevision, string Reason);

/// <summary>Occurrence/operator/configuration fences are independent of telemetry. ExpectedStateRevision is retained for wire compatibility; no command accepts an operator from the body.</summary>
public sealed record MonitoringOperatorActionDto(Guid OccurrenceId, string Reason, ulong? ExpectedStateRevision = null,
    ulong? ExpectedConfigurationRevision = null, ulong? ExpectedOperatorRevision = null);

public sealed record MonitoringTargetPreviewRequest(MonitoringTargetSelectionDto Targets, MonitoringConditionDto? Condition = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] TimeSpan? FreshnessBudget = null);
public enum MonitoringTargetSupport { Unknown, Supported, Unsupported }
public sealed record MonitoringTargetPreviewEntryDto(Guid AgentId, string? DisplayName,
    MonitoringTargetSupport Support, string Code, DateTimeOffset? EvidenceAtUtc = null, MonitoringClientIdentityDto? Identity = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] ImmutableArray<MonitoringDiskPreviewDto> Disks = default,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool DiskInventoryTruncated = false);
public sealed record MonitoringTargetPreviewDto(ImmutableArray<Guid> AgentIds, ulong ConfigurationRevision,
    ImmutableArray<MonitoringTargetPreviewEntryDto> Details = default, int Total = 0, bool DetailsTruncated = false, [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] ImmutableArray<MonitoringClientIdentityDto> ClientIdentities = default);

public sealed record MonitoringTenantDto(int TenantId, string Name);
public sealed record MonitoringPublishedFlowDto(Guid PublishedFlowVersionId, string Name, int Version)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public Guid FlowId { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public FlowValidationIssueDto? SensorIssue { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public FlowValidationIssueDto? InfrastructureIssue { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? ActiveVersion { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool Disabled { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool FiltersSensors { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool FiltersInfrastructure { get; init; }
}
public enum MonitoringFlowBindingPolicy { DisplayOnly, FollowActive, Pinned }
public sealed record MonitoringFlowBindingDto(Guid RuleId, ulong RuleRevision, ulong ConfigurationRevision,
    MonitoringFlowBindingPolicy Policy, Guid? FlowId, MonitoringPublishedFlowDto? EffectiveVersion,
    MonitoringPublishedFlowDto? ActiveVersion, string? ExecutionPrincipalId, string? ExecutionCredentialId,
    string Code, bool CanFollowActive);
public sealed record MonitoringFollowActiveRequest(ulong ExpectedRuleRevision, ulong ExpectedConfigurationRevision,
    Guid ExpectedPinnedVersionId, Guid ExpectedActiveVersionId, string Reason);
public sealed record MonitoringClientDto(Guid AgentId, string? DisplayName, ClientServicePlatform? Platform,
    MonitoringTargetSupport ServicesSupport, string Code, MonitoringClientIdentityDto? Identity = null);
public sealed record MonitoringClientPageDto(ImmutableArray<MonitoringClientDto> Items, string? NextCursor, int Total);

public sealed record MonitoringSeriesPageDto(ImmutableArray<MonitoringSeriesState> Items, string? NextCursor,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] ImmutableArray<MonitoringClientIdentityDto> ClientIdentities = default, [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] long? MatchingCount = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool ClientIdentitiesTruncated = false)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public ImmutableArray<MonitoringOccurrenceCapabilities> OccurrenceCapabilities { get; init; }
}

public sealed record MonitoringOccurrenceCapabilities(Guid OccurrenceId, bool CanAcknowledge, bool CanClear, bool CanReadMetrics);
public sealed record MonitoringEventPageDto(ImmutableArray<MonitoringEventIntent> Items, string? NextCursor,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] ImmutableArray<MonitoringClientIdentityDto> ClientIdentities = default, [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] ImmutableArray<MonitoringHistoryAuditDto> Audits = default, [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] long? MatchingCount = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool ClientIdentitiesTruncated = false);

public sealed record MonitoringHistoryAuditDto(Guid AuditId, string Action, Guid EntityId, string EntityKind,
    string? EntityName, Guid OperatorId, string? OperatorDisplayName, string Reason, DateTimeOffset AtUtc);

/// <summary>Aggregate counts across the authorized tenant, independently of a paged series view.</summary>
public sealed record MonitoringSummaryDto(int TenantId, long SeriesCount, long ActiveOccurrences,
    long PendingSeries, long UnknownSeries, long AcknowledgedOccurrences, long SuppressedOccurrences,
    DateTimeOffset GeneratedAtUtc, long FiringOccurrences = 0,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] long OfflineClients = 0);
