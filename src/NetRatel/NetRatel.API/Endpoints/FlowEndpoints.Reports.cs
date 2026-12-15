using Microsoft.EntityFrameworkCore;
using NetRatel.Infrastructure.Identity.Authorization;
using NetRatel.Infrastructure.Persistence;
using NetRatel.Infrastructure.RatelDesk;
using NetRatel.Shared.Contracts.RatelDesk;

namespace NetRatel.API.Endpoints;

public static partial class FlowEndpoints
{
    private static void MapIncidentReports(IEndpointRouteBuilder app)
    {
        var reports = app.MapGroup("/api/v2/tenants/{tenantId:int}/incident-reports").RequireAuthorization().WithTags("Flows");
        reports.MapGet("", ReportsAsync);
        reports.MapGet("/{reportId:guid}", ReportAsync);
        reports.MapGet("/{reportId:guid}/revisions/{revision:int}", ReportRevisionAsync);
        reports.MapGet("/{reportId:guid}/dependencies", ReportDependenciesAsync);
        reports.MapGet("/fields/{sourceKind}", ReportFieldsAsync);
        reports.MapPost("/validate", ValidateReportAsync);
        reports.MapPost("/preview", PreviewReportAsync);
        reports.MapPost("", SaveReportAsync);
        reports.MapPost("/{reportId:guid}/publish", PublishReportAsync);
        reports.MapPost("/{reportId:guid}/retire", RetireReportAsync);
    }

    private static async Task<IResult> RunReportAsync(int tenantId, string permission, HttpContext http,
        IEffectiveAccessService access, OrchestratorDbContext db, CancellationToken ct,
        Func<IncidentReportLibrary, Task<IResult>> run)
    {
        http.Response.Headers.CacheControl = "no-store";
        if (permission != NetRatelPermissions.FlowRead && http.User.HasClaim("auth_mode", "local") &&
            http.Request.Headers["X-NetRatel-Account-Request"] != "1") return Results.Forbid();
        var denied = await AdmitAsync(tenantId, permission, http, access, db, ct);
        if (denied is not null) return denied;
        try { return await run(http.RequestServices.GetRequiredService<IncidentReportLibrary>()); }
        catch (KeyNotFoundException) { return Results.NotFound(); }
        catch (DbUpdateConcurrencyException) { return Results.Conflict(new { code = "report-version-conflict" }); }
        catch (ArgumentException) { return Results.BadRequest(new { code = "invalid-report" }); }
        catch (InvalidOperationException ex) when (ex.Message == "report-capacity")
        { return Results.Conflict(new { code = "report-capacity" }); }
    }

    private static object ReportFields(string sourceKind) => sourceKind is "sensor" or "monitoring"
        ? new { fields = IncidentReportRenderer.Fields(sourceKind), samples = IncidentReportRenderer.Samples(sourceKind),
            starter = IncidentReportRenderer.Starter(sourceKind) }
        : throw new ArgumentException("invalid-report-source");

    internal static Task<IResult> ReportsAsync(int tenantId, HttpContext http,
        IEffectiveAccessService access, OrchestratorDbContext db, CancellationToken ct) =>
        RunReportAsync(tenantId, NetRatelPermissions.FlowRead, http, access, db, ct,
            async library => Results.Ok(await library.ListAsync(tenantId, ct)));

    internal static Task<IResult> ReportAsync(int tenantId, Guid reportId, HttpContext http,
        IEffectiveAccessService access, OrchestratorDbContext db, CancellationToken ct) =>
        RunReportAsync(tenantId, NetRatelPermissions.FlowRead, http, access, db, ct,
            async library => Results.Ok(await library.GetAsync(tenantId, reportId, null, ct)));

    internal static Task<IResult> ReportRevisionAsync(int tenantId, Guid reportId, int revision, HttpContext http,
        IEffectiveAccessService access, OrchestratorDbContext db, CancellationToken ct) =>
        RunReportAsync(tenantId, NetRatelPermissions.FlowRead, http, access, db, ct,
            async library => Results.Ok(await library.GetAsync(tenantId, reportId, revision, ct)));

    internal static Task<IResult> ReportDependenciesAsync(int tenantId, Guid reportId, HttpContext http,
        IEffectiveAccessService access, OrchestratorDbContext db, CancellationToken ct) =>
        RunReportAsync(tenantId, NetRatelPermissions.FlowRead, http, access, db, ct,
            async library => Results.Ok(await library.DependenciesAsync(tenantId, reportId, ct)));

    internal static Task<IResult> ReportFieldsAsync(int tenantId, string sourceKind, HttpContext http,
        IEffectiveAccessService access, OrchestratorDbContext db, CancellationToken ct) =>
        RunReportAsync(tenantId, NetRatelPermissions.FlowRead, http, access, db, ct,
            library => Task.FromResult(Results.Ok(ReportFields(sourceKind))));

    internal static Task<IResult> ValidateReportAsync(int tenantId, IncidentReportPreview request, HttpContext http,
        IEffectiveAccessService access, OrchestratorDbContext db, CancellationToken ct) =>
        RunReportAsync(tenantId, NetRatelPermissions.FlowRead, http, access, db, ct,
            library => Task.FromResult(Results.Ok(IncidentReportRenderer.Validate(request.Definition))));

    internal static Task<IResult> PreviewReportAsync(int tenantId, IncidentReportPreview request, HttpContext http,
        IEffectiveAccessService access, OrchestratorDbContext db, CancellationToken ct) =>
        RunReportAsync(tenantId, NetRatelPermissions.FlowRead, http, access, db, ct,
            library => Task.FromResult(Results.Ok(IncidentReportRenderer.Preview(request.Definition, request.Sample))));

    internal static Task<IResult> SaveReportAsync(int tenantId, SaveIncidentReport request, HttpContext http,
        IEffectiveAccessService access, OrchestratorDbContext db, CancellationToken ct) =>
        RunReportAsync(tenantId, NetRatelPermissions.FlowEdit, http, access, db, ct,
            async library => Results.Ok(await library.SaveAsync(tenantId, request, Actor(http), ct)));

    internal static Task<IResult> PublishReportAsync(int tenantId, Guid reportId, IncidentReportChange request, HttpContext http,
        IEffectiveAccessService access, OrchestratorDbContext db, CancellationToken ct) =>
        RunReportAsync(tenantId, NetRatelPermissions.FlowPublish, http, access, db, ct,
            async library => Results.Ok(await library.ChangeAsync(tenantId, reportId, request.ExpectedVersion, false, Actor(http), ct)));

    internal static Task<IResult> RetireReportAsync(int tenantId, Guid reportId, IncidentReportChange request, HttpContext http,
        IEffectiveAccessService access, OrchestratorDbContext db, CancellationToken ct) =>
        RunReportAsync(tenantId, NetRatelPermissions.FlowPublish, http, access, db, ct,
            async library => Results.Ok(await library.ChangeAsync(tenantId, reportId, request.ExpectedVersion, true, Actor(http), ct)));
}
