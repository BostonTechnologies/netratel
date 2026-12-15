using System.Security.Cryptography;
using System.Text.Json;
using NetRatel.Shared.Contracts.Flows;

namespace NetRatel.Application.Flows;

public static class FlowContractValidation
{
    public static bool ValidEnvelope(FlowEventEnvelope? input)
    {
        if (input is null || input.TenantId <= 0 || input.EventId == Guid.Empty || input.OccurrenceId == Guid.Empty ||
            input.FlowVersionId == Guid.Empty || input.OccurredAtUtc == default || !ValidAuthority(input.Authority)) return false;
        if (input.ExecutionEvent is { } execution)
            return input.Data is null && execution.EventId == input.EventId && execution.TenantId == input.TenantId && execution.OccurrenceId == input.OccurrenceId &&
                execution.OccurredAtUtc == input.OccurredAtUtc && FlowExecutionEventValidator.Validate(execution).Valid &&
                input.SourceDeliveryId is { } delivery && delivery != Guid.Empty &&
                input.SourceAdmissionKey is { } admissionKey && admissionKey != Guid.Empty &&
                input.SourceEventIds is { Count: > 0 and <= FlowExecutionEventLimits.MaximumReferences } ids &&
                ids.Contains(execution.EventId) && ids.All(id => id != Guid.Empty) && ids.Distinct().Count() == ids.Count &&
                JsonSerializer.SerializeToUtf8Bytes(input).Length <= FlowGraphV2Limits.MaximumEventBytes;
        return input.SourceAdmissionKey is null && input.SourceDeliveryId is null && input.SourceEventIds is null && !input.SourceEventIdsTruncated && FlowPureEvaluation.ValidEventData(input.Data) &&
            (input.Data!.Presentation is null || input.Data.Presentation.TenantId == input.TenantId && input.Data.Presentation.OccurrenceId == input.OccurrenceId) &&
            JsonSerializer.SerializeToUtf8Bytes(input).Length <= FlowLimits.MaximumEventBytes;
    }
    public static bool ValidAuthority(FlowExecutionAuthorityDto? authority) => authority is not null &&
        FlowGraphValidator.IsBoundedText(authority.PrincipalId, 256) && (authority.IntegrationCredentialId is null || FlowGraphValidator.IsBoundedText(authority.IntegrationCredentialId, 256));
    private static bool AuthoredBindingMatches(FlowIncidentActionRequest action, FlowIncidentActionDraft draft)
    {
        if (action.AuthoredReport is null || action.PresentationPayload is not
            { ContractVersion: AutomationTrace.Contracts.AuthoredIncidentContract.Version,
              Context: { AlertSource: { } source, Definition: { } definition } context,
              Target: { CategoryIds: not null } target } || draft.Event.ExecutionEvent is not null ||
            draft.Event.Data is not { } data) return false;
        var expectedClient = data.Sensor is null && data.OfflineSummary is null && data.AgentId != Guid.Empty
            ? data.AgentId.ToString("D") : null;
        return source.OccurrenceId == draft.Event.OccurrenceId.ToString("D") && source.ClientId == expectedClient &&
            context.SourceKind == (data.Sensor is null ? "monitoring" : "sensor") &&
            definition.Id == (data.Sensor?.Origin.SensorId ?? data.RuleId).ToString("D") &&
            target.OrganizationId == action.Target.OrganizationId && target.CustomerId == action.Target.CustomerId &&
            target.AssignedToId == action.Target.AssignedToId && target.Priority == action.Fields.Priority &&
            target.CategoryIds.Order(StringComparer.Ordinal).SequenceEqual(
                action.Target.CategoryIds.Select(id => id.ToString("D")).Order(StringComparer.Ordinal), StringComparer.Ordinal);
    }

    public static bool ValidPrepared(FlowIncidentActionRequest? action, FlowIncidentActionDraft draft) => draft.Kind == FlowActionKind.RatelDeskIncident && action is not null &&
        action.TenantId == draft.TenantId && action.RunId == draft.RunId && action.ActionNodeId == draft.ActionNodeId && action.ConnectorId == draft.ConnectorId &&
        action.ConnectorRevision == draft.ConnectorRevision && action.ConnectorRevision > 0 && action.SourceInstanceId == draft.SourceInstanceId &&
        action.IdempotencyKey == draft.IdempotencyKey && JsonSerializer.Serialize(action.Event) == JsonSerializer.Serialize(draft.Event) &&
        action.Fields is not null && FlowGraphValidator.IsBoundedText(action.Fields.Title, FlowLimits.MaximumTitleLength) &&
        FlowGraphValidator.IsBoundedText(action.Fields.Description, FlowLimits.MaximumDescriptionLength, multiline: true) && action.Fields.Priority is >= 0 and <= 3 &&
        (draft.Fields.Priority is null || action.Fields.Priority == draft.Fields.Priority) && action.Target is not null &&
        FlowGraphValidator.IsBoundedText(action.Target.OrganizationId, 256) && FlowGraphValidator.IsBoundedText(action.Target.CustomerId, 256) &&
        (action.Target.AssignedToId is null || FlowGraphValidator.IsBoundedText(action.Target.AssignedToId, 256)) && action.Target.CategoryIds is not null &&
        action.Target.CategoryIds.Count <= 16 && action.Target.CategoryIds.All(id => id != Guid.Empty) && action.Target.CategoryIds.Distinct().Count() == action.Target.CategoryIds.Count &&
        action.AssignedSupportGroupId == draft.SupportGroup?.Id &&
        (draft.IncidentPresentation?.Mode == AutomationTrace.Contracts.AuthoredIncidentContract.Mode
            ? AuthoredBindingMatches(action, draft)
            : action.AuthoredReport is null) &&
        (draft.IncidentPresentation is null && draft.SupportGroup is null ? action.PresentationPayload is null : action.PresentationPayload is { } presentation &&
            (draft.IncidentPresentation is null ? presentation.Presentation.Mode == "standard" : presentation.Presentation == draft.IncidentPresentation) && presentation.Context.FlowRunId == draft.RunId.ToString("D") &&
            presentation.Context.ActionId == draft.ActionNodeId.ToString("D") &&
            JsonSerializer.Serialize(presentation.Context.Origin) == JsonSerializer.Serialize(draft.Event.ExecutionEvent?.OriginContext)) &&
        action.SemanticFingerprint == Fingerprint(action) && JsonSerializer.SerializeToUtf8Bytes(action).Length <=
            (draft.IncidentPresentation is not null || draft.SupportGroup is not null ? FlowGraphV2Limits.MaximumPresentationActionBytes :
                draft.Event.ExecutionEvent is null ? FlowLimits.MaximumActionBytes : FlowGraphV2Limits.MaximumActionBytes);

    public static string Fingerprint(FlowIncidentActionRequest action) => Hash(JsonSerializer.SerializeToUtf8Bytes(action with { SemanticFingerprint = "" }));
    public static string Hash(ReadOnlySpan<byte> bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));
}
