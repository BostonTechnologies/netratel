using Microsoft.AspNetCore.Authorization;
using Microsoft.EntityFrameworkCore;
using NetRatel.API.OpenApi;
using NetRatel.API.Security.Authorization;
using NetRatel.API.Services.Sensors;
using NetRatel.Application.Secrets;
using NetRatel.Infrastructure.Identity.Authorization;
using NetRatel.Infrastructure.Persistence;
using NetRatel.Shared.Contracts.Access;
using NetRatel.Shared.Contracts.Sensors;
using NetRatel.Shared.Contracts.Monitoring;
using NetRatel.Shared.Sensors;

namespace NetRatel.API.Endpoints.Monitoring;

public static class SensorEndpoints
{
    internal const string DiscoveryPolicy = "SensorTenantDiscovery";
    private const string Read = NetRatelPermissions.SensorRead;
    private const string Manage = NetRatelPermissions.SensorManage;
    private const string Run = NetRatelPermissions.SensorRun;
    private const string Policy = NetRatelPermissions.SensorTargetPolicyManage;

    public static void AddSensorPolicies(AuthorizationOptions options)
    {
        foreach (var permission in new[] { Manage, Run, Policy })
            MonitoringFlowPermissionAuthorization.AddSinglePolicy(options, permission, permission);
        MonitoringFlowPermissionAuthorization.AddResourceAccountPolicy(options, Read);
        MonitoringFlowPermissionAuthorization.AddResourceAccountPolicy(options, DiscoveryPolicy);
    }

    public static void MapSensorEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGet("/api/v2/sensors/tenants", async (HttpContext http, OrchestratorDbContext db, IEffectiveAccessService access, CancellationToken ct) =>
        {
            var scopes = await access.GetAuthorizedTenantResourcesAsync(http.User, Read, AccessResourceKind.Sensor, ct).ConfigureAwait(false);
            var allowed = scopes?.Select(scope => scope.TenantId).ToArray();
            var query = db.Tenants.AsNoTracking().Where(tenant => tenant.DeletedAtUtc == null);
            if (allowed is not null) query = query.Where(row => allowed.Contains(row.Id));
            return await query.OrderBy(row => row.Name).ThenBy(row => row.Id)
                .Select(row => new SensorTenant(row.Id, row.Name)).ToArrayAsync(ct).ConfigureAwait(false);
        }).RequireAuthorization(DiscoveryPolicy).WithApiDocumentation(NetRatelOpenApiCatalog.Tag.Sensors,
            "List sensor tenants", "Returns tenants where the caller can read synthetic monitoring sensors.");

        var group = app.MapGroup("/api/v2/tenants/{tenantId:int}/sensors").WithMetadata(new RequestSizeLimitAttribute(64 * 1024));
        Document<SensorPermissions>(group.MapGet("/permissions", (int tenantId, HttpContext http, SensorApiService service, CancellationToken ct) =>
            ExecuteAsync(() => service.PermissionsAsync(tenantId, http.User, ct))), Read, "Read sensor permissions",
            "Returns the caller's sensor manage, run and target approval permissions for this tenant.");
        Document<MonitoringPublishedFlowDto[]>(group.MapGet("/published-flows", (int tenantId, Guid[]? pins, bool? includeIncompatible,
            HttpContext http, SensorApiService service, CancellationToken ct) =>
            ExecuteAsync(() => service.PublishedFlowsAsync(tenantId, http.User, ct, pins, includeIncompatible == true))), Manage, "List flows available to sensors",
            "Requires sensor management and Flow read and execute permissions in this tenant. Returns active sensor-compatible versions. Repeat pins for up to eight saved version IDs to resolve historical names and active versions. Set includeIncompatible to inspect unavailable choices and their source diagnostics.");
        Document<SensorListPage>(group.MapGet("", (int tenantId, [AsParameters] SensorListQuery query, HttpContext http, SensorApiService service, CancellationToken ct) =>
            ExecuteAsync(() => service.ListAsync(tenantId, query, http.User, ct))), Read, "List sensors",
            "Returns a sortable and filtered tenant page of up to 100 sensor summaries.");
        Document<SensorStateCount[]>(group.MapGet("/summary", (int tenantId, HttpContext http, SensorApiService service, CancellationToken ct) =>
            ExecuteAsync(() => service.SummaryAsync(tenantId, http.User, ct))), Read, "Count sensors by state",
            "Returns current state counts for the selected tenant, including unknown and paused sensors.");
        Document<SensorClientOption[]>(group.MapGet("/clients", (int tenantId, string? search, int? limit, HttpContext http,
            SensorApiService service, CancellationToken ct) => ExecuteAsync(() => service.ClientsAsync(tenantId, search, limit ?? 25, http.User, ct))),
            Read, "Find sensor execution Clients", "Returns a bounded search of tenant Clients with their last advertised sensor capabilities and current availability.");
        Document<SensorDefinition>(group.MapGet("/{sensorId:guid}", (int tenantId, Guid sensorId, HttpContext http,
            SensorApiService service, CancellationToken ct) => ExecuteAsync(() => service.GetAsync(tenantId, sensorId, http.User, ct))),
            Read, "Read a sensor definition", "Returns a tenant sensor with its configuration revision and approved-reference metadata.");
        Document<SensorDefinition>(group.MapPost("", (int tenantId, SensorSettings body, HttpContext http, SensorApiService service, CancellationToken ct) =>
            ExecuteAsync(() => service.CreateAsync(tenantId, body, http.User, ct))), Manage, "Create a sensor",
            "Creates a typed sensor against an approved target. Enabling recurring probes also requires sensor run permission.");
        Document<SensorDefinition>(group.MapPut("/{sensorId:guid}", (int tenantId, Guid sensorId, SensorWrite body, HttpContext http,
            SensorApiService service, CancellationToken ct) => ExecuteAsync(() => service.UpdateAsync(tenantId, sensorId, body, http.User, ct))),
            Manage, "Update a sensor", "Updates the sensor using the caller's expected definition revision and revalidates its bindings.");
        Document<bool>(group.MapDelete("/{sensorId:guid}", (int tenantId, Guid sensorId, [FromBody] SensorRevision body, HttpContext http,
            SensorApiService service, CancellationToken ct) => ExecuteAsync(() => service.DeleteAsync(tenantId, sensorId, body.ExpectedRevision, http.User, ct))),
            Manage, "Retire a sensor", "Retires the specified revision and preserves retained evidence. Retirement fences outstanding polls.");
        Document<SensorDefinition>(group.MapPost("/{sensorId:guid}/pause", (int tenantId, Guid sensorId, SensorRevision body, HttpContext http,
            SensorApiService service, CancellationToken ct) => ExecuteAsync(() => service.SetEnabledAsync(tenantId, sensorId, body.ExpectedRevision, false, http.User, ct))),
            Manage, "Pause a sensor", "Stops scheduling and fences outstanding polls for the specified revision.");
        Document<SensorDefinition>(group.MapPost("/{sensorId:guid}/resume", (int tenantId, Guid sensorId, SensorRevision body, HttpContext http,
            SensorApiService service, CancellationToken ct) => ExecuteAsync(() => service.SetEnabledAsync(tenantId, sensorId, body.ExpectedRevision, true, http.User, ct))),
            Manage, "Resume a sensor", "Revalidates run authority and begins a new schedule for the specified revision.");
        Document<SensorDefinition>(group.MapPost("/{sensorId:guid}/clone", (int tenantId, Guid sensorId, SensorRevision body, HttpContext http,
            SensorApiService service, CancellationToken ct) => ExecuteAsync(() => service.CloneAsync(tenantId, sensorId, body.ExpectedRevision, http.User, ct))),
            Manage, "Clone a sensor", "Copies the selected revision into a paused draft with credentials and flow bindings omitted.");
        Document<bool>(group.MapPost("/{sensorId:guid}/run", (int tenantId, Guid sensorId, SensorRevision body, HttpContext http,
            SensorApiService service, CancellationToken ct) => ExecuteAsync(() => service.RunAsync(tenantId, sensorId, body.ExpectedRevision, http.User, ct))),
            Run, "Request a sensor poll", "Requests one audited poll under the current target policy. Returns false when the request is coalesced.");
        Document<SensorProbeResult>(group.MapPost("/test", (int tenantId, SensorSettings body, HttpContext http,
            SensorApiService service, CancellationToken ct) => ExecuteAsync(() => service.TestAsync(tenantId, body, http.User, ct))),
            Run, "Test a sensor configuration", "Runs one approved probe with a redacted result. Test results are excluded from history and alert evaluation.");
        Document<SensorTargetReview>(group.MapPost("/target-approval", (int tenantId, SensorSettings body, HttpContext http,
            [FromQuery] string[]? privateNetworks, SensorApiService service, CancellationToken ct) =>
            ExecuteAsync(() => service.ReviewTargetAsync(tenantId, body, [..privateNetworks ?? []], http.User, ct))),
            Manage, "Review sensor target approval",
            "Checks the exact tenant, execution location and target without contacting or approving it. For DNS, use a numeric resolver, reuse a matching policy or explicitly select an eligible public resolver returned to authorized approvers. Supply privateNetworks to propose scoped CIDRs. Returns an approval suggestion only to authorized callers, with the current policy revision for a proposed update.");
        Document<SensorHistoryPage>(group.MapGet("/{sensorId:guid}/history", (int tenantId, Guid sensorId, DateTimeOffset fromUtc,
            DateTimeOffset toExclusiveUtc, long? beforeOrdinal, int? limit, HttpContext http, SensorApiService service, CancellationToken ct) =>
            ExecuteAsync(() => service.HistoryAsync(tenantId, sensorId, fromUtc, toExclusiveUtc, beforeOrdinal, limit ?? 50, http.User, ct))),
            Read, "Read retained sensor samples", "Returns completed scheduled and manual poll rows in [fromUtc, toExclusiveUtc). Use beforeOrdinal with the same UTC bounds to continue. Compressed schedule gaps do not produce poll rows.");
        Document<SensorAlertLink[]>(group.MapGet("/{sensorId:guid}/alerts", (int tenantId, Guid sensorId, HttpContext http,
            SensorApiService service, CancellationToken ct) =>
            ExecuteAsync(() => service.ActiveAlertsAsync(tenantId, sensorId, http.User, ct))), Read, "Read active sensor alerts",
            "Lists active occurrences and their condition IDs under Monitoring read permission. Flow links and confirmed incident tracking numbers and URLs require Flows read permission.");
        Document<SensorAvailabilityPoint[]>(group.MapGet("/{sensorId:guid}/availability", (int tenantId, Guid sensorId, DateTimeOffset fromUtc,
            DateTimeOffset toExclusiveUtc, int? points, HttpContext http, SensorApiService service, CancellationToken ct) =>
            ExecuteAsync(() => service.AvailabilityAsync(tenantId, sensorId, fromUtc, toExclusiveUtc, points ?? 24, http.User, ct))),
            Read, "Read sensor availability and coverage", "Returns up to 120 buckets in [fromUtc, toExclusiveUtc). Each bucket includes scheduled outcomes and compressed gaps, plus the latest, p50 and p95 total duration and sample count for completed successful scheduled polls with valid durations. Use points=1 for exact range-wide statistics.");
        Document<SensorTargetPolicyDefinition[]>(group.MapGet("/target-policies", (int tenantId, int? offset, int? limit, HttpContext http,
            SensorApiService service, CancellationToken ct) => ExecuteAsync(() => service.ListPoliciesAsync(tenantId, offset ?? 0, limit ?? 20, http.User, ct))),
            Policy, "List approved sensor targets", "Returns up to 100 exact target policies for the selected tenant.");
        Document<SensorTargetPolicyDefinition>(group.MapPut("/target-policies/{policyId:guid}", (int tenantId, Guid policyId,
            SensorTargetPolicyWrite body, HttpContext http, SensorApiService service, CancellationToken ct) =>
            ExecuteAsync(() => service.SavePolicyAsync(tenantId, policyId, body, http.User, ct))), Policy, "Approve a sensor target",
            "Creates or updates an exact target approval for the selected tenant and executor. Supply revision zero for a new approval or the current policy revision for an update. A DNS approval includes the numeric resolver. A public instance check requires an instance administrator and the configured Server listener.");
        Document<bool>(group.MapDelete("/target-policies/{policyId:guid}", (int tenantId, Guid policyId, [FromBody] SensorRevision body,
            HttpContext http, SensorApiService service, CancellationToken ct) =>
            ExecuteAsync(() => service.DeletePolicyAsync(tenantId, policyId, body.ExpectedRevision, http.User, ct))), Policy, "Revoke a sensor target",
            "Revokes the specified revision and prevents future probe admission to that target under this policy.");
        Document<SensorAuthorityStatus>(group.MapGet("/{sensorId:guid}/execution-authority", (int tenantId, Guid sensorId,
            HttpContext http, SensorApiService service, CancellationToken ct) =>
            ExecuteAsync(() => service.InspectAuthorityAsync(tenantId, sensorId, http.User, ct))),
            Manage, "Inspect sensor execution authority", "Checks current scheduling and Flow authority without running the probe. Requires sensor read access and returns no identity or credential values.");
        Document<SensorDefinition>(group.MapPost("/{sensorId:guid}/execution-authority/rebind", (int tenantId, Guid sensorId,
            SensorRebindRequest body, HttpContext http, SensorApiService service, CancellationToken ct) =>
            ExecuteAsync(() => service.RebindAuthorityAsync(tenantId, sensorId, body, http.User, ct))),
            Manage, "Rebind sensor execution authority", "Transfers the specified sensor revision to the authenticated caller after checking read, manage and run authority. Flow authority is preserved unless transferFlowAuthority is true.");
    }

    private static void Document<T>(RouteHandlerBuilder route, string permission, string summary, string description) =>
        route.RequireAuthorization(permission).Produces<T>().ProducesProblem(400).ProducesProblem(403).ProducesProblem(404)
            .ProducesProblem(409).ProducesProblem(422).ProducesProblem(429).WithApiDocumentation(NetRatelOpenApiCatalog.Tag.Sensors, summary, description);

    internal static async Task<IResult> ExecuteAsync<T>(Func<Task<T>> execute)
    {
        try { return Results.Ok(await execute().ConfigureAwait(false)); }
        catch (SensorValidationException error)
        {
            var details = new Dictionary<string, object?> { ["code"] = error.Code };
            if (error.FlowIssue is not null) details["issue"] = error.FlowIssue;
            return Results.Problem(statusCode: 400, title: error.Code, extensions: details);
        }
        catch (SensorAdmissionException error)
        {
            return Results.Problem(statusCode: 403, title: "sensor_authority_or_policy_denied",
                extensions: new Dictionary<string, object?> { ["code"] = error.Code });
        }
        catch (UnauthorizedAccessException) { return Results.Problem(statusCode: 403, title: "sensor_authority_or_policy_denied"); }
        catch (SecretProviderException) { return Results.Problem(statusCode: 422, title: "sensor_credential_unavailable",
            extensions: new Dictionary<string, object?> { ["code"] = "sensor_credential_unavailable" }); }
        catch (SensorStoreException error)
        {
            return Results.Problem(statusCode: error.Failure switch
            {
                SensorStoreFailure.NotFound => 404,
                SensorStoreFailure.Conflict => 409,
                _ => 429
            }, title: error.Code);
        }
    }
}
