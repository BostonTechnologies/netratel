using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using NetRatel.Infrastructure.Identity.Authorization;
using NetRatel.Infrastructure.Persistence;
using NetRatel.Shared.Contracts.Requests;

namespace NetRatel.API.Endpoints;

public static partial class RequestEndpoints
{
    private static async Task<Results<Ok<RequestHistoryPage>, ValidationProblem>> ReadHistoryAsync(
        HttpContext http, [FromServices] IEffectiveAccessService access, OrchestratorDbContext db,
        int? tenantId, string? search, RequestHistoryStatus status = RequestHistoryStatus.All,
        int page = 1, int pageSize = 20, CancellationToken ct = default)
    {
        if (pageSize is not (20 or 50 or 100))
            return TypedResults.ValidationProblem(new Dictionary<string, string[]> { ["pageSize"] = ["Choose 20, 50 or 100."] });
        if (page < 1)
            return TypedResults.ValidationProblem(new Dictionary<string, string[]> { ["page"] = ["Page must be at least 1."] });
        if (!Enum.IsDefined(status))
            return TypedResults.ValidationProblem(new Dictionary<string, string[]> { ["status"] = ["Choose All, Live, Succeeded or Failed."] });

        var authorizedTenants = await ResolveHistoryAuthorityAsync(http, access, tenantId, ct);
        if (authorizedTenants is { Length: 0 })
            return TypedResults.Ok(new RequestHistoryPage([], 1, pageSize, 0, new(0, 0, 0, 0)));

        var visible = db.Requests.AsNoTracking();
        if (authorizedTenants is not null)
            visible = visible.Where(request => request.TargetTenantId.HasValue && authorizedTenants.Contains(request.TargetTenantId.Value));
        var classified = visible.Select(request => new
        {
            Request = request,
            Live = request.Status.ToLower().Contains("running") || request.Status.ToLower().Contains("processing") ||
                request.Status.ToLower().Contains("pending") || request.Status.ToLower().Contains("new"),
            Succeeded = request.Status.ToLower().Contains("success") || request.Status.ToLower().Contains("succeeded") ||
                request.Status.ToLower().Contains("completed"),
            Failed = request.Status.ToLower().Contains("fail") || request.Status.ToLower().Contains("error") ||
                request.Status.ToLower().Contains("cancel") || request.Status.ToLower().Contains("timeout")
        });
        var counts = await classified.GroupBy(_ => 1).Select(group => new RequestHistoryCounts(
            group.Count(), group.Count(row => row.Live), group.Count(row => row.Succeeded), group.Count(row => row.Failed)))
            .FirstOrDefaultAsync(ct) ?? new(0, 0, 0, 0);
        var matching = status switch
        {
            RequestHistoryStatus.Live => classified.Where(row => row.Live).Select(row => row.Request),
            RequestHistoryStatus.Succeeded => classified.Where(row => row.Succeeded).Select(row => row.Request),
            RequestHistoryStatus.Failed => classified.Where(row => row.Failed).Select(row => row.Request),
            _ => visible
        };

        var labels = from link in db.Database.SqlQueryRaw<RequestHistoryLink>(RequestHistoryLinksSql)
                     join job in db.Jobs.AsNoTracking()
                         on new { Id = link.DefinitionId, link.TenantId } equals new { Id = (long?)job.Id, job.TenantId } into jobs
                     from job in jobs.DefaultIfEmpty()
                     select new { link.RequestId, link.TenantId, link.RunId, link.RunJobId, JobName = job == null ? null : job.Name };

        var hasSearch = !string.IsNullOrWhiteSpace(search);
        if (hasSearch)
        {
            var pattern = "%" + search!.Replace("\\", "\\\\", StringComparison.Ordinal)
                .Replace("%", "\\%", StringComparison.Ordinal).Replace("_", "\\_", StringComparison.Ordinal) + "%";
            matching = matching.Where(request =>
                EF.Functions.ILike(request.Id.ToString() + " " + request.SourceSystem + " " + request.TargetClientIdentity + " " +
                    (request.JobDefinitionId ?? "") + " " + (request.ExecutionId ?? "") + " " + request.Status, pattern, "\\") ||
                db.Set<ExternalResourceReferenceRecord>().Any(reference => reference.ResourceKind == "request" &&
                    reference.NativeRequestId == request.Id && reference.TenantId == request.TargetTenantId &&
                    EF.Functions.ILike(reference.Reference, pattern, "\\")) ||
                labels.Any(link => link.RequestId == request.Id &&
                    EF.Functions.ILike((link.RunId == null ? "" : link.RunId.Value.ToString()) + " " + (link.JobName ?? ""), pattern, "\\")));
        }

        var total = hasSearch || status != RequestHistoryStatus.All ? await matching.CountAsync(ct) : counts.Total;
        page = Math.Min(page, (int)Math.Max(1, (total + (long)pageSize - 1) / pageSize));
        var selected = await matching.OrderByDescending(request => request.UpdatedAtUtc).ThenByDescending(request => request.Id)
            .Skip((page - 1) * pageSize).Take(pageSize)
            .Select(request => new
            {
                request.Id, request.SourceSystem, request.TargetClientIdentity, request.JobDefinitionId,
                request.ExecutionId, request.Status, request.UpdatedAtUtc, request.TargetTenantId,
                LatestEvent = request.ProtectedJobInputsJson == null ? null :
                    (request.Logs.Count == 0 ? request.ResultMessage : request.Logs[request.Logs.Count - 1])!.Substring(0, 512)
            }).ToArrayAsync(ct);
        if (selected.Length == 0)
            return TypedResults.Ok(new RequestHistoryPage([], page, pageSize, total, counts));

        var ids = selected.Select(row => row.Id).ToArray();
        var pageLabels = await labels.Where(label => ids.Contains(label.RequestId)).ToDictionaryAsync(label => label.RequestId, ct);
        var rows = new List<RequestHistoryRow>(selected.Length);
        foreach (var row in selected)
        {
            if (!pageLabels.TryGetValue(row.Id, out var label) || label.TenantId != row.TargetTenantId) continue;
            rows.Add(new RequestHistoryRow(row.Id, row.SourceSystem, row.TargetClientIdentity, row.JobDefinitionId,
                row.ExecutionId, row.Status, row.UpdatedAtUtc, row.TargetTenantId, (ulong?)label.RunId, (ulong?)label.RunJobId,
                label.JobName, row.LatestEvent));
        }
        return TypedResults.Ok(new RequestHistoryPage(rows, page, pageSize, total, counts));
    }

    private static async Task<int[]?> ResolveHistoryAuthorityAsync(HttpContext http, IEffectiveAccessService access,
        int? requestedTenant, CancellationToken ct)
    {
        if (requestedTenant is { } tenant)
            return await CanManageAsync(http, access, tenant, ct) ? [tenant] : [];

        // The Requests group admits interactive principals through the default policy.
        // A null discovery result grants instance-wide access for those principals.
        var assigned = await access.GetAuthorizedTenantIdsAsync(http.User, NetRatelPermissions.JobManagement, ct);
        if (assigned is null) return null;

        // Check discovered assignments against the same current authority as detail reads.
        var allowed = new List<int>(assigned.Length);
        foreach (var scope in assigned)
            if (await CanManageAsync(http, access, scope, ct)) allowed.Add(scope);
        return allowed.ToArray();
    }

    private sealed class RequestHistoryLink
    {
        public int RequestId { get; set; }
        public int? TenantId { get; set; }
        public long? RunId { get; set; }
        public long? RunJobId { get; set; }
        public long? DefinitionId { get; set; }
    }

    // Match the legacy resolver's priority (execution ID, latest log first, result
    // message, result data). Only already-sanitized diagnostics can supply a link.
    // The lateral lookup and final job join never link across tenant boundaries.
    private const string RequestHistoryLinksSql = """
        SELECT r."Id" AS "RequestId", r."TargetTenantId" AS "TenantId",
               linked."Id" AS "RunId", linked."JobId" AS "RunJobId",
               COALESCE(linked."JobId", CASE
                   WHEN length(d.id) <= 19 AND d.id ~ '^[0-9]+$' THEN
                       CASE WHEN d.id::numeric <= 9223372036854775807 THEN d.id::bigint END
                   END) AS "DefinitionId"
        FROM "Requests" r
        CROSS JOIN LATERAL (
            SELECT CASE WHEN btrim(r."RundeckJobDefinitionId") ~ '^\+?[0-9]+$'
                        THEN ltrim(btrim(r."RundeckJobDefinitionId"), '+0') END AS id
        ) d
        LEFT JOIN LATERAL (
            SELECT run."Id", run."JobId"
            FROM (
                SELECT CASE WHEN btrim(r."RundeckExecutionId") ~ '^\+?[0-9]+$'
                            THEN ltrim(btrim(r."RundeckExecutionId"), '+0') END AS id,
                       0 AS priority, 0::bigint AS line, 0::bigint AS occurrence
                UNION ALL
                SELECT ltrim(m.parts[1], '0'), 1, log.ordinal, m.ordinal
                FROM unnest(CASE WHEN r."ProtectedJobInputsJson" IS NOT NULL THEN r."Logs" END)
                    WITH ORDINALITY AS log(value, ordinal)
                CROSS JOIN LATERAL regexp_matches(log.value, '\mJobRun\s+([0-9]+)\M', 'gi')
                    WITH ORDINALITY AS m(parts, ordinal)
                UNION ALL
                SELECT ltrim(m.parts[1], '0'), text_source.priority, 0, m.ordinal
                FROM (VALUES (2, r."ResultMessage"), (3, r."ResultData")) AS text_source(priority, value)
                CROSS JOIN LATERAL regexp_matches(
                    CASE WHEN r."ProtectedJobInputsJson" IS NOT NULL THEN text_source.value END,
                    '\mJobRun\s+([0-9]+)\M', 'gi') WITH ORDINALITY AS m(parts, ordinal)
            ) candidate
            JOIN "JobRuns" run ON run."Id" = CASE
                WHEN length(candidate.id) <= 19 AND candidate.id ~ '^[0-9]+$' THEN
                    CASE WHEN candidate.id::numeric <= 9223372036854775807 THEN candidate.id::bigint END
                END
                AND run."TenantId" IS NOT DISTINCT FROM r."TargetTenantId"
            ORDER BY candidate.priority, candidate.line DESC, candidate.occurrence
            LIMIT 1
        ) linked ON true
        """;
}
