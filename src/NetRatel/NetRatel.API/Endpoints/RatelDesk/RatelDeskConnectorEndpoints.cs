using NetRatel.Application.RatelDesk;
using NetRatel.Application.Tenants;
using NetRatel.Shared.Contracts.RatelDesk;
using NetRatel.Shared.SystemPairing;

namespace NetRatel.API.Endpoints.RatelDesk;

public static class RatelDeskConnectorEndpoints
{
    public static IEndpointRouteBuilder MapRatelDeskConnectorEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGet("/api/v2/connectors/rateldesk/tenants", (HttpContext http, ITenantService tenants,
            IRatelDeskConnectorAuthorization authorization, CancellationToken ct) => ExecuteAsync(http, false, async () =>
        {
            var allowed = new List<RatelDeskConnectorTenantDto>();
            foreach (var tenant in await tenants.ListAsync(ct))
                if (await authorization.CanManageAsync(http.User, tenant.TenantId, ct))
                    allowed.Add(new(tenant.TenantId, tenant.Name));
            return Results.Ok(allowed);
        })).WithTags("RatelDesk Connectors").RequireAuthorization();
        var group = app.MapGroup("/api/v2/tenants/{tenantId:int}/connectors/rateldesk").WithTags("RatelDesk Connectors").RequireAuthorization();
        group.MapGet("", (int tenantId, HttpContext http, IRatelDeskConnectorService service, CancellationToken ct) =>
            ExecuteAsync(http, false, async () => Results.Ok(await service.ListAsync(tenantId, http.User, ct))));
        group.MapGet("/{id:guid}", (int tenantId, Guid id, HttpContext http, IRatelDeskConnectorService service, CancellationToken ct) =>
            ExecuteAsync(http, false, async () => await service.GetAsync(tenantId, id, http.User, ct) is { } value ? Results.Ok(value) : Results.NotFound()));
        group.MapPut("/{id:guid}", (int tenantId, Guid id, SaveRatelDeskConnectorRequest request, HttpContext http, IRatelDeskConnectorService service, CancellationToken ct) =>
            ExecuteAsync(http, true, async () => Results.Ok(await service.SaveAsync(tenantId, id, request, http.User, ct))));
        group.MapPost("/{id:guid}/connection-test", VerifyAsync);
        group.MapPost("/{id:guid}/dry-run", (int tenantId, Guid id, RatelDeskDryRunRequest request, HttpContext http, IRatelDeskConnectorService service, CancellationToken ct) =>
            ExecuteAsync(http, false, async () => Results.Ok(await service.DryRunAsync(tenantId, id, request, http.User, ct))));
        group.MapGet("/{id:guid}/incident-templates", (int tenantId, Guid id, HttpContext http,
            IRatelDeskConnectorAuthorization authorization, NetRatel.Infrastructure.RatelDesk.RatelDeskIncidentTemplateClient templates, CancellationToken ct) =>
            ExecuteAsync(http, false, async () => !await authorization.CanManageAsync(http.User, tenantId, ct) ? Results.Forbid() :
                Results.Ok(await templates.BrowseAsync(tenantId, id, ct))));
        group.MapPost("/{id:guid}/incident-templates/preview", (int tenantId, Guid id, RatelDeskIncidentPreviewRequest request, HttpContext http,
            IRatelDeskConnectorAuthorization authorization, NetRatel.Infrastructure.RatelDesk.RatelDeskIncidentTemplateClient templates, CancellationToken ct) =>
            ExecuteAsync(http, false, async () => !await authorization.CanManageAsync(http.User, tenantId, ct) ? Results.Forbid() :
                Results.Ok(await templates.PreviewAsync(tenantId, id, new(request.Presentation,
                    NetRatel.Infrastructure.RatelDesk.RatelDeskIncidentTemplateClient.Sample(
                        request.SourceKind, request.Presentation.SchemaVersion, request.Scenario)), ct))));
        return app;
    }

    internal static Task<IResult> VerifyAsync(int tenantId, Guid id, long? expectedRevision,
        HttpContext http, IRatelDeskConnectorService service, CancellationToken ct) =>
        ExecuteAsync(http, true, async () => Results.Ok(await service.TestAsync(tenantId, id, http.User, ct, expectedRevision)));

    private static async Task<IResult> ExecuteAsync(HttpContext http, bool mutation, Func<Task<IResult>> action)
    {
        http.Response.Headers.CacheControl = "no-store";
        if (mutation && http.User.HasClaim("auth_mode", "local") && http.Request.Headers["X-NetRatel-Account-Request"] != "1") return Results.Forbid();
        try { return await action().ConfigureAwait(false); }
        catch (UnauthorizedAccessException) { return Results.Forbid(); }
        catch (PairingException error) { return Results.Json(new { code = error.Code, message = error.Message }, statusCode: error.StatusCode); }
        catch (KeyNotFoundException) { return Results.NotFound(); }
        catch (NetRatel.Infrastructure.RatelDesk.RatelDeskReceiverReadException error)
        { return Results.Json(new { code = "incident-template-lookup-unavailable" }, statusCode: error.HttpStatus is 401 or 403 ? 403 : 422); }
        catch (InvalidDataException) { return Results.UnprocessableEntity(new { code = "incident-template-response-unverified" }); }
        catch (InvalidOperationException error) when (error.Message.StartsWith("incident-presentation-", StringComparison.Ordinal))
        { return Results.UnprocessableEntity(new { code = error.Message }); }
        catch (ArgumentException) { return Results.BadRequest(new { code = "invalid-connector-request" }); }
        catch (InvalidOperationException e) when (e.Message == "connector-conflict") { return Results.Conflict(new { code = "connector-conflict" }); }
        catch (InvalidOperationException e) when (e.Message == "connector-capacity-exhausted")
        { return Results.Json(new { code = "connector-capacity-exhausted" }, statusCode: StatusCodes.Status429TooManyRequests); }
    }
}
