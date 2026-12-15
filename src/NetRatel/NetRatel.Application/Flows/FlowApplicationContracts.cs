using System.Text.Json;
using System.Text.Json.Serialization;
using NetRatel.Shared.Contracts.Flows;
using NetRatel.Shared.Contracts.RatelDesk;

namespace NetRatel.Application.Flows;

/// <summary>Current tenant-paired identity is rechecked; never replace this with a service/global-admin principal.</summary>
public sealed record FlowExecutionAuthorityDto(string PrincipalId, string? IntegrationCredentialId = null);
public sealed record FlowEventEnvelope(int TenantId, Guid EventId, Guid OccurrenceId, Guid FlowVersionId,
    DateTimeOffset OccurredAtUtc, [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] FlowEventDataDto? Data, FlowExecutionAuthorityDto Authority)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public FlowExecutionEventDto? ExecutionEvent { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Guid? SourceDeliveryId { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Guid? SourceAdmissionKey { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<Guid>? SourceEventIds { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool SourceEventIdsTruncated { get; init; }
}
public enum FlowIngressDisposition { Enqueued, Duplicate, Conflict, Disabled, Invalid, CapacityExceeded }
public sealed record FlowIngressResult(FlowIngressDisposition Disposition, Guid? RunId = null, string? Code = null);
public interface IFlowEventIngress
{
    Task<FlowIngressResult> EnqueueAsync(FlowEventEnvelope input, CancellationToken cancellationToken = default);
    Task<FlowRunSummaryDto?> GetOutcomeAsync(int tenantId, Guid runId, CancellationToken cancellationToken = default);
    Task<FlowRunSummaryDto?> FindOutcomeAsync(int tenantId, Guid eventId, Guid flowVersionId, CancellationToken cancellationToken = default);
}

public sealed record FlowDispatchDecision(bool Allowed, string Code);
/// <summary>#143 supplies the current occurrence/evidence/bypass/authorization gate before unstarted effects.</summary>
public interface IFlowDispatchGuard
{
    Task<FlowDispatchDecision> CanDispatchAsync(FlowEventEnvelope input, CancellationToken cancellationToken = default);
}
public interface IFlowExecutionAuthorityVerifier
{
    Task<bool> AuthorizeAsync(int tenantId, FlowExecutionAuthorityDto authority, CancellationToken cancellationToken = default);
}

public sealed record FlowIncidentActionDraft(int TenantId, Guid RunId, Guid ActionNodeId, Guid ConnectorId, long ConnectorRevision,
    Guid SourceInstanceId, string IdempotencyKey, FlowEventEnvelope Event, FlowIncidentFieldsDto Fields)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public AutomationTrace.Contracts.IncidentPresentationReference? IncidentPresentation { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public RatelDeskSupportGroup? SupportGroup { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public FlowActionKind Kind { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public FlowAiSettingsDto? AiSettings { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DateTimeOffset? AiDeadlineAtUtc { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyDictionary<string, JsonElement>? InvestigationInputs { get; init; }
}
public sealed record FlowIncidentTargetDto(string OrganizationId, string CustomerId, string? AssignedToId, IReadOnlyList<Guid> CategoryIds);
/// <summary>Preparation resolves and pins connector mapping before this exact semantic request is persisted and sent.</summary>
public sealed record FlowIncidentActionRequest(int TenantId, Guid RunId, Guid ActionNodeId, Guid ConnectorId,
    long ConnectorRevision, Guid SourceInstanceId, string IdempotencyKey, FlowEventEnvelope Event,
    FlowIncidentFieldsDto Fields, FlowIncidentTargetDto Target, bool SupportsSafeReplay, string SemanticFingerprint)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public AutomationTrace.Contracts.AutomationIncidentCreate? PresentationPayload { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public AutomationTrace.Contracts.AuthoredIncidentReport? AuthoredReport { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? AssignedSupportGroupId { get; init; }
}
public enum FlowIncidentPreparationStatus { Ready, Unavailable, Denied, Invalid }
public sealed record FlowIncidentPreparationResult(FlowIncidentPreparationStatus Status, FlowIncidentActionRequest? Action = null, string? Code = null);
public enum FlowIncidentActionResultKind { Succeeded, Failed, RetryableSafe, DeliveryUnknown, Unavailable, Waiting }
public sealed record FlowIncidentActionResult(FlowIncidentActionResultKind Kind, string Code,
    FlowActionReceiptDto? Receipt = null, TimeSpan? RetryAfter = null)
{
    public FlowAiResultDto? AiResult { get; init; }
}
public interface IFlowIncidentActionDispatcher
{
    Task<FlowIncidentPreparationResult> PrepareAsync(FlowIncidentActionDraft draft, CancellationToken cancellationToken = default);
    Task<FlowIncidentActionResult> DispatchAsync(FlowIncidentActionRequest action, CancellationToken cancellationToken = default);
}
/// <summary>The durable draft pins the notification content and connector revision. Only proven nonacceptance is safe to retry.</summary>
public interface IFlowNotificationActionDispatcher
{
    Task<FlowIncidentActionResult> DispatchAsync(FlowIncidentActionDraft draft, CancellationToken cancellationToken = default);
}
public interface IFlowConnectorCatalog
{
    Task<FlowConnectorReferenceDto?> GetAsync(int tenantId, Guid connectorId, FlowExecutionAuthorityDto authority, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<FlowConnectorReferenceDto>> ListAsync(int tenantId, FlowExecutionAuthorityDto authority, CancellationToken cancellationToken = default);
}

public enum FlowWriteDisposition { Stored, NotFound, Conflict, Invalid, CapacityExceeded, ConnectorDenied }
public sealed record FlowDefinitionWriteResult(FlowWriteDisposition Disposition, FlowDefinitionDto? Definition = null, string? Code = null)
{
    public FlowValidationIssueDto? Issue { get; init; }
}
public sealed record FlowPublishResult(FlowWriteDisposition Disposition, FlowVersionDto? Version = null, string? Code = null)
{
    public FlowValidationIssueDto? Issue { get; init; }
}
public interface IFlowDefinitionService
{
    Task<FlowPageDto> QueryAsync(int tenantId, FlowQueryDto query, CancellationToken cancellationToken = default);
    Task<FlowSummaryDto?> GetMetadataAsync(int tenantId, Guid flowId, CancellationToken cancellationToken = default);
    Task<FlowDeleteResultDto> DeleteAsync(int tenantId, Guid flowId, FlowDeleteRequest request, string actorId, CancellationToken cancellationToken = default, string? correlationId = null);
    Task<IReadOnlyList<FlowDefinitionDto>> ListAsync(int tenantId, CancellationToken cancellationToken = default);
    Task<FlowDefinitionDto?> GetAsync(int tenantId, Guid flowId, CancellationToken cancellationToken = default);
    Task<FlowDefinitionWriteResult> CreateAsync(int tenantId, FlowCreateRequest request, string actorId, CancellationToken cancellationToken = default);
    Task<FlowDefinitionWriteResult> SaveDraftAsync(int tenantId, Guid flowId, FlowSaveDraftRequest request, string actorId, CancellationToken cancellationToken = default);
    Task<FlowDefinitionWriteResult> CloneAsync(int tenantId, Guid flowId, FlowCloneRequest request, string actorId, CancellationToken cancellationToken = default);
    Task<FlowDefinitionWriteResult> SetEnabledAsync(int tenantId, Guid flowId, FlowEnabledRequest request, string actorId, CancellationToken cancellationToken = default);
    Task<FlowPublishResult> PublishAsync(int tenantId, Guid flowId, FlowPublishRequest request, FlowExecutionAuthorityDto authority, CancellationToken cancellationToken = default);
    Task<FlowValidationResultDto> ValidateRoutesAsync(int tenantId, Guid flowId, FlowDraftRouteValidationRequest request,
        FlowExecutionAuthorityDto authority, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<FlowVersionDto>> GetVersionsAsync(int tenantId, Guid flowId, CancellationToken cancellationToken = default);
    Task<FlowVersionDto?> GetVersionAsync(int tenantId, Guid versionId, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<FlowRunSummaryDto>> GetRunsAsync(int tenantId, Guid flowId, CancellationToken cancellationToken = default);
    Task<FlowRunDetailDto?> GetRunAsync(int tenantId, Guid flowId, Guid runId, CancellationToken cancellationToken = default);
    Task<FlowRunDetailDto?> GetRunByIdAsync(int tenantId, Guid runId, CancellationToken cancellationToken = default);
}

public sealed record FlowRunLease(Guid RunId, Guid Token, Guid WorkerId, long Fence, DateTimeOffset ExpiresAtUtc,
    Guid SourceInstanceId, FlowVersionDto Version, FlowEventEnvelope Event, int Attempts)
{
    public FlowContinuationDto? Continuation { get; init; }
    public DateTimeOffset CreatedAtUtc { get; init; }
}
public sealed record FlowContinuationDto(Guid ResumeNodeId, FlowIncidentFieldsDto? Fields, FlowAiResultDto? AiResult = null)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public FlowNodeCheckpointDto? Node { get; init; }
}
public sealed record FlowRuntimeResult(FlowRunStatus Status, string Code)
{
    public FlowContinuationDto? Continuation { get; init; }
}
public interface IFlowRuntimeAdapter
{
    Task<FlowRuntimeResult> ExecuteAsync(FlowRunLease lease,
        Func<FlowIncidentActionDraft, CancellationToken, Task<FlowIncidentActionResult>> executeAction,
        CancellationToken cancellationToken = default);
}
