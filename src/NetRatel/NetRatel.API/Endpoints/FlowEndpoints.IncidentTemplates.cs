using AutomationTrace.Contracts;
using NetRatel.Application.RatelDesk;
using NetRatel.Infrastructure.Identity.Authorization;
using NetRatel.Infrastructure.Persistence;
using NetRatel.Infrastructure.RatelDesk;
using NetRatel.Shared.Contracts.Flows;
using NetRatel.Shared.Contracts.RatelDesk;
using NetRatel.Shared.Operations;
using NetRatel.Shared.Security;
using NetRatel.Shared.SystemPairing;

namespace NetRatel.API.Endpoints;

public static partial class FlowEndpoints
{
    internal static async Task<IResult> AlertTemplateAsync(int tenantId, FlowAlertTemplateRequest request,
        HttpContext http, IEffectiveAccessService access, OrchestratorDbContext db, CancellationToken ct)
    {
        var denied = await AdmitAsync(tenantId, NetRatelPermissions.FlowRead, http, access, db, ct);
        if (denied is not null) return denied;
        return Results.Json(FlowOverhaulTemplates.CreateDraft(request.TemplateId), ManagedOperationCatalog.JsonOptions);
    }

    // The managed operation only exposes synthetic text and immutable selections. Peer addresses,
    // linkage, authentication material and receiver-authored HTML stay on the connector boundary.
    internal static async Task<IResult> IncidentTemplatesAsync(int tenantId, Guid connectorId,
        RatelDeskIncidentPreviewRequest? preview, int skip, HttpContext http, IEffectiveAccessService access,
        OrchestratorDbContext db, CancellationToken ct)
    {
        http.Response.Headers.CacheControl = "no-store";
        var denied = await AdmitAsync(tenantId, NetRatelPermissions.FlowRead, http, access, db, ct);
        if (denied is not null) return denied;
        if (Authority(http) is not { } authority || !await access.AuthorizeAsync(http.User, NetRatelPermissions.FlowExecute, tenantId, ct) ||
            !await access.AuthorizeAsync(http.User, NetRatelPermissions.SecretUse, tenantId, ct)) return Results.Forbid();
        var authorization = http.RequestServices.GetRequiredService<IRatelDeskConnectorAuthorization>();
        Task<bool> AllowedAsync() => authorization.CanExecuteAsync(authority.PrincipalId, authority.IntegrationCredentialId, tenantId, ct);
        if (!await AllowedAsync()) return Results.Forbid();

        var templates = http.RequestServices.GetRequiredService<RatelDeskIncidentTemplateClient>();
        try
        {
            var catalogue = await templates.BrowseAsync(tenantId, connectorId, ct);
            if (!await AllowedAsync()) return Results.Forbid();
            if (preview is null)
            {
                const int pageSize = 25;
                var page = catalogue.Templates.Skip(skip).Take(pageSize).Select(item => new
                {
                    Name = OperatorOutputRedactor.Redact(item.Name), item.SourceKinds, item.Presentation
                }).ToArray();
                return Results.Ok(new
                {
                    catalogue.CatalogueState, catalogue.Capability.Standard, Templates = page, Total = catalogue.Templates.Count,
                    NextSkip = skip + page.Length < catalogue.Templates.Count ? skip + page.Length : (int?)null
                });
            }

            // Historical generic reports receive a v1 monitoring context for either alert source.
            var reference = preview.Presentation;
            var source = preview.SourceKind == "sensor" && reference.SchemaVersion == AutomationTraceContract.ContextVersion
                ? "monitoring" : preview.SourceKind;
            if (reference.Mode == "template" && catalogue.CatalogueState != "available") return Results.Forbid();
            var item = catalogue.Templates.FirstOrDefault(candidate => candidate.Presentation == reference);
            if (reference != catalogue.Capability.Standard && item is null)
                return Results.Conflict(new { code = "template-revision-conflict" });
            if (item is not null && !item.SourceKinds.Contains(source))
                return Results.UnprocessableEntity(new { code = "incident_template_source_incompatible" });
            var sample = RatelDeskIncidentTemplateClient.Sample(source, reference.SchemaVersion, preview.Scenario);
            var rendered = await templates.PreviewAsync(tenantId, connectorId, new(reference, sample), ct);
            if (!await AllowedAsync()) return Results.Forbid();
            var text = OperatorOutputRedactor.Redact(rendered.PlainText);
            const int limit = 8192;
            return Results.Ok(new
            {
                Synthetic = true, SendsIncident = false, preview.SourceKind, ContextSource = source, rendered.Presentation,
                Subject = OperatorOutputRedactor.Redact(rendered.Subject), Summary = OperatorOutputRedactor.Redact(rendered.Summary),
                PlainText = text.Length <= limit ? text : text[..(char.IsHighSurrogate(text[limit - 1]) ? limit - 1 : limit)],
                Truncated = text.Length > limit
            });
        }
        catch (KeyNotFoundException) { return Results.NotFound(); }
        catch (UnauthorizedAccessException) { return Results.Forbid(); }
        catch (RatelDeskReceiverReadException error) when (error.HttpStatus is 401 or 403) { return Results.Forbid(); }
        catch (Exception error) when (error is InvalidOperationException or ArgumentException or IOException or
            InvalidDataException or RatelDeskReceiverReadException or HttpRequestException or PairingException or System.Text.Json.JsonException)
        { return Results.UnprocessableEntity(new { code = "incident-template-lookup-unavailable" }); }
    }
}
