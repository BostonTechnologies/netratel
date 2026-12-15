using System.Text;
using NetRatel.Application.Flows;
using NetRatel.Application.RatelDesk;
using NetRatel.Shared.Contracts.Flows;
using NetRatel.Shared.Contracts.RatelDesk;

namespace NetRatel.Infrastructure.RatelDesk;

public static class ReceiverPreparedBinding
{
    public static bool Valid(RatelDeskReceiverPreparationV2 evidence, FlowIncidentActionRequest action,
        FlowIncidentActionDraft draft, DateTimeOffset runCreatedAtUtc, IRatelDeskReceiverFingerprint receiverHash)
    {
        if (evidence is null || evidence.Peer is null || evidence.Capability is null ||
            evidence.Peer.CategoryIds is null || evidence.ExactCreateBodyJson is null ||
            runCreatedAtUtc == default || runCreatedAtUtc.Offset != TimeSpan.Zero ||
            !FlowContractValidation.ValidPrepared(action, draft) || !action.SupportsSafeReplay ||
            evidence.SchemaVersion != 2 || evidence.ConnectorId != action.ConnectorId ||
            evidence.ConnectorRevision != action.ConnectorRevision || evidence.Peer.ConnectorId != action.ConnectorId ||
            evidence.Peer.LocalTenantId != action.TenantId || evidence.Peer.SourceInstanceId != action.SourceInstanceId ||
            evidence.Peer.SourceNamespaceId == Guid.Empty || evidence.Peer.OrganizationId != action.Target.OrganizationId ||
            evidence.Peer.CustomerId != action.Target.CustomerId || evidence.Peer.AssignedToId != action.Target.AssignedToId ||
            !action.Target.CategoryIds.Select(x => x.ToString("D")).Order(StringComparer.Ordinal)
                .SequenceEqual(evidence.Peer.CategoryIds, StringComparer.Ordinal) ||
            !ReceiverWireValidation.ValidCapability(evidence.Capability, evidence.Peer) ||
            evidence.OriginalActionCreatedAtUtc != runCreatedAtUtc ||
            evidence.AutomaticReplayUntilUtc != runCreatedAtUtc.AddSeconds(Math.Min(
                (long)FlowLimits.MaximumRetryAge.TotalSeconds, evidence.Capability.MaximumAutomaticReplaySeconds)) ||
            evidence.EvidenceFingerprint != ReceiverPreparationBuilder.EvidenceHash(evidence)) return false;
        var body = new RatelDeskCreateIncidentDto(action.Fields.Title, action.Fields.Description,
            action.Fields.Priority!.Value, action.Target.CustomerId, action.Target.OrganizationId,
            action.Target.AssignedToId, action.Target.CategoryIds);
        var presentation = action.PresentationPayload;
        var queue = action.AssignedSupportGroupId;
        if (evidence.AssignedSupportGroupId != queue ||
            (queue is null ? evidence.QueueCapability is not null :
                !RatelDeskSupportGroup.ValidId(queue) || !ReceiverWireValidation.ValidQueueCapability(evidence.QueueCapability, evidence.Peer)) ||
            evidence.PresentationContract != presentation?.ContractVersion ||
            presentation is not null && (!ReceiverWireValidation.ValidPresentation(presentation, action.AuthoredReport) ||
                !ReceiverWireValidation.ValidPresentationCapability(evidence.Capability.AutomationPresentation, evidence.Peer) ||
                draft.IncidentPresentation is null && presentation.Presentation != evidence.Capability.AutomationPresentation!.Standard) ||
            evidence.ExactCreateBodyJson != ReceiverPreparationBuilder.ExactBody(body, presentation, queue, action.AuthoredReport) ||
            Encoding.UTF8.GetByteCount(evidence.ExactCreateBodyJson) > (presentation is null ? RatelDeskConnectorLimits.MaximumRequestBytes : 131_072) ||
            evidence.ReceiverFingerprint != ReceiverPreparationBuilder.ReceiverFingerprint(body, presentation, queue, receiverHash, action.AuthoredReport))
            return false;
        string expectedKey;
        try { expectedKey = RatelDeskReceiverKey.Prepare(draft, null); }
        catch (ArgumentException) { return false; }
        // A new sidecar cannot invent a different wire key by labeling it preserved.
        return evidence.ReceiverIdempotencyKey == expectedKey &&
            (evidence.KeyAlgorithm == RatelDeskReceiverKey.Algorithm ||
             evidence.KeyAlgorithm == "preserved" && expectedKey == draft.IdempotencyKey);
    }
}
