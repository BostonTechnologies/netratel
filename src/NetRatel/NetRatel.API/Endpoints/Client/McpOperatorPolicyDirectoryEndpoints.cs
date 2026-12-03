using System.Security.Claims;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.AspNetCore.Mvc;
using NetRatel.API.Services.Jobs;
using NetRatel.Application.Jobs;
using NetRatel.Application.Operations;
using NetRatel.Infrastructure.Identity;
using NetRatel.Infrastructure.Identity.Authorization;
using NetRatel.Infrastructure.Persistence;
using NetRatel.Infrastructure.ServiceIdentity;
using NetRatel.Infrastructure.Services;
using NetRatel.Shared.Operations;
using NetRatel.Shared.Contracts.Jobs;

namespace NetRatel.API.Endpoints.Client;

public static class McpOperatorPolicyDirectoryEndpoints
{
    public static void MapPolicyDirectory(this RouteGroupBuilder group)
    {
        var clients = group.MapGroup("/directory/{tenantId:int}/clients").RequireAuthorization("InteractiveAccount");
        clients.MapGet("", (int tenantId, string? search, int? page, int? pageSize, HttpContext http,
            [FromServices] JobTargetApiService nodes, CancellationToken ct) =>
            ReadClientDirectoryAsync(http, () => nodes.ReadNodesAsync(tenantId, search, page ?? 1, pageSize ?? 25, null, ct)))
            .Produces<JobNodePageDto>().ProducesProblem(StatusCodes.Status400BadRequest);
        clients.MapPost("/identities", (int tenantId, [FromBody] IReadOnlyList<Guid> ids, HttpContext http,
            [FromServices] IJobNodeDirectory nodes, CancellationToken ct) =>
            ReadClientDirectoryAsync(http, () =>
            {
                if (ids.Count > 100 || ids.Any(id => id == Guid.Empty))
                    throw new JobTargetValidationException("target_identity_batch_invalid", "Select up to 100 exact client identities.");
                return nodes.ReadAsync(tenantId, ids.ToHashSet(), true, ct);
            })).Produces<IReadOnlyList<JobNodeInventoryDto>>().ProducesProblem(StatusCodes.Status400BadRequest);
        group.MapGet("/directory/{tenantId:int}/tags", (int tenantId, string? search, HttpContext http,
            [FromServices] OrchestratorDbContext db, CancellationToken ct) => ReadClientDirectoryAsync(http, async () =>
        {
            if (tenantId <= 0 || search?.Length > 128)
                throw new JobTargetValidationException("target_tag_search_invalid", "Select a tenant and enter up to 128 search characters.");
            var profiles = await db.McpOperatorTargetProfiles.AsNoTracking().Where(profile => profile.TenantId == tenantId)
                .OrderBy(profile => profile.AgentId).Take(JobNodeFilterEvaluator.MaximumCandidates + 1)
                .ToArrayAsync(ct).ConfigureAwait(false);
            if (profiles.Length > JobNodeFilterEvaluator.MaximumCandidates)
                throw new JobTargetValidationException("target_inventory_capacity_exceeded", "The tenant exceeds the policy tag directory capacity.");
            var query = search?.Trim() ?? "";
            return profiles.SelectMany(profile => McpOperatorTargetFacts.Read(tenantId, profile.AgentId, profile).Tags?.AsEnumerable() ?? [])
                .Where(tag => tag.Contains(query, StringComparison.OrdinalIgnoreCase))
                .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).Take(100).ToArray();
        })).RequireAuthorization("InteractiveAccount").Produces<string[]>().ProducesProblem(StatusCodes.Status400BadRequest);

        group.MapGet("/directory", async (string? search, int? tenantId, HttpContext http,
            [FromServices] OrchestratorDbContext db, [FromServices] NetRatelIdentityDbContext identity, CancellationToken ct) =>
        {
            if ((search?.Length ?? 0) > 100 || tenantId < 0) return Results.BadRequest();
            http.Response.Headers.CacheControl = "no-store";
            var query = search?.Trim() ?? "";
            var tenants = await db.Tenants.AsNoTracking().Where(t => query == "" || t.Name.Contains(query))
                .OrderBy(t => t.Name).Take(101).Select(t => new McpPolicyTenant(t.Id, t.Name)).ToArrayAsync(ct);
            var clients = tenantId is > 0 ? await db.Agents.AsNoTracking().Where(a => a.TenantId == tenantId && a.DeletedAtUtc == null &&
                (query == "" || (a.FriendlyName ?? a.Name ?? "").Contains(query))).OrderBy(a => a.FriendlyName ?? a.Name)
                .Take(101).Select(a => new McpPolicyClient(a.Id, a.TenantId, a.FriendlyName ?? a.Name ?? "Unnamed client")).ToArrayAsync(ct) : [];
            var principals = new List<McpPolicyPrincipal>();
            var credentials = await identity.IntegrationCredentials.AsNoTracking().Where(c => query == "" || c.Name.Contains(query) || c.Id.Contains(query))
                .OrderBy(c => c.Name).Take(101).Select(c => new { c.Id, c.Name, c.Purpose, c.RevokedAtUtc, c.ExpiresAtUtc }).ToArrayAsync(ct);
            principals.AddRange(credentials.Take(100).Select(c => new McpPolicyPrincipal(McpOperatorPrincipalSelectorKind.OAuthClientId,
                c.Id, c.Name, $"{c.Purpose} · {(c.RevokedAtUtc is not null ? "Revoked" : c.ExpiresAtUtc <= DateTimeOffset.UtcNow ? "Expired" : "Active")} · {c.Id[..8]}")));
            var users = await identity.Users.AsNoTracking().Where(u => query == "" || (u.DisplayName ?? u.UserName ?? "").Contains(query) || u.PrincipalId.Contains(query))
                .OrderBy(u => u.DisplayName ?? u.UserName).Take(101).Select(u => new { u.PrincipalId, u.DisplayName, u.UserName, u.IsEnabled }).ToArrayAsync(ct);
            principals.AddRange(users.Take(100).Select(u => new McpPolicyPrincipal(McpOperatorPrincipalSelectorKind.OAuthSubject,
                u.PrincipalId, u.DisplayName ?? u.UserName ?? "Account", $"{(u.IsEnabled ? "Enabled" : "Disabled")} · {u.PrincipalId[..8]}")));
            var services = await db.Set<ServicePrincipalRegistration>().AsNoTracking().Where(s => query == "" || s.Name.Contains(query) || s.ClientId.Contains(query))
                .OrderBy(s => s.Name).Take(101).Select(s => new { s.ClientId, s.Name, s.Status }).ToArrayAsync(ct);
            principals.AddRange(services.Take(100).Select(s => new McpPolicyPrincipal(McpOperatorPrincipalSelectorKind.ServicePrincipal, s.ClientId, s.Name, s.Status)));
            var external = await identity.ApplicationPrincipals.AsNoTracking().Where(p => p.ExternalSubject != null && p.ExternalAuthorityExpiresAtUtc > DateTimeOffset.UtcNow && (query == "" || p.ExternalSubject.Contains(query) || (p.ExternalAuthorityClaimsJson ?? "").Contains(query)))
                .OrderBy(p => p.Id).Take(500).Select(p => new { p.ExternalSubject, p.ExternalAuthorityClaimsJson }).ToArrayAsync(ct);
            foreach (var entry in external)
            {
                var claims = JsonSerializer.Deserialize<ExternalAuthorityClaim[]>(entry.ExternalAuthorityClaimsJson ?? "[]") ?? [];
                var display = claims.FirstOrDefault(c => c.Type is "name" or "preferred_username" or "email" or ClaimTypes.Name)?.Value ?? entry.ExternalSubject!;
                principals.Add(new(McpOperatorPrincipalSelectorKind.OAuthSubject, entry.ExternalSubject!, display, "External subject"));
                foreach (var claim in claims.Where(c => c.Type is "groups" or "roles" or "role" or ClaimTypes.Role or "azp" or "appid"))
                    principals.Add(new(claim.Type == "groups" ? McpOperatorPrincipalSelectorKind.OidcGroup :
                        claim.Type is "azp" or "appid" ? McpOperatorPrincipalSelectorKind.OAuthClientId : McpOperatorPrincipalSelectorKind.MappedRole,
                        claim.Value, claim.Value, "Validated identity provider value"));
            }
            principals.AddRange(Enum.GetValues<McpOperationAccessScope>().SelectMany(McpOperationRoleRequirements.AnyOfRoles).Distinct()
                .Select(role => new McpPolicyPrincipal(McpOperatorPrincipalSelectorKind.MappedRole, role, role, "Published MCP role")));
            var tagsJson = tenantId is > 0 ? await db.McpOperatorTargetProfiles.AsNoTracking().Where(p => p.TenantId == tenantId)
                .OrderBy(p => p.AgentId).Take(500).Select(p => p.TagsJson).ToArrayAsync(ct) : [];
            var tags = tagsJson.SelectMany(json => JsonSerializer.Deserialize<string[]>(json) ?? []).Distinct().Where(t => t.Contains(query, StringComparison.OrdinalIgnoreCase)).Order().Take(100).ToArray();
            return Results.Ok(new McpPolicyDirectory(tenants.Take(100).ToArray(), clients.Take(100).ToArray(),
                principals.Where(p => query == "" || p.Name.Contains(query, StringComparison.OrdinalIgnoreCase) || p.Id.Contains(query, StringComparison.OrdinalIgnoreCase))
                    .DistinctBy(p => (p.Kind, p.Id)).OrderBy(p => p.Name).ToArray(), tags,
                tenants.Length > 100 || clients.Length > 100 || credentials.Length > 100 || users.Length > 100 || services.Length > 100 || external.Length == 500 || tagsJson.Length == 500));
        }).RequireAuthorization("InteractiveAccount");
    }

    private static async Task<IResult> ReadClientDirectoryAsync<T>(HttpContext http, Func<Task<T>> read)
    {
        http.Response.Headers.CacheControl = "no-store";
        try
        {
            return Results.Ok(await read().ConfigureAwait(false));
        }
        catch (JobTargetValidationException error)
        {
            return Results.Problem(statusCode: error.StatusCode, title: error.Code, detail: error.Message);
        }
    }
}
