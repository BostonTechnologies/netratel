namespace NetRatel.Shared.Contracts.RemoteSupport;

public sealed record RemoteSupportSessionKey(int TenantId, Guid AgentId, Guid RemoteSupportSessionId);

public sealed record RemoteSupportOperatorBinding(string OperatorId);

public sealed record RemoteSupportTargetDescriptor(
    string Kind,
    int? WindowsSessionId = null,
    string? UserSidHash = null,
    ulong? InventorySequence = null);

public sealed record RemoteSupportSessionSnapshot(
    int ContractVersion,
    RemoteSupportSessionKey Session,
    Guid OpenRequestId,
    RemoteSupportOperatorBinding InitiatingOperator,
    RemoteSupportTargetDescriptor Target,
    IReadOnlyList<string> GrantedCapabilities,
    string State,
    long LifecycleRevision,
    DateTimeOffset CreatedAtUtc,
    DateTimeOffset UpdatedAtUtc,
    DateTimeOffset? ExpiresAtUtc = null,
    string? TerminalReasonCode = null);

public sealed record RemoteSupportAuditEvent(
    int ContractVersion,
    RemoteSupportSessionKey Session,
    long AuditSequence,
    Guid EventId,
    string EventType,
    string ActorKind,
    string ActorId,
    Guid? RequestId,
    string Outcome,
    string? FailureCode,
    DateTimeOffset OccurredAtUtc);
