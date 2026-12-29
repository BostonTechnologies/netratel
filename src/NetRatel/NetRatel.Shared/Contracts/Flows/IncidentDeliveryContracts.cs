using NetRatel.Shared.Contracts.RatelDesk;

namespace NetRatel.Shared.Contracts.Flows;

public enum IncidentDeliveryFilter { Outstanding, AutomaticRetry, Recovered, Discarded, All, Uncertain, Pending }
public enum IncidentDeliveryDecision { Retry = 1, Discard = 2, DiscardAndClear = 3, LateFirstDelivery = 4 }
public enum IncidentDeliveryResolution { Queued = 1, Processing = 2, RetryFailed = 3, Recovered = 4, Discarded = 5, Cleared = 6 }

public sealed record IncidentDeliveryCountsDto(long Outstanding, long AffectedConnectors, long AutomaticRetry);
public sealed record IncidentDeliveryHealthDto(long Outstanding, long AutomaticRetry, long Uncertain, long PendingActions,
    DateTimeOffset? OldestPendingAtUtc, DateTimeOffset? LastDeliveryAtUtc, DateTimeOffset? LastVerifiedReceiptAtUtc,
    DateTimeOffset? LastConnectorVerificationAtUtc, int BlockedMonitoringRoutes, IReadOnlyList<MonitoringIncidentRouteIssueDto> BlockedRoutes);
public sealed record MonitoringIncidentRouteIssueDto(Guid RuleId, string RuleName, Guid? FlowId, Guid? EffectiveVersionId,
    int? EffectiveVersionNumber, Guid? ConnectorId, string Code)
{
    public Guid? ActiveVersionId { get; init; }
    public int? ActiveVersionNumber { get; init; }
    public string? FlowName { get; init; }
    public string? ConnectorName { get; init; }
    public long? PinnedConnectorRevision { get; init; }
    public long? CurrentConnectorRevision { get; init; }
    public string? ConnectorReadiness { get; init; }
}
public sealed record MonitoringIncidentRouteHealthDto(int BlockedCount, IReadOnlyList<MonitoringIncidentRouteIssueDto> BlockedRoutes);
public sealed record IncidentConnectorImpactDto(Guid ConnectorId, long ConnectorRevision,
    IReadOnlyList<IncidentConnectorFlowDependencyDto> Flows, IReadOnlyList<IncidentConnectorSourceDependencyDto> MonitoringRules,
    IReadOnlyList<IncidentConnectorSourceDependencyDto> SensorConditions, long? PendingActions, long? UncertainActions);
public sealed record IncidentConnectorFlowDependencyDto(Guid FlowId, Guid VersionId, int Version, bool Active,
    bool ExecutionEvent, IReadOnlyList<Guid> IncidentActionIds, IReadOnlyList<Guid> ActionGroupIds);
public sealed record IncidentConnectorSourceDependencyDto(Guid Id, Guid? ConditionId, string Name, Guid VersionId);
public sealed record IncidentDeliveryId(Guid RunId, Guid ActionId);
public sealed record IncidentDeliveryConnectorPin(Guid Id, long Revision);
public sealed record IncidentDeliveryBinding(IncidentDeliveryConnectorPin Connector, string? Name,
    string? OrganizationId, string? CustomerId, RatelDeskSupportGroup? SupportGroup);

public sealed record IncidentDeliveryRowDto(IncidentDeliveryId Id, Guid FlowId, string FlowName, Guid FlowVersionId,
    int FlowVersion, Guid? CurrentPublishedVersionId, int CurrentPublishedVersion, long DraftRevision,
    Guid EventId, Guid OccurrenceId, Guid? RuleId, Guid? AgentId, string? ClientName, string? SourceName,
    FlowExecutionSourceKind? SourceKind, string? ExecutionId, Guid ConnectorId, long PinnedRevision,
    string? ConnectorName, long? CurrentRevision, string CurrentReadiness, DateTimeOffset? VerifiedAtUtc,
    RatelDeskSupportGroup? SupportGroup, FlowActionStatus DeliveryStatus, string FailureCode, string Diagnostic,
    int AttemptCount, DateTimeOffset? LastAttemptUtc, DateTimeOffset CreatedAtUtc, bool DeliveryUncertain,
    IncidentDeliveryResolution? Resolution, string? ResolutionCode, FlowActionReceiptDto? Receipt)
{
    public string? TerminalParentReason { get; init; }
}

public sealed record IncidentDeliveryQuery(IncidentDeliveryFilter? Filter = null, string? Search = null,
    Guid? ConnectorId = null, int? Page = null, int? PageSize = null, bool? OldestFirst = null);

public sealed record IncidentDeliveryPageDto(IReadOnlyList<IncidentDeliveryRowDto> Items, long Total, int Page, int PageSize,
    bool CanResolve, bool CanClear);

public sealed record IncidentDeliveryAuditDto(Guid OperationId, IncidentDeliveryDecision Decision, IncidentDeliveryResolution Resolution,
    string Actor, string Reason, DateTimeOffset RequestedAtUtc, DateTimeOffset? FinishedAtUtc,
    IncidentDeliveryConnectorPin? Binding, int PostAttempts, string Code);

public sealed record IncidentDeliveryDetailsDto(IncidentDeliveryRowDto Delivery, IReadOnlyList<IncidentDeliveryAuditDto> Audit);

public sealed record IncidentDeliverySelection(IncidentDeliveryId Id, IncidentDeliveryConnectorPin? CorrectedConnector = null,
    string? PreviewToken = null);

public sealed record IncidentDeliveryResolutionRequest(Guid OperationId, IncidentDeliveryDecision Decision,
    string Reason, IReadOnlyList<IncidentDeliverySelection> Items);

public sealed record IncidentDeliveryItemOutcome(IncidentDeliveryId Id, bool Eligible, string Code, string Diagnostic,
    IncidentDeliveryBinding? Original = null, IncidentDeliveryBinding? Corrected = null, string? PreviewToken = null,
    Guid? OccurrenceId = null, Guid? ActivePublishedVersion = null, IncidentDeliveryResolution? Resolution = null)
{
    public int? AttemptCount { get; init; }
    public DateTimeOffset? ResendUntilUtc { get; init; }
    public bool ReceiptLookupOnly { get; init; }
}

public static class IncidentDeliveryLimits
{
    public const int MaximumBatch = 20;
    public const int MaximumReasonLength = 256;
    public const int MaximumSearchLength = 160;
    public const int MaximumPage = 5_000;
    public const string PageGuidance = "Use a zero-based page from 0 through 5000.";
    public const string PageSizeGuidance = "Use a pageSize of 20, 50 or 100. The default is 20.";
}
