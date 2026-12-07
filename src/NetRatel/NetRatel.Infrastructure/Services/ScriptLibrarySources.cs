using NetRatel.Application.Scripts;
using NetRatel.Infrastructure.Persistence;

namespace NetRatel.Infrastructure.Services;

public static class ScriptLibrarySources
{
    public static IQueryable<ScriptDefinition> CanonicalScripts(this OrchestratorDbContext db, ScriptLibraryQuery scope)
    {
        var records = db.Scripts.Where(script => (script.TenantId == null || db.Tenants.Any(tenant => tenant.Id == script.TenantId)) &&
            !db.McpOperatorScripts.Any(owner => owner.ScriptId == script.Id) &&
            !db.DevelopmentMcpScripts.Any(owner => owner.ScriptId == script.Id));
        return scope.TenantIds is { } tenants
            ? records.Where(script => script.TenantId.HasValue ? tenants.Contains(script.TenantId.Value) : scope.IncludeShared)
            : records.Where(script => script.TenantId.HasValue || scope.IncludeShared);
    }

    // Persisted references to older credential-owned scripts may still execute through their original tenant.
    // New canonical job references are admitted through CanonicalScripts instead.
    public static IQueryable<ScriptDefinition> ExecutionScripts(this OrchestratorDbContext db, int? tenantId) =>
        db.Scripts.Where(script => (script.TenantId == null || script.TenantId == tenantId) &&
            !db.McpOperatorScripts.Any(owner => owner.ScriptId == script.Id && (owner.TenantId != tenantId || owner.DeletedAtUtc != null)) &&
            !db.DevelopmentMcpScripts.Any(owner => owner.ScriptId == script.Id && (owner.TenantId != tenantId || owner.DeletedAtUtc != null)));
}
