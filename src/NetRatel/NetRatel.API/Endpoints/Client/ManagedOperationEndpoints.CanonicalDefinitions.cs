using System.Globalization;
using System.Text.Json;
using NetRatel.API.Security.Authorization;
using NetRatel.Application.Scripts;
using NetRatel.Infrastructure.Identity.Authorization;
using NetRatel.Infrastructure.Persistence;
using NetRatel.Shared.Contracts.Jobs;
using NetRatel.Shared.Contracts.Scripts;
using NetRatel.Shared.Operations;

namespace NetRatel.API.Endpoints.Client;

public static partial class ManagedOperationEndpoints
{
    private static async Task<IResult> CanonicalScriptsAsync(ManagedOperationDescriptor operation, JsonElement request,
        HttpContext http, ManagedOperationAdmissionResult? admitted, CancellationToken ct)
    {
        var tenantId = operation.ControlPlane ? (int?)null : request.GetProperty("tenantId").GetInt32();
        var services = http.RequestServices;
        var scripts = services.GetRequiredService<IScriptService>();
        var access = services.GetRequiredService<IEffectiveAccessService>();
        var write = await ScriptLibraryAuthorization.WriteAsync(http.User, access, ct);
        if (!write.Contains(tenantId)) return Results.Forbid();
        var scope = tenantId is { } tenant ? new ScriptLibraryQuery(false, [tenant]) : ScriptLibraryQuery.Shared;

        switch (operation.Operation)
        {
            case "shared_list" or "tenant_list":
                var list = Data<ScriptLibraryListRequest>(request);
                if (list.Limit is < 1 or > 100 || !long.TryParse(list.AfterId ?? "0", NumberStyles.None, CultureInfo.InvariantCulture, out var afterId))
                    return Invalid("Use an optional decimal afterId cursor and limit between 1 and 100.");
                var sources = await scripts.ListLibraryAsync(scope, afterId, list.Limit, ct);
                return Results.Ok(sources.Select(source => ScriptEndpoints.MapResponse(source, write, includeContent: false)).ToArray());
            case "shared_get" or "tenant_get":
                if (!TryDefinitionId(Data<ScriptLibraryReadRequest>(request).ScriptId, out var scriptId)) return NotFoundDefinition();
                var script = await scripts.GetLibraryScriptAsync(scriptId, scope, ct);
                return script is null ? NotFoundDefinition() : Results.Ok(ScriptEndpoints.MapResponse(script, write));
            case "shared_validate" or "tenant_validate":
                return ScriptEndpoints.ValidateSource(Data<ValidateScriptSourceRequest>(request), admitted?.Decision?.Request.CorrelationId ?? http.TraceIdentifier);
            default:
                throw new InvalidOperationException("Unmapped canonical script operation.");
        }
    }

    private static async Task<IResult> CanonicalJobsAsync(ManagedOperationDescriptor operation, JsonElement request,
        HttpContext http, CancellationToken ct)
    {
        var tenantId = operation.ControlPlane ? (int?)null : request.GetProperty("tenantId").GetInt32();
        var db = http.RequestServices.GetRequiredService<OrchestratorDbContext>();
        var access = http.RequestServices.GetRequiredService<IEffectiveAccessService>();
        if (operation.Operation is "definition_list" or "definition_list_accessible")
        {
            var query = Data<JobDefinitionQuery>(request);
            return await JobEndpoints.QueryDefinitionPageAsync(http, db, access, tenantId, query.Search, query.Environment, query.Page,
                query.PageSize, canonicalOnly: true, ct);
        }
        return tenantId is { } tenant && TryDefinitionId(Data<JobDefinitionReadRequest>(request).JobId, out var jobId)
            ? await JobEndpoints.ReadCanonicalDefinitionAsync(jobId, tenant, operation.Operation == "definition_details", http, db, access, ct)
            : NotFoundDefinition();
    }

    private static bool TryDefinitionId(string id, out ulong parsed) =>
        ulong.TryParse(id, NumberStyles.None, CultureInfo.InvariantCulture, out parsed) && parsed is > 0 and <= long.MaxValue;

    private static IResult NotFoundDefinition() => Results.NotFound(new { code = "definition_not_found" });
}
