using System;
using System.Linq;
using Microsoft.EntityFrameworkCore;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using System.Security.Cryptography;
using System.Text;
using NetRatel.API.Security.Authorization;
using NetRatel.Application.Events;
using NetRatel.Application.Scripts;
using NetRatel.Shared.Contracts.Scripts;
using NetRatel.Infrastructure.Identity.Authorization;
using NetRatel.Infrastructure.Persistence;

namespace NetRatel.API.Endpoints;

public static partial class ScriptEndpoints
{
    public static IEndpointRouteBuilder MapScriptEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/v1/script-library")
            .WithTags("Script Library")
            .RequireAuthorization(ScriptLibraryAuthorization.PolicyName);

        group.AddEndpointFilter(async (context, next) =>
        {
            try { return await next(context); }
            catch (Exception exception) when (exception is ScriptSourceConcurrencyException or DbUpdateConcurrencyException)
            { return Results.Conflict(new { code = "script_source_revision_conflict", remediation = "Reload the script before editing." }); }
            catch (ScriptSourceInUseException)
            { return Results.Conflict(new { code = "script_source_in_use", remediation = "Remove job definition references before deletion." }); }
            catch (ScriptLibraryCollisionException exception)
            { return Results.Conflict(new { code = "script_library_path_conflict", remediation = exception.Message }); }
            catch (ArgumentException exception)
            { return Results.BadRequest(new { code = "invalid_script_library_input", remediation = exception.Message }); }
        });

        group.MapGet("/scopes", async (HttpContext http, IEffectiveAccessService access, OrchestratorDbContext db, CancellationToken ct) =>
        {
            var write = await ScriptLibraryAuthorization.WriteAsync(http.User, access, ct);
            var read = await ScriptLibraryAuthorization.ReadAsync(http.User, access, write, ct);
            var tenants = db.Tenants.AsNoTracking();
            if (read.TenantIds is { } tenantIds) tenants = tenants.Where(tenant => tenantIds.Contains(tenant.Id));
            var available = await tenants.OrderBy(tenant => tenant.Name).ThenBy(tenant => tenant.Id)
                .Select(tenant => new { tenant.Id, tenant.Name }).ToArrayAsync(ct);
            return Results.Ok(new ScriptLibraryAccess(read.IncludeShared, write.IncludeShared, read.TenantIds is null,
                available.Select(tenant => new ScriptLibraryTenant(tenant.Id, tenant.Name, write.Contains(tenant.Id))).ToArray()));
        });

        group.MapGet("/", async (HttpContext http, IEffectiveAccessService access, IScriptService scripts,
            string? scope, int? tenantId, bool? includeShared, bool? metadataOnly, long? afterId, int? limit, CancellationToken ct) =>
        {
            var write = await ScriptLibraryAuthorization.WriteAsync(http.User, access, ct);
            var read = await ScriptLibraryAuthorization.ReadAsync(http.User, access, write, ct);
            if (scope is null or "shared" && tenantId is null)
                read = new(read.IncludeShared, []);
            else if (scope == "tenant" && tenantId is > 0)
            {
                if (!read.Contains(tenantId)) return Results.NotFound();
                read = new(read.IncludeShared && includeShared == true, [tenantId.Value]);
            }
            else if (scope != "all" || tenantId is not null)
                return Results.BadRequest(new { code = "script_library_scope_invalid" });

            var rows = await scripts.ListLibraryAsync(read, afterId ?? 0, limit, ct);
            return Results.Ok(rows.Select(script => MapResponse(script, write, metadataOnly != true)));
        });

        group.MapGet("/{id:long}", async (ulong id, HttpContext http, IEffectiveAccessService access, IScriptService scripts, CancellationToken ct) =>
        {
            var write = await ScriptLibraryAuthorization.WriteAsync(http.User, access, ct);
            var read = await ScriptLibraryAuthorization.ReadAsync(http.User, access, write, ct);
            var script = await scripts.GetLibraryScriptAsync(id, read, ct);
            return script is null ? Results.NotFound() : Results.Ok(MapResponse(script, write));
        });

        group.MapGet("/{id:long}/params", async (ulong id, HttpContext http, IEffectiveAccessService access, IScriptService scripts, CancellationToken ct) =>
        {
            var write = await ScriptLibraryAuthorization.WriteAsync(http.User, access, ct);
            var read = await ScriptLibraryAuthorization.ReadAsync(http.User, access, write, ct);
            if (await scripts.GetLibraryScriptAsync(id, read, ct) is null) return Results.NotFound();
            return Results.Ok(await scripts.GetParamsAsync(id, ct));
        });

        group.MapPost("/validate", async (ValidateScriptSourceRequest request, int? tenantId, HttpContext http,
            IEffectiveAccessService access, CancellationToken ct) =>
        {
            var write = await ScriptLibraryAuthorization.WriteAsync(http.User, access, ct);
            return write.Contains(tenantId) && tenantId is not <= 0 ? ValidateSource(request, http.TraceIdentifier) : Results.Forbid();
        });

        group.MapPost("/{id:long}/parse-manifest", async (ulong id, HttpContext ctx, IEffectiveAccessService access, IScriptService scripts, CancellationToken ct) =>
        {
            var write = await ScriptLibraryAuthorization.WriteAsync(ctx.User, access, ct);
            if (await scripts.GetLibraryScriptAsync(id, write, ct) is null) return Results.NotFound();
            string? manifestRaw = null;
            long? expectedSourceRevision = null;
            if (ctx.Request.ContentLength > 0)
            {
                using var doc = await System.Text.Json.JsonDocument.ParseAsync(ctx.Request.Body);
                if (doc.RootElement.TryGetProperty("manifestRaw", out var mr) && mr.ValueKind != System.Text.Json.JsonValueKind.Null)
                    manifestRaw = mr.GetString();
                if (doc.RootElement.TryGetProperty("expectedSourceRevision", out var revision) && revision.ValueKind == System.Text.Json.JsonValueKind.Number && revision.TryGetInt64(out var number))
                    expectedSourceRevision = number;
            }

            if (expectedSourceRevision is not > 0) return RevisionRequired();
            var script = await scripts.ParseManifestAsync(id, manifestRaw, expectedSourceRevision.Value, ct);
            if (script is null)
            {
                return Results.NotFound();
            }

            return Results.NoContent();
        });

        group.MapPost("/", async (
            [FromBody] CreateScriptRequest request,
            HttpContext http, IEffectiveAccessService access, IScriptService scripts,
            IEventRecorder events,
            ICorrelationContext correlation,
            CancellationToken ct) =>
        {
            if (!ValidScope(request)) return Results.BadRequest(new { code = "script_library_scope_invalid" });
            var write = await ScriptLibraryAuthorization.WriteAsync(http.User, access, ct);
            if (!write.Contains(request.TenantId)) return Results.Forbid();
            var created = await scripts.CreateAsync(new CreateScriptCommand(
                request.Name,
                ScriptLibraryPlacement.NormalizeFolder(request.FolderPath),
                request.Description,
                request.Content,
                request.ScriptType ?? string.Empty,
                ManifestRaw: null) { TenantId = request.TenantId }, ct);

            await events.RecordAsync(new DomainEvent
            {
                EventType = NetRatelEventTypes.Script.Created,
                Source = "Orchestration",
                CorrelationId = correlation.GetOrCreate(),
                TenantId = created.TenantId?.ToString(),
                EntityId = created.Id.ToString(),
                Severity = "Info",
                Message = $"Script {created.Id} created.",
                Payload = new ScriptChangedPayload(created.Id, created.Name, created.ScriptType, Actor: null)
            }, ct);
            return Results.Ok(new { id = created.Id, sourceRevision = created.SourceRevision });
        });

        group.MapPost("/{id:long}/copy-to-tenant", async (ulong id, CopySharedScriptRequest request,
            HttpContext http, IEffectiveAccessService access, IScriptService scripts, IEventRecorder events, ICorrelationContext correlation, CancellationToken ct) =>
        {
            if (request.ExpectedSourceRevision <= 0) return RevisionRequired();
            if (request.TenantId <= 0) return Results.BadRequest(new { code = "script_library_scope_invalid" });
            var write = await ScriptLibraryAuthorization.WriteAsync(http.User, access, ct);
            if (!write.Contains(request.TenantId)) return Results.Forbid();
            var read = await ScriptLibraryAuthorization.ReadAsync(http.User, access, write, ct);
            if (!read.IncludeShared) return Results.NotFound();
            var copy = await scripts.CopySharedAsync(id, request.TenantId, request.ExpectedSourceRevision, request.Name, request.FolderPath, ct);
            if (copy is null) return Results.NotFound();
            await events.RecordAsync(new DomainEvent
            {
                EventType = NetRatelEventTypes.Script.Created,
                Source = "Orchestration",
                CorrelationId = correlation.GetOrCreate(),
                TenantId = copy.TenantId?.ToString(),
                EntityId = copy.Id.ToString(),
                Severity = "Info",
                Message = $"Script {copy.Id} copied into its tenant library.",
                Payload = new { ScriptId = copy.Id, SharedSourceId = id }
            }, ct);
            return Results.Created($"/api/v1/script-library/{copy.Id}", MapResponse(copy, write));
        });

        group.MapPut("/{id:long}", async (
            ulong id,
            [FromBody] UpdateScriptRequest request,
            HttpContext http, IEffectiveAccessService access, IScriptService scripts,
            IEventRecorder events,
            ICorrelationContext correlation,
            CancellationToken ct) =>
        {
            if (request.ExpectedSourceRevision is not > 0) return RevisionRequired();
            var write = await ScriptLibraryAuthorization.WriteAsync(http.User, access, ct);
            var before = await scripts.GetLibraryScriptAsync(id, write, ct);
            if (before is null)
            {
                return Results.NotFound();
            }

            var after = await scripts.UpdateAsync(new UpdateScriptCommand(
                id,
                request.Name,
                request.FolderPath is null ? null : ScriptLibraryPlacement.NormalizeFolder(request.FolderPath),
                request.Description,
                request.Content,
                request.ScriptType is null ? null : NormalizeScriptType(request.ScriptType),
                ManifestRaw: null, ExpectedSourceRevision: request.ExpectedSourceRevision), ct);

            if (after is null)
            {
                return Results.NotFound();
            }

            var changed = !string.Equals(before.Name, after.Name, StringComparison.Ordinal) ||
                          !string.Equals(before.FolderPath, after.FolderPath, StringComparison.Ordinal) ||
                          !string.Equals(before.Description, after.Description, StringComparison.Ordinal) ||
                          !string.Equals(before.Content, after.Content, StringComparison.Ordinal) ||
                          !string.Equals(before.ScriptType, after.ScriptType, StringComparison.Ordinal);

            if (changed)
            {
                await events.RecordAsync(new DomainEvent
                {
                    EventType = NetRatelEventTypes.Script.Updated,
                    Source = "Orchestration",
                    CorrelationId = correlation.GetOrCreate(),
                    TenantId = after.TenantId?.ToString(),
                    EntityId = after.Id.ToString(),
                    Severity = "Info",
                    Message = $"Script {after.Id} updated.",
                    Payload = new ScriptChangedPayload(after.Id, after.Name, after.ScriptType, Actor: null)
                }, ct);
            }

            return Results.Ok(new { id = after.Id, sourceRevision = after.SourceRevision });
        });

        group.MapDelete("/{id:long}", async (
            ulong id, long? expectedSourceRevision,
            HttpContext http, IEffectiveAccessService access, IScriptService scripts,
            IEventRecorder events,
            ICorrelationContext correlation,
            CancellationToken ct) =>
        {
            if (expectedSourceRevision is not > 0) return RevisionRequired();
            var write = await ScriptLibraryAuthorization.WriteAsync(http.User, access, ct);
            if (await scripts.GetLibraryScriptAsync(id, write, ct) is null) return Results.NotFound();
            var existing = await scripts.DeleteAsync(id, expectedSourceRevision.Value, ct);
            if (existing is null)
            {
                return Results.NotFound();
            }

            await events.RecordAsync(new DomainEvent
            {
                EventType = NetRatelEventTypes.Script.Deleted,
                Source = "Orchestration",
                CorrelationId = correlation.GetOrCreate(),
                TenantId = existing.TenantId?.ToString(),
                EntityId = id.ToString(),
                Severity = "Warning",
                Message = $"Script {id} deleted.",
                Payload = new ScriptChangedPayload(id, existing.Name, existing.ScriptType, Actor: null)
            }, ct);
            return Results.Accepted();
        });

        return app;
    }

    private static IResult RevisionRequired() => Results.Json(new
    {
        code = "script_source_revision_required",
        remediation = "Read the script and supply its observed sourceRevision."
    }, statusCode: StatusCodes.Status428PreconditionRequired);

    private static bool ValidScope(CreateScriptRequest request) => request.Scope switch
    {
        null or ScriptDefinitionScope.Shared => request.TenantId is null,
        ScriptDefinitionScope.Tenant => request.TenantId is > 0,
        _ => false
    };

    internal static ScriptResponse MapResponse(ScriptInfo script, ScriptLibraryQuery write, bool includeContent = true) =>
        new(script.Id, script.Name, script.FolderPath, script.Description, includeContent ? script.Content : string.Empty,
            script.ScriptType, script.CreatedAtUtc, script.UpdatedAtUtc, script.SourceRevision)
        {
            TenantId = script.TenantId,
            Scope = script.TenantId is null ? ScriptDefinitionScope.Shared : ScriptDefinitionScope.Tenant,
            CanWrite = write.Contains(script.TenantId),
            ContentHash = includeContent ? Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(script.Content))) : null
        };

    private static string NormalizeScriptType(string? scriptType)
    {
        if (string.IsNullOrWhiteSpace(scriptType))
        {
            return "plaintext";
        }

        return scriptType.Trim();
    }
}
