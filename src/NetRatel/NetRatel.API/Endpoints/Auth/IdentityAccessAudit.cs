using System.Text.Json;
using NetRatel.Infrastructure.Identity;

namespace NetRatel.API.Endpoints.Auth;

internal static class IdentityAccessAudit
{
    public static void Record(NetRatelIdentityDbContext db, HttpContext http, TimeProvider clock, string targetId,
        int? tenantId, string action, object? before, object? after, long revision, string? reason = null,
        string? actorPrincipalId = null)
    {
        db.IdentityAccessAuditEvents.Add(new()
        {
            ActorPrincipalId = actorPrincipalId ?? http.User.FindFirst("netratel_principal_id")?.Value,
            TargetId = targetId,
            TenantId = tenantId,
            Action = action,
            Before = before is null ? null : JsonSerializer.Serialize(before),
            After = after is null ? null : JsonSerializer.Serialize(after),
            Revision = revision,
            OccurredAtUtc = clock.GetUtcNow(),
            Reason = reason?.Trim()
        });
    }
}
