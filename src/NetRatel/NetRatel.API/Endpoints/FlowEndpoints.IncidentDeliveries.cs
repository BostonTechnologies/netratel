using Microsoft.AspNetCore.Mvc;
using NetRatel.API.Services.IncidentDeliveries;
using NetRatel.Infrastructure.Identity.Authorization;
using NetRatel.Infrastructure.Persistence;
using NetRatel.Shared.Contracts.Flows;

namespace NetRatel.API.Endpoints;

public static partial class FlowEndpoints
{
    private static void MapIncidentDeliveryEndpoints(RouteGroupBuilder group)
    {
        var deliveries = group.MapGroup("/incident-deliveries");
        deliveries.MapGet("", ListIncidentDeliveriesAsync).Produces<IncidentDeliveryPageDto>();
        deliveries.MapGet("/health", IncidentDeliveryHealthAsync).Produces<IncidentDeliveryHealthDto>();
        deliveries.MapGet("/{runId:guid}/{actionId:guid}", IncidentDeliveryDetailAsync).Produces<IncidentDeliveryDetailsDto>();
        deliveries.MapPost("/preview", PreviewIncidentDeliveriesAsync).Produces<IncidentDeliveryItemOutcome[]>();
        deliveries.MapPost("/resolve", ResolveIncidentDeliveriesAsync).Produces<IncidentDeliveryItemOutcome[]>();
    }

    internal static async Task<IResult> IncidentDeliveryHealthAsync(int tenantId, HttpContext http, IEffectiveAccessService access,
        OrchestratorDbContext db, [FromServices] IncidentDeliveryQueries queries, CancellationToken ct)
    {
        http.Response.Headers.CacheControl = "no-store";
        var denied = await AdmitAsync(tenantId, NetRatelPermissions.FlowRead, http, access, db, ct);
        if (denied is not null) return denied;
        var health = await queries.HealthAsync(tenantId, http.User, ct);
        return health is null ? Results.Forbid() : Results.Ok(health);
    }

    internal static async Task<IResult> IncidentConnectorImpactAsync(int tenantId, Guid connectorId, HttpContext http, IEffectiveAccessService access,
        OrchestratorDbContext db, [FromServices] IncidentDeliveryQueries queries, CancellationToken ct)
    {
        http.Response.Headers.CacheControl = "no-store";
        var denied = await AdmitAsync(tenantId, NetRatelPermissions.IntegrationManagement, http, access, db, ct);
        if (denied is not null) return denied;
        var impact = await queries.ConnectorImpactAsync(tenantId, connectorId, http.User, ct);
        return impact is null ? Results.NotFound() : Results.Ok(impact);
    }

    internal static async Task<IResult> ListIncidentDeliveriesAsync(int tenantId, IncidentDeliveryFilter? filter, string? search,
        Guid? connectorId, int? page, int? pageSize, bool? oldestFirst, HttpContext http, IEffectiveAccessService access,
        OrchestratorDbContext db, [FromServices] IncidentDeliveryQueries queries, CancellationToken ct)
    {
        http.Response.Headers.CacheControl = "no-store";
        var denied = await AdmitAsync(tenantId, NetRatelPermissions.FlowRead, http, access, db, ct);
        if (denied is not null) return denied;
        var status = filter ?? IncidentDeliveryFilter.Outstanding;
        if (page is < 0 or > IncidentDeliveryLimits.MaximumPage)
            return Results.BadRequest(new { code = "delivery-query-invalid", field = "page", detail = IncidentDeliveryLimits.PageGuidance });
        if (pageSize is not (null or 20 or 50 or 100))
            return Results.BadRequest(new { code = "delivery-query-invalid", field = "pageSize", detail = IncidentDeliveryLimits.PageSizeGuidance });
        if (!Enum.IsDefined(status) || search?.Length > IncidentDeliveryLimits.MaximumSearchLength ||
            search?.Any(char.IsControl) == true || connectorId == Guid.Empty)
            return Results.BadRequest(new { code = "delivery-query-invalid" });
        var result = await queries.ListAsync(tenantId, http.User, status, search, connectorId, page ?? 0, pageSize ?? 20, oldestFirst ?? false, ct);
        return result is null ? Results.Forbid() : Results.Ok(result);
    }

    internal static async Task<IResult> IncidentDeliveryDetailAsync(int tenantId, Guid runId, Guid actionId, HttpContext http,
        IEffectiveAccessService access, OrchestratorDbContext db, [FromServices] IncidentDeliveryQueries queries, CancellationToken ct)
    {
        http.Response.Headers.CacheControl = "no-store";
        var denied = await AdmitAsync(tenantId, NetRatelPermissions.FlowRead, http, access, db, ct);
        if (denied is not null) return denied;
        var result = await queries.DetailAsync(tenantId, new(runId, actionId), http.User, ct);
        return result is null ? Results.NotFound() : Results.Ok(result);
    }

    private static Task<IResult> PreviewIncidentDeliveriesAsync(int tenantId, IncidentDeliveryResolutionRequest request,
        HttpContext http, IEffectiveAccessService access, OrchestratorDbContext db, [FromServices] IncidentDeliveryRecovery recovery, CancellationToken ct) =>
        ReviewIncidentDeliveriesAsync(tenantId, request, false, http, access, db, recovery, ct);

    private static Task<IResult> ResolveIncidentDeliveriesAsync(int tenantId, IncidentDeliveryResolutionRequest request,
        HttpContext http, IEffectiveAccessService access, OrchestratorDbContext db, [FromServices] IncidentDeliveryRecovery recovery, CancellationToken ct) =>
        ReviewIncidentDeliveriesAsync(tenantId, request, true, http, access, db, recovery, ct);

    internal static async Task<IResult> ReviewIncidentDeliveriesAsync(int tenantId, IncidentDeliveryResolutionRequest request,
        bool confirm, HttpContext http, IEffectiveAccessService access, OrchestratorDbContext db, IncidentDeliveryRecovery recovery, CancellationToken ct)
    {
        http.Response.Headers.CacheControl = "no-store";
        var denied = await AdmitAsync(tenantId, NetRatelPermissions.FlowExecute, http, access, db, ct);
        if (denied is not null) return denied;
        if (confirm && http.User.HasClaim("auth_mode", "local") && http.Request.Headers["X-NetRatel-Account-Request"] != "1")
            return Results.Forbid();
        if (!IncidentDeliveryRecovery.ValidRequest(request))
            return Results.BadRequest(new { code = "delivery-request-invalid" });
        var result = await recovery.ReviewAsync(tenantId, http.User, request, confirm, ct);
        return result is null ? Results.Forbid() : Results.Ok(result);
    }
}
