using System.Text.Json;
using AutomationTrace;
using AutomationTrace.Contracts;
using NetRatel.Application.Flows;
using NetRatel.Application.RatelDesk;
using NetRatel.Shared.Contracts.Flows;
using NetRatel.Shared.Contracts.RatelDesk;

namespace NetRatel.Infrastructure.RatelDesk;

public static partial class ReceiverWireValidation
{
    internal const string AuthoredCapabilitiesPath = "/api/v1/integrations/netratel/authored-capabilities";
    internal const string AuthoredCreatePath = "/api/v1/integrations/netratel/authored-incidents";
    internal const string AuthoredPreviewPath = "/api/v1/integrations/netratel/authored-preview";
    internal const string AuthoredCreateScopes = "rateldesk.incidents.create " + AuthoredIncidentContract.Scope;
    internal const string AuthoredReceiptScopes = "rateldesk.incident-receipts.read " + AuthoredIncidentContract.Scope;

    internal static void VerifyAuthoredCapability(byte[] bytes, RatelDeskSemanticPeer peer)
    {
        RequirePeer(peer);
        using var document = Parse(bytes);
        var root = document.RootElement;
        ReceiverIdentity(root, peer.ReceiverInstanceId);
        var capability = root.Deserialize<AuthoredIncidentCapabilities>(AutomationTraceValidation.Json);
        var expected = new AuthoredIncidentCapabilities(AuthoredIncidentContract.Version, AutomationTraceContract.AlertContextVersion,
            peer.ReceiverInstanceId, peer.SourceInstanceId.ToString("D"), peer.SourceNamespaceId.ToString("D"),
            peer.OrganizationId, peer.CustomerId, new Uri(Endpoint(peer.ApiBaseUrl, AuthoredCreatePath)).AbsolutePath,
            new Uri(Endpoint(peer.ApiBaseUrl, AuthoredPreviewPath)).AbsolutePath, "Idempotency-Key", "X-NetRatel-Source-Instance");
        if (capability != expected) throw new InvalidDataException("authored-capability-mismatch");
    }

    internal static AuthoredIncidentCreate AuthoredBody(AutomationIncidentCreate presentation, string? queue, AuthoredIncidentReport report) =>
        new(AuthoredIncidentContract.Version, queue, AutomationTraceValidation.Normalize(presentation).Target, presentation.Presentation,
            presentation.Context, report);

    internal static string AuthoredFingerprint(AuthoredIncidentCreate value) =>
        FlowContractValidation.Hash(JsonSerializer.SerializeToUtf8Bytes(value, AutomationTraceValidation.Json));

    private static AuthoredIncidentCreate AuthoredPayload(RatelDeskReceiverPreparationV2 prepared)
    {
        var body = JsonSerializer.Deserialize<AuthoredIncidentCreate>(prepared.ExactCreateBodyJson, AutomationTraceValidation.Json);
        if (body is not { ContractVersion: AuthoredIncidentContract.Version, Report: not null } ||
            body.AssignedSupportGroupId != prepared.AssignedSupportGroupId)
            throw new InvalidDataException("authored-report-invalid");
        return body;
    }

    internal static string EvidenceDigest(AutomationIncidentContext context) =>
        FlowContractValidation.Hash(JsonSerializer.SerializeToUtf8Bytes(context, AutomationTraceValidation.Json));

    internal static bool ValidPresentation(AutomationIncidentCreate incident, AuthoredIncidentReport? report)
    {
        if (report is null) return AutomationTraceValidation.Create(incident);
        return incident is { ContractVersion: AuthoredIncidentContract.Version, Presentation.Mode: AuthoredIncidentContract.Mode,
                Context: { SourceKind: "monitoring" or "sensor", AlertSource: not null, Supplement: null,
                    SchemaVersion: AutomationTraceContract.AlertContextVersion }, Target: { Priority: >= 0 and <= 3 } target } &&
            AutomationTraceValidation.Text(target.OrganizationId, 64) && AutomationTraceValidation.Text(target.CustomerId, 64) &&
            AutomationTraceValidation.Text(target.AssignedToId, 64, optional: true) &&
            target.CategoryIds is { Count: <= 16 } && target.CategoryIds.All(AutomationTraceValidation.GuidId) &&
            FlowGraphValidator.ValidIncidentPresentation(incident.Presentation) &&
            incident.Presentation.TemplateId.StartsWith(incident.Context.SourceKind + ":", StringComparison.Ordinal) &&
            AutomationTraceValidation.Context(incident.Context) && AutomationTraceValidation.GuidId(incident.Context.Definition?.Id) &&
            report.EvidenceDigest == EvidenceDigest(incident.Context) &&
            AutomationTraceValidation.Text(report.Subject, AuthoredIncidentContract.MaximumSubject) &&
            AuthoredReportHtml.SafeText(report.Subject) &&
            AuthoredReportHtml.TrySanitize(report.PrimaryHtml, report.PrimaryText, out _) &&
            AuthoredReportHtml.TrySanitize(report.StaffHtml, report.StaffText, out _);
    }
}
