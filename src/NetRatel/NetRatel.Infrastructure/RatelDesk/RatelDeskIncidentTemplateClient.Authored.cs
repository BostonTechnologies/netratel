using System.Text.Json;
using AutomationTrace;
using AutomationTrace.Contracts;
using NetRatel.Application.RatelDesk;
using NetRatel.Shared.Contracts.RatelDesk;

namespace NetRatel.Infrastructure.RatelDesk;

public sealed partial class RatelDeskIncidentTemplateClient
{
    public async Task VerifyAuthoredAsync(RatelDeskSemanticPeer peer, string bearer, CancellationToken ct)
    {
        var response = await http.ReadAsync(peer.Mode, peer.LocalTenantId, peer.ConnectorId, peer.ApiBaseUrl,
            peer.SourceInstanceId, bearer, HttpMethod.Get,
            ReceiverWireValidation.Endpoint(peer.ApiBaseUrl, ReceiverWireValidation.AuthoredCapabilitiesPath), null, ct);
        if (response.Status is 404 or 405 or 501)
            throw new InvalidOperationException("incident-presentation-upgrade-rateldesk-v4");
        RatelDeskReceiverReadException.RequireJsonSuccess(response, "authored-capabilities");
        ReceiverWireValidation.VerifyAuthoredCapability(response.Body, peer);
    }

    internal async Task ValidateAuthoredAsync(int tenant, Guid connectorId, IncidentPresentationReference pin,
        IReadOnlyList<string> sources, IncidentReportLibrary library, CancellationToken ct)
    {
        var definition = await library.ResolveAsync(tenant, pin, true, ct);
        if (sources.Any(source => source != definition.SourceKind))
            throw new InvalidOperationException("incident-presentation-source-incompatible");
        var (connector, peer, _) = await OpenAsync(tenant, connectorId, ct);
        var context = Sample(definition.SourceKind, pin.SchemaVersion) with
        {
            Definition = new("11111111-1111-4111-8111-111111111111", "Synthetic preview"),
            AlertSource = new("22222222-2222-4222-8222-222222222222", null)
        };
        await RenderAndCheckAsync(connector, peer, pin, context, definition, null, null, 1, ct);
    }

    internal async Task<(AutomationIncidentCreate Trace, AuthoredIncidentReport Report)> RenderAndCheckAsync(
        RatelDeskConnectorState connector, RatelDeskSemanticPeer peer, IncidentPresentationReference pin,
        AutomationIncidentContext context, IncidentReportDefinition definition, IncidentReportEvidence? evidence,
        string? group, int priority, CancellationToken ct)
    {
        var bearer = await credentials.GetBearerAsync(connector, peer, ReceiverWireValidation.AuthoredCreateScopes, ct);
        await VerifyAuthoredAsync(peer, bearer, ct);
        context = context with { Supplement = null };
        var rendered = IncidentReportRenderer.Render(definition, context, evidence);
        var trace = new AutomationIncidentCreate(AuthoredIncidentContract.Version,
            new(peer.OrganizationId, peer.CustomerId, peer.AssignedToId, peer.CategoryIds, priority), pin, context);
        var report = new AuthoredIncidentReport(rendered.Subject, rendered.PrimaryHtml, rendered.PrimaryText, rendered.StaffHtml,
            rendered.StaffText, ReceiverWireValidation.EvidenceDigest(context));
        if (!ReceiverWireValidation.ValidPresentation(trace, report))
            throw new InvalidDataException("authored-report-invalid");
        var bytes = JsonSerializer.SerializeToUtf8Bytes(ReceiverWireValidation.AuthoredBody(trace, group, report),
            AutomationTraceValidation.Json);
        var response = await http.ReadAsync(peer.Mode, peer.LocalTenantId, peer.ConnectorId, peer.ApiBaseUrl, peer.SourceInstanceId,
            bearer, HttpMethod.Post, ReceiverWireValidation.Endpoint(peer.ApiBaseUrl, ReceiverWireValidation.AuthoredPreviewPath), bytes, ct);
        RatelDeskReceiverReadException.RequireJsonSuccess(response, "authored-preview");
        using var document = ReceiverWireValidation.Parse(response.Body);
        var result = document.Deserialize<IncidentTemplatePreview>(AutomationTraceValidation.Json);
        if (result is null || result.Presentation != pin || result.Subject != report.Subject || result.Summary != report.PrimaryText ||
            !AuthoredReportHtml.TrySanitize(result.PrimaryHtml, result.Summary, out var primary) ||
            !AuthoredReportHtml.TrySanitize(report.PrimaryHtml, report.PrimaryText, out var expected) || primary != expected ||
            result.StaffLinks?.Any(link => !context.Links.Contains(link)) == true)
            throw new InvalidDataException("authored-preview-unverified");
        return (trace, report);
    }
}
