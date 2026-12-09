using System.Security.Claims;
using Microsoft.AspNetCore.Mvc;
using NetRatel.Infrastructure.Services;
using NetRatel.Shared.Contracts.Jobs;

namespace NetRatel.API.Endpoints.Jobs;

public static class JobRetentionEndpoints
{
    public static IEndpointRouteBuilder MapJobRetentionEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/v2/tenants/{tenantId:int}/jobs/retention")
            .WithTags("Job Runs").RequireAuthorization("TenantAdministrator");
        group.MapGet("/settings", async (int tenantId, [FromServices] JobRetentionStore store, CancellationToken ct) =>
            Results.Ok(await store.ReadAsync(tenantId, ct)));
        group.MapPut("/settings", async (int tenantId, SaveJobRetentionPolicy request, HttpContext http,
            [FromServices] JobRetentionStore store, CancellationToken ct) =>
            await SaveAsync(tenantId, request, http.User, store, ct));
        group.MapGet("/status", async (int tenantId, [FromServices] JobRetentionStore store, CancellationToken ct) =>
            Results.Ok(await store.StatusAsync(tenantId, ct)));
        group.MapPost("/preview", async (int tenantId, JobRetentionPreviewRequest request,
            [FromServices] JobRetentionStore store, CancellationToken ct) =>
            await PreviewAsync(tenantId, request, store, ct));
        return app;
    }

    internal static async Task<IResult> SaveAsync(int tenant, SaveJobRetentionPolicy request, ClaimsPrincipal user,
        JobRetentionStore store, CancellationToken ct)
    {
        var actor = user.FindFirstValue("netratel_principal_id") ?? user.FindFirstValue(ClaimTypes.NameIdentifier) ??
            user.FindFirstValue("sub");
        if (string.IsNullOrWhiteSpace(actor)) return Results.Forbid();
        try
        {
            var saved = await store.SaveAsync(tenant, request, actor, ct);
            return saved is null ? Results.Conflict(new { code = "job_retention_revision_conflict" }) : Results.Ok(saved);
        }
        catch (ArgumentException error) { return Results.BadRequest(new { code = "job_retention_invalid", message = error.Message }); }
        catch (JobRetentionBusyException) { return Results.Conflict(new { code = "job_retention_busy" }); }
        catch (KeyNotFoundException) { return Results.NotFound(); }
    }

    internal static async Task<IResult> PreviewAsync(int tenant, JobRetentionPreviewRequest request, JobRetentionStore store, CancellationToken ct)
    {
        try { return Results.Ok(await store.PreviewAsync(tenant, request.Periods, ct)); }
        catch (ArgumentException error) { return Results.BadRequest(new { code = "job_retention_invalid", message = error.Message }); }
    }
}
