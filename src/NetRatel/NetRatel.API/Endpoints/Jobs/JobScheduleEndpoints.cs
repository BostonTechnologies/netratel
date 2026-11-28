using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using NetRatel.API.Services.Jobs;
using NetRatel.Application.Jobs;
using NetRatel.Infrastructure.Identity.Authorization;
using NetRatel.Infrastructure.Persistence;
using NetRatel.Shared.Contracts.Jobs;

namespace NetRatel.API.Endpoints;

public static partial class JobEndpoints
{
    internal const string ScheduleAccessPolicy = "JobScheduleAccess";

    private static void MapScheduleEndpoints(RouteGroupBuilder group)
    {
        group.MapPost("/schedule/preview", async (JobSchedulePreviewRequest request, HttpContext http,
            [FromServices] IEffectiveAccessService access, [FromServices] JobScheduleCron cron,
            [FromServices] JobScheduleClock clock, CancellationToken ct) =>
        {
            if (!await CanManageAsync(http, access, request.TenantId, ct)) return Results.Forbid();
            return await PreviewScheduleAsync(request.Schedule, cron, clock, ct);
        }).Produces<JobSchedulePreviewDto>().ProducesValidationProblem();

        group.MapGet("/{id:long}/schedule", async (ulong id, HttpContext http,
            [FromServices] IEffectiveAccessService access, IJobDefinitionService jobs, CancellationToken ct) =>
        {
            var job = await jobs.GetAsync(id, ct);
            if (job?.TenantId is not { } tenant) return Results.NotFound();
            if (!await CanManageAsync(http, access, tenant, ct)) return Results.Forbid();
            return Results.Ok(JobSchedulePolicy.FromJob(job)?.ToDto(job.ScheduleState));
        }).Produces<JobScheduleDto>();

        group.MapPut("/{id:long}/schedule", async (ulong id, JobScheduleUpdateRequest request, HttpContext http,
            [FromServices] IEffectiveAccessService access, IJobDefinitionService jobs,
            [FromServices] JobScheduleConfiguration schedules, CancellationToken ct) =>
        {
            var job = await jobs.GetAsync(id, ct);
            if (job?.TenantId is not { } tenant) return Results.NotFound();
            if (!await CanManageAsync(http, access, tenant, ct)) return Results.Forbid();
            return await UpdateScheduleAsync(id, tenant, request.Schedule, false, request.Reauthorize,
                request.ExpectedRevision, http, schedules, ct);
        }).Produces<JobScheduleDto>().ProducesValidationProblem();

        group.MapPost("/{id:long}/schedule/activate", async (ulong id, JobScheduleActivationRequest request,
            HttpContext http, [FromServices] IEffectiveAccessService access, IJobDefinitionService jobs,
            [FromServices] JobScheduleConfiguration schedules, CancellationToken ct) =>
        {
            var job = await jobs.GetAsync(id, ct);
            if (job?.TenantId is not { } tenant) return Results.NotFound();
            if (!await CanManageAsync(http, access, tenant, ct)) return Results.Forbid();
            return await UpdateScheduleAsync(id, tenant, null, true, request.Reauthorize,
                request.ExpectedRevision, http, schedules, ct);
        }).Produces<JobScheduleDto>().ProducesValidationProblem();

        group.MapGet("/{id:long}/schedule/occurrences", async (ulong id, [FromQuery] int? limit, HttpContext http,
            [FromServices] IEffectiveAccessService access, IJobDefinitionService jobs,
            [FromServices] OrchestratorDbContext db, CancellationToken ct) =>
        {
            var job = await jobs.GetAsync(id, ct);
            if (job?.TenantId is not { } tenant) return Results.NotFound();
            if (!await CanManageAsync(http, access, tenant, ct)) return Results.Forbid();
            return await ScheduleHistoryAsync(id, tenant, limit, db, ct);
        }).Produces<JobScheduleOccurrenceDto[]>();
    }

    internal static async Task<IResult> PreviewScheduleAsync(JobScheduleDto? request, JobScheduleCron cron,
        JobScheduleClock clock, CancellationToken ct)
    {
        if (request is null) throw new JobScheduleValidationException("cronExpression", "Supply a schedule to preview.");
        return Results.Ok(cron.Preview(request, await clock.GetUtcNowAsync(ct)));
    }

    internal static async Task<IResult> UpdateScheduleAsync(ulong id, int tenant, JobScheduleDto? request,
        bool activate, bool reauthorize, long? revision, HttpContext http, JobScheduleConfiguration schedules,
        CancellationToken ct, JobScheduleMcpBinding? mcp = null)
    {
        if (id is 0 or > long.MaxValue) return Results.NotFound();
        if (request is null && !activate) throw new JobScheduleValidationException("cronExpression", "Supply a schedule to update.");
        var updated = await schedules.UpdateScheduleAsync(id, tenant, http.User, request, activate, reauthorize, revision, ct, mcp);
        return updated is null ? Results.NotFound() : Results.Ok(updated);
    }

    internal static async Task<IResult> ScheduleHistoryAsync(ulong id, int tenant, int? limit,
        OrchestratorDbContext db, CancellationToken ct)
    {
        var rows = await db.JobScheduleOccurrences.AsNoTracking()
            .Where(row => row.JobId == checked((long)id) && row.TenantId == tenant && row.Outcome != JobScheduleOutcome.Claimed)
            .OrderByDescending(row => row.ScheduledAtUtc).ThenByDescending(row => row.Revision)
            .Take(Math.Clamp(limit ?? 25, 1, 100)).ToArrayAsync(ct);
        return Results.Ok(rows.Select(row => row.ToDto()).ToArray());
    }

    internal static IResult ScheduleValidationProblem(JobScheduleValidationException error) =>
        Results.ValidationProblem(new Dictionary<string, string[]> { [error.Field] = [error.Message] });
}
