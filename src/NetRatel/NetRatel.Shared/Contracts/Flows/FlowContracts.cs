using System.Text.Json.Serialization;
using NetRatel.Shared.Contracts.Monitoring;
using NetRatel.Shared.Contracts.Netclaw;
using NetRatel.Shared.Contracts.RatelDesk;

namespace NetRatel.Shared.Contracts.Flows;

public enum FlowNodeKind { AlertRaised = 1, Condition = 2, MapIncident = 3, CreateIncident = 4, ActionGroup = 5, InvestigateWithAi = 6, ExecutionEvent = 7, RunLibraryScript = 8, RunJob = 9, RerunOriginalExecution = 10, Finish = 11 }
public enum FlowActionKind { RatelDeskIncident = 0, Discord = 1, Slack = 2, NetclawInvestigation = 3 }
public enum FlowValueField
{
    NumericValue = 1, Severity = 2, Metric = 3, Resource = 4, RuleName = 5, ClientName = 6, ServiceState = 7,
    Source = 8, SensorType = 9, SensorCondition = 10, SensorLocation = 11, SensorStatus = 12, SensorFailure = 13, SensorLatency = 14
}
public enum FlowComparison { Equal = 1, NotEqual = 2, GreaterThan = 3, GreaterThanOrEqual = 4, LessThan = 5, LessThanOrEqual = 6 }
public enum FlowRunStatus { Queued = 1, Running = 2, RetryWaiting = 3, Succeeded = 4, Skipped = 5, Failed = 6, DeliveryUnknown = 7, PartiallySucceeded = 8, WaitingForAi = 9, AwaitingApproval = 10, WaitingForExecution = 11 }
public enum FlowActionStatus { Pending = 1, Dispatching = 2, RetryWaiting = 3, Succeeded = 4, Failed = 5, DeliveryUnknown = 6, WaitingForAi = 7, AwaitingApproval = 8 }

public enum FlowAiFailureBehavior { ContinueWithAlert = 0, StopFlow = 1 }
public enum FlowAiResultStatus { Queued = 0, Processing = 1, AwaitingApproval = 2, Completed = 3, Failed = 4, Timeout = 5, Cancelled = 6, DeliveryUnknown = 7, Unsupported = 8 }
public sealed record FlowAiSettingsDto(int DeadlineMinutes = 15, FlowAiFailureBehavior FailureBehavior = FlowAiFailureBehavior.ContinueWithAlert)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<AiPromptReference>? OptionalPrompts { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<AiPromptSnapshot>? PinnedPrompts { get; init; }
}
/// <summary>Discovery data stays separate from the original measured alert. Correlation identifies one automated turn.</summary>
public sealed record FlowAiResultDto(int TenantId, Guid FlowRunId, Guid FlowVersionId, Guid ActionNodeId,
    Guid InvestigationId, Guid MessageId, FlowAiResultStatus Status, DateTimeOffset ObservedAtUtc,
    DateTimeOffset? CompletedAtUtc = null, string? Summary = null, string? Evidence = null, string? Recommendations = null);
public sealed record FlowAiOutputDto(FlowEventDataDto Alert, FlowAiResultDto? Investigation);
public sealed record FlowPositionDto(double X, double Y);
public sealed record FlowViewportDto(double Scale = 1, double ScrollX = 0, double ScrollY = 0,
    double NegativeX = 0, double NegativeY = 0, double PositiveX = 0, double PositiveY = 0);
public sealed record FlowConditionDto(FlowValueField Field, FlowComparison Comparison, double? NumericValue = null, string? TextValue = null);
public sealed record FlowIncidentMappingDto(string TitleTemplate, string DescriptionTemplate, int? Priority = null);
public sealed record FlowActionTargetDto(Guid Id, FlowActionKind Kind, Guid? ConnectorId = null, long? ConnectorRevision = null)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public AutomationTrace.Contracts.IncidentPresentationReference? IncidentPresentation { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public RatelDeskSupportGroup? SupportGroup { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Name { get; init; }
}
public sealed record FlowNodeDto(Guid Id, FlowNodeKind Kind, string Name, FlowPositionDto Position,
    FlowConditionDto? Condition = null, FlowIncidentMappingDto? Mapping = null, Guid? ConnectorId = null, long? ConnectorRevision = null)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public AutomationTrace.Contracts.IncidentPresentationReference? IncidentPresentation { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public RatelDeskSupportGroup? SupportGroup { get; init; }
    // Omit this new property for historical graphs: their persisted configuration hash remains valid.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<FlowActionTargetDto>? Actions { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public FlowAiSettingsDto? AiSettings { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public FlowExecutionTriggerSettingsDto? ExecutionTrigger { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public FlowExecutionActionSettingsDto? ExecutionAction { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public FlowRerunSettingsDto? Rerun { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public FlowPredicateDto? Predicate { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyDictionary<string, FlowInputBindingDto>? Inputs { get; init; }
}
public sealed record FlowEdgeDto(Guid SourceNodeId, string SourcePort, Guid TargetNodeId, string TargetPort)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Guid? Id { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public FlowEdgeRouteDto? Route { get; init; }
}
public sealed record FlowGraphDto(int SchemaVersion, IReadOnlyList<FlowNodeDto> Nodes, IReadOnlyList<FlowEdgeDto> Edges, FlowViewportDto Viewport);
public sealed record FlowValidationIssueDto(string Code, Guid? NodeId = null)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Guid? EdgeId { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Guid? ActionId { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? AlertSource { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Report { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ReportRevision { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public long? ExpectedRevision { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public long? CurrentRevision { get; init; }
}
public sealed record FlowValidationResultDto(bool Valid, IReadOnlyList<FlowValidationIssueDto> Issues)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? CorrelationId { get; init; }
}
public sealed record FlowRequestFailureDto(string Code)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public FlowValidationIssueDto? Issue { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? CorrelationId { get; init; }
}

public sealed record FlowEventDataDto(Guid AgentId, Guid RuleId, string RuleName, string ClientName, string Resource,
    string Metric, string Severity, double? NumericValue, string? ServiceState, DateTimeOffset ObservedAtUtc)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public MonitoringOfflineSnapshotDto? OfflineSummary { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public MonitoringPresentationSnapshotDto? Presentation { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public FlowSensorEventDto? Sensor { get; init; }
}
public sealed record FlowSensorEventDto(MonitoringSensorOrigin Origin, NetRatel.Shared.Contracts.Sensors.SensorKind Type,
    string Target, string Condition, string Location, MonitoringSensorEvidence Evidence);
public sealed record FlowIncidentFieldsDto(string Title, string Description, int? Priority = null)
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public AutomationTrace.Contracts.IncidentPresentationSupplement? PresentationSupplement { get; init; }
}
public sealed record FlowDryRunRequest(FlowGraphDto Graph, FlowEventDataDto Input);
public sealed record FlowIncidentDestination(Guid ActionId, Guid ConnectorId, long? ConnectorRevision, RatelDeskSupportGroup? Group)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public AutomationTrace.Contracts.IncidentPresentationReference? IncidentPresentation { get; init; }
}
public sealed record FlowDryRunResultDto(bool Valid, bool Skipped, string Code, FlowIncidentFieldsDto? Incident,
    IReadOnlyList<Guid> VisitedNodeIds, IReadOnlyList<FlowValidationIssueDto> Issues)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public FlowTraceDto? Trace { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<FlowIncidentDestination>? IncidentDestinations { get; init; }
}
public sealed record FlowCreateRequest(string Name, bool UseTemplate = true);
public sealed record FlowSaveDraftRequest(long ExpectedRevision, string Name, FlowGraphDto Graph);
public sealed record FlowDraftRouteValidationRequest(long ExpectedRevision, FlowGraphDto Graph);
public sealed record FlowIncidentSupportGroupRequest(long ExpectedRevision, Guid ActionId, [property: JsonRequired] string? SupportGroupId);
public sealed record FlowIncidentConnectorRequest(long ExpectedRevision, Guid ActionId,
    [property: System.ComponentModel.Description("Stable tenant System Connection ID. Use the same ID to review a legacy binding.")]
    Guid ConnectorId,
    [property: System.ComponentModel.Description("Configuration revision reviewed for this draft edit. Publication stores the stable connection ID.")]
    long ExpectedConnectorRevision);
public sealed record FlowRevisionRequest(long ExpectedRevision);
public sealed record FlowPublishRequest(long ExpectedRevision)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? ExpectedPublishedVersionNumber { get; init; }
}
public sealed record FlowCloneRequest(long ExpectedRevision, string Name);
public sealed record FlowEnabledRequest(long ExpectedRevision, bool Enabled);
public sealed record FlowLegacyIncidentBinding(Guid ActionId, Guid ConnectorId, long Revision);

public sealed record FlowDefinitionDto(Guid Id, int TenantId, string Name, long Revision, bool Enabled,
    FlowGraphDto Draft, Guid? PublishedVersionId, int PublishedVersionNumber, DateTimeOffset UpdatedAtUtc,
    FlowRunSummaryDto? LatestRun = null)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? DraftMatchesPublishedVersion { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<FlowLegacyIncidentBinding>? LegacyIncidentBindings { get; init; }
}
public sealed record FlowVersionDto(Guid Id, Guid FlowId, int TenantId, int VersionNumber, FlowGraphDto Graph,
    string ConfigurationHash, string PublishedBy, DateTimeOffset PublishedAtUtc)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public long? SourceDraftRevision { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? SourceDraftIdentity { get; init; }
    // Only publication responses carry the accepted draft. A reused version keeps its original provenance.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public long? AcceptedDraftRevision { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? AcceptedDraftIdentity { get; init; }
    public DateTimeOffset? FlowDeletedAtUtc { get; init; }
}
public sealed record FlowRunSummaryDto(Guid Id, Guid FlowId, Guid FlowVersionId, Guid EventId, Guid OccurrenceId,
    FlowRunStatus Status, DateTimeOffset CreatedAtUtc, DateTimeOffset? CompletedAtUtc, string? Code = null);
public sealed record FlowActionReceiptDto(string IncidentId, string? TrackingId = null, string? SafeLink = null)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? AcceptedSupportGroupId { get; init; }
}
public sealed record FlowActionRecoveryDto(IncidentDeliveryResolution Status, string Code, int Attempts, FlowActionReceiptDto? Receipt);
public sealed record FlowActionSummaryDto(Guid NodeId, string IdempotencyKey, FlowActionStatus Status, int Attempts,
    long? ConnectorRevision, string? Code, FlowActionReceiptDto? Receipt)
{
    public FlowActionKind Kind { get; init; }
    public string? Name { get; init; }
    public FlowAiResultDto? AiResult { get; init; }
    public FlowAiFailureBehavior? AiFailureBehavior { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public RatelDeskSupportGroup? IntendedSupportGroup { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public FlowActionRecoveryDto? IncidentRecovery { get; init; }
}
public sealed record FlowRunDetailDto(FlowRunSummaryDto Run,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] FlowEventDataDto? Input,
    IReadOnlyList<FlowActionSummaryDto> Actions)
{
    public DateTimeOffset? FlowDeletedAtUtc { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public FlowTraceDto? Trace { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public FlowExecutionEventDto? ExecutionEvent { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<Guid>? SourceEventIds { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool SourceEventIdsTruncated { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? DataUnavailableReason { get; init; }
}
public sealed record FlowConnectorReferenceDto(Guid Id, int TenantId, string Name, bool Enabled, bool CanExecute, string? UnavailableReason = null, long Revision = 0)
{
    public FlowActionKind Kind { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public FlowIncidentReceiverReferenceDto? Receiver { get; init; }
}
public sealed record FlowIncidentReceiverReferenceDto(string Origin, string OrganizationId, DateTimeOffset? LastVerifiedAtUtc)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? OrganizationName { get; init; }
}
public sealed record FlowTenantAccessDto(int TenantId, string TenantName, bool CanEdit, bool CanPublish, bool CanExecute)
{
    public bool CanDelete { get; init; }
}

public static class FlowLimits
{
    public const int SchemaVersion = 1;
    public const int MaximumFlowsPerTenant = 128;
    public const int MaximumVersionsPerFlow = 128;
    public const int MaximumNodes = 8;
    public const int MaximumEdges = 7;
    public const int MaximumNameLength = 128;
    public const int MaximumTemplateLength = 4096;
    public const int MaximumTitleLength = 200;
    public const int MaximumDescriptionLength = 8000;
    public const int MaximumEventTextLength = 512;
    public const int MaximumGraphBytes = 32768;
    public const int MaximumEventBytes = 8192;
    public const int MaximumActionBytes = 24576;
    public const int MaximumRunsPerTenant = 4096;
    public const int MaximumQueuedRunsPerTenant = 256;
    public const int MaximumActionAttempts = 5;
    public const int MaximumActionsPerGroup = 8;
    public const int MaximumHistoryRows = 100;
    public const string OutputPort = "out";
    public const string InputPort = "in";
    public static readonly TimeSpan ExecutionTimeout = TimeSpan.FromSeconds(20);
    public static readonly TimeSpan LeaseDuration = TimeSpan.FromSeconds(60);
    public static readonly TimeSpan MaximumRetryAge = TimeSpan.FromHours(24);
    public static readonly TimeSpan HistoryRetention = TimeSpan.FromDays(90);
}
