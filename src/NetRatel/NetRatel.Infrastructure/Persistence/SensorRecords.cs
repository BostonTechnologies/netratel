using NetRatel.Shared.Contracts.Sensors;

namespace NetRatel.Infrastructure.Persistence;

public sealed class SensorDefinitionRecord
{
    public int TenantId { get; set; }
    public Guid SensorId { get; set; }
    public long Revision { get; set; }
    public int SchemaVersion { get; set; }
    public SensorKind Kind { get; set; }
    public SensorSourceKind SourceKind { get; set; }
    public Guid? AgentId { get; set; }
    public string Name { get; set; } = "";
    public string TargetLabel { get; set; } = "";
    public string[] Tags { get; set; } = [];
    public bool Enabled { get; set; }
    public string SettingsJson { get; set; } = "";
    public string PrincipalId { get; set; } = "";
    public string? IntegrationCredentialId { get; set; }
    public string? FlowPrincipalId { get; set; }
    public string? FlowCredentialId { get; set; }
    public string? DelegatedPolicyJson { get; set; }
    public DateTimeOffset CreatedAtUtc { get; set; }
    public DateTimeOffset UpdatedAtUtc { get; set; }
    public DateTimeOffset? RetiredAtUtc { get; set; }
    public DateTimeOffset? NextSlotUtc { get; set; }
    public DateTimeOffset? ManualRequestedAtUtc { get; set; }
    public DateTimeOffset? LastManualAtUtc { get; set; }
}

public sealed class SensorTargetPolicyRecord
{
    public int TenantId { get; set; }
    public Guid PolicyId { get; set; }
    public long Revision { get; set; }
    public SensorSourceKind SourceKind { get; set; }
    public Guid? AgentId { get; set; }
    public SensorProtocol Protocol { get; set; }
    public string Host { get; set; } = "";
    public int Port { get; set; }
    public string ApprovalJson { get; set; } = "";
}

public sealed class SensorPollRecord
{
    public int TenantId { get; set; }
    public Guid SensorId { get; set; }
    public Guid PollId { get; set; }
    public long Ordinal { get; set; }
    public long DefinitionRevision { get; set; }
    public SensorSourceKind SourceKind { get; set; }
    public Guid? AgentId { get; set; }
    public SensorTrigger Trigger { get; set; }
    public string TargetLabel { get; set; } = "";
    public DateTimeOffset SlotUtc { get; set; }
    public DateTimeOffset AdmittedAtUtc { get; set; }
    public DateTimeOffset DeadlineUtc { get; set; }
    public Guid LeaseId { get; set; }
    public long? ClientConnectionEpoch { get; set; }
    public Guid? ClientConnectionId { get; set; }
    public Guid? ClientPolicyId { get; set; }
    public long? ClientPolicyRevision { get; set; }
    public DateTimeOffset? CompletedAtUtc { get; set; }
    public DateTimeOffset? ObservedAtUtc { get; set; }
    public SensorOutcome? Outcome { get; set; }
    public double? TotalMilliseconds { get; set; }
    public string? ResultJson { get; set; }
}

public sealed class SensorLatestRecord
{
    public int TenantId { get; set; }
    public Guid SensorId { get; set; }
    public Guid PollId { get; set; }
    public long DefinitionRevision { get; set; }
    public DateTimeOffset ReceivedAtUtc { get; set; }
    public DateTimeOffset FreshUntilUtc { get; set; }
    public SensorOutcome Outcome { get; set; }
    public SensorOutcome? LastKnownOutcome { get; set; }
    public DateTimeOffset? LastKnownAtUtc { get; set; }
    public string ResultJson { get; set; } = "";
}

public sealed class SensorScheduleGapRecord
{
    public Guid GapId { get; set; }
    public int TenantId { get; set; }
    public Guid SensorId { get; set; }
    public long Revision { get; set; }
    public DateTimeOffset FirstSlotUtc { get; set; }
    public DateTimeOffset LastSlotUtc { get; set; }
    public int IntervalSeconds { get; set; }
}

public sealed class SensorClientCapabilityRecord
{
    public int TenantId { get; set; }
    public Guid AgentId { get; set; }
    public long ConnectionEpoch { get; set; }
    public Guid ConnectionId { get; set; }
    public long SupportedKinds { get; set; }
    public string ClientVersion { get; set; } = "";
    public DateTimeOffset AdvertisedAtUtc { get; set; }
}

public sealed class SensorClientTestRecord
{
    public Guid TestId { get; set; }
    public int TenantId { get; set; }
    public Guid AgentId { get; set; }
    public SensorKind Kind { get; set; }
    public string ProtectedInput { get; set; } = "";
    public DateTimeOffset ExpiresAtUtc { get; set; }
    public Guid? LeaseId { get; set; }
    public Guid? ConnectionId { get; set; }
    public long? ConnectionEpoch { get; set; }
    public Guid? PolicyId { get; set; }
    public long? PolicyRevision { get; set; }
    public string? ResultJson { get; set; }
}

public sealed class SensorAuditRecord
{
    public Guid AuditId { get; set; }
    public int TenantId { get; set; }
    public Guid ResourceId { get; set; }
    public long Revision { get; set; }
    public string Operation { get; set; } = "";
    public string PrincipalId { get; set; } = "";
    public DateTimeOffset OccurredAtUtc { get; set; }
    public bool? Enabled { get; set; }
}
