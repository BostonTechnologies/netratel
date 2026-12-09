using System.Security.Claims;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using NetRatel.API.Services.AgentDirectory;
using NetRatel.API.Services.Secrets;
using NetRatel.Infrastructure.Clients;
using NetRatel.Infrastructure.Identity;
using NetRatel.Infrastructure.Identity.Authorization;
using NetRatel.Infrastructure.Persistence;
using NetRatel.Shared.Contracts.Access;

namespace NetRatel.API.Endpoints.Auth;

public static partial class AccessAdministrationEndpoints
{
    private const int ResourcePageSize = 25;

    private static void MapResourceScopeOptions(RouteGroupBuilder group)
    {
        group.MapGet("/resource-options/{kind}", (AccessResourceKind kind, int tenantId, string? search, int? page,
            ClaimsPrincipal actor, NetRatelIdentityDbContext identity, OrchestratorDbContext app, IEffectiveAccessService access,
            [FromServices] ExecutionAccountService accounts, HttpContext http, CancellationToken ct) =>
            ResourceOptionsAsync(kind, tenantId, search, page ?? 1, null, actor, identity, app, access, accounts, http, ct))
            .RequireAuthorization("InteractiveAccount").Produces<AccessResourceOptionPage>();
        group.MapPost("/resource-options/{kind}/resolve", (AccessResourceKind kind, int tenantId, [FromBody] Guid[] ids,
            ClaimsPrincipal actor, NetRatelIdentityDbContext identity, OrchestratorDbContext app, IEffectiveAccessService access,
            [FromServices] ExecutionAccountService accounts, HttpContext http, CancellationToken ct) =>
            ResourceOptionsAsync(kind, tenantId, null, 1, ids, actor, identity, app, access, accounts, http, ct))
            .RequireAuthorization("InteractiveAccount").Produces<AccessResourceOptionPage>();
    }

    private static async Task<IResult> ResourceOptionsAsync(AccessResourceKind kind, int tenantId, string? search, int page,
        Guid[]? ids, ClaimsPrincipal actor, NetRatelIdentityDbContext identity, OrchestratorDbContext app,
        IEffectiveAccessService access, ExecutionAccountService accounts, HttpContext http, CancellationToken ct)
    {
        if (!Enum.IsDefined(kind) || tenantId <= 0 || search?.Length > 128 || page is < 1 or > 10000 ||
            ids is { Length: > AccessResourceScopeStorage.MaximumSelectedIds } || ids?.Contains(Guid.Empty) == true)
            return InvalidResourceScope();
        if (!await CanManageAssignmentsAsync(actor, null, tenantId, identity, access, ct).ConfigureAwait(false)) return Results.Forbid();
        if (!await app.Tenants.AsNoTracking().AnyAsync(tenant => tenant.Id == tenantId && tenant.DeletedAtUtc == null, ct).ConfigureAwait(false))
            return Results.NotFound();

        http.Response.Headers.CacheControl = "no-store";
        var limit = ids?.Length ?? ResourcePageSize;
        var skip = (page - 1) * ResourcePageSize;
        if (kind == AccessResourceKind.CredentialProfile)
            return await CredentialScopeOptionsAsync(tenantId, search, ids, skip, limit, actor, access, accounts, ct).ConfigureAwait(false);

        var permission = kind == AccessResourceKind.Client ? NetRatelPermissions.ClientRead : NetRatelPermissions.SensorRead;
        var allowed = await access.GetAuthorizedResourceIdsAsync(actor, permission, tenantId, kind, ct).ConfigureAwait(false);
        if (kind == AccessResourceKind.Client)
        {
            var query = AgentDirectorySearch.Current(AgentDirectorySearch.MatchingAgents(app, search, [tenantId]));
            if (allowed is not null) query = query.Where(agent => allowed.Contains(agent.Id));
            if (ids is not null) query = query.Where(agent => ids.Contains(agent.Id));
            var count = await query.CountAsync(ct).ConfigureAwait(false);
            var rows = await query.OrderBy(agent => agent.FriendlyName ?? agent.Name).ThenBy(agent => agent.Id).Skip(skip).Take(limit)
                .Select(agent => new { agent.Id, agent.FriendlyName, agent.Name, agent.DeviceInfoJson }).ToArrayAsync(ct).ConfigureAwait(false);
            return Results.Ok(new AccessResourceOptionPage(rows.Select(agent =>
            {
                var device = ClientDirectoryIdentity.Parse(agent.DeviceInfoJson);
                return new AccessResourceOption(agent.Id, agent.FriendlyName ?? agent.Name ?? device.HostName ?? agent.Id.ToString("D"),
                    device.OperatingSystem, device.HostName, device.OperatingSystem);
            }).ToArray(), count));
        }

        var sensors = app.Sensors.AsNoTracking().Where(sensor => sensor.TenantId == tenantId && sensor.RetiredAtUtc == null);
        if (allowed is not null) sensors = sensors.Where(sensor => allowed.Contains(sensor.SensorId));
        if (ids is not null) sensors = sensors.Where(sensor => ids.Contains(sensor.SensorId));
        if (!string.IsNullOrWhiteSpace(search)) sensors = sensors.Where(sensor => sensor.Name.ToLower().Contains(search.Trim().ToLower()));
        var total = await sensors.CountAsync(ct).ConfigureAwait(false);
        var selected = await sensors.OrderBy(sensor => sensor.Name).ThenBy(sensor => sensor.SensorId).Skip(skip).Take(limit)
            .Select(sensor => new { sensor.SensorId, sensor.Name, sensor.Kind, sensor.SourceKind }).ToArrayAsync(ct).ConfigureAwait(false);
        return Results.Ok(new AccessResourceOptionPage(selected.Select(sensor => new AccessResourceOption(sensor.SensorId,
            sensor.Name, $"{sensor.Kind} · {sensor.SourceKind}")).ToArray(), total));
    }

    private static async Task<IResult> CredentialScopeOptionsAsync(int tenantId, string? search, Guid[]? ids, int skip, int limit,
        ClaimsPrincipal actor, IEffectiveAccessService access, ExecutionAccountService accounts, CancellationToken ct)
    {
        var canManage = await access.AuthorizeAsync(actor, NetRatelPermissions.CredentialProfileManagement, tenantId, ct).ConfigureAwait(false);
        if (!canManage && !await accounts.IsAllowedAsync(actor, tenantId, ct).ConfigureAwait(false)) return Results.Forbid();

        var clients = await access.GetAuthorizedResourceIdsAsync(actor, NetRatelPermissions.ClientRead, tenantId,
            AccessResourceKind.Client, ct).ConfigureAwait(false);
        var eligible = (await accounts.ListAsync(tenantId, null, forTerminal: null, ct).ConfigureAwait(false))
            .Where(profile => (ids is null || ids.Contains(profile.Id)) &&
                (clients is null || profile.AgentIds.Any(clients.Contains)) &&
                (string.IsNullOrWhiteSpace(search) || profile.DisplayName.Contains(search.Trim(), StringComparison.OrdinalIgnoreCase)))
            .OrderBy(profile => profile.DisplayName, StringComparer.OrdinalIgnoreCase).ThenBy(profile => profile.Id).ToArray();
        return Results.Ok(new AccessResourceOptionPage(eligible.Skip(skip).Take(limit).Select(profile => new AccessResourceOption(
            profile.Id, profile.DisplayName, $"{(profile.Mode == NetRatel.Shared.Contracts.Secrets.ExecutionIdentityMode.WindowsPassword ? "Windows account" : "Unix account")} · " +
            $"{(clients is null ? profile.AgentIds.Length : profile.AgentIds.Count(clients.Contains))} eligible clients")).ToArray(), eligible.Length));
    }

    private static async Task<bool> ValidResourceScopeAsync(AccessResourceScope? scope, int? tenantId,
        OrchestratorDbContext app, CancellationToken ct)
    {
        if (scope is null) return true;
        if (tenantId is not > 0 || !AccessResourceScopeStorage.IsValid(scope)) return false;

        var clients = SelectedIds(scope.Clients);
        if (clients.Length > 0 && clients.Length != await app.Agents.CountAsync(agent => agent.TenantId == tenantId &&
                clients.Contains(agent.Id) && agent.DeletedAtUtc == null && agent.RevokedAtUtc == null && agent.SupersededAtUtc == null, ct)
                .ConfigureAwait(false)) return false;
        var sensors = SelectedIds(scope.Sensors);
        if (sensors.Length > 0 && sensors.Length != await app.Sensors.CountAsync(sensor => sensor.TenantId == tenantId &&
                sensors.Contains(sensor.SensorId) && sensor.RetiredAtUtc == null, ct).ConfigureAwait(false)) return false;
        var credentials = SelectedIds(scope.CredentialProfiles);
        return credentials.Length == 0 || credentials.Length == await app.CredentialProfiles.CountAsync(profile =>
            profile.TenantId == tenantId && credentials.Contains(profile.Id), ct).ConfigureAwait(false);
    }

    private static Guid[] SelectedIds(AccessResourceSelection? selection) =>
        selection?.Mode == AccessResourceMode.Selected ? (selection.Ids ?? []).Distinct().ToArray() : [];

    private static async Task<bool> CanDelegateResourcesAsync(ClaimsPrincipal actor, IEffectiveAccessService access,
        int? tenantId, AccessResourceScope? scope, CancellationToken ct)
    {
        if (scope is null) return true;
        if (tenantId is not int tenant || !AccessResourceScopeStorage.IsValid(scope)) return false;
        if (await IsInstanceAdministratorAsync(actor, access, ct).ConfigureAwait(false)) return true;
        foreach (var kind in new[] { AccessResourceKind.Client, AccessResourceKind.Sensor, AccessResourceKind.CredentialProfile })
        {
            var selection = scope.For(kind);
            var selected = SelectedIds(selection);
            if (selection?.Mode != AccessResourceMode.All && selected.Length == 0) continue;
            if (kind == AccessResourceKind.CredentialProfile)
            {
                if (!await access.AuthorizeAsync(actor, NetRatelPermissions.CredentialProfileManagement, tenant, ct).ConfigureAwait(false) &&
                    (!await access.AuthorizeAsync(actor, NetRatelPermissions.RunAs, tenant, ct).ConfigureAwait(false) ||
                     !await access.AuthorizeAsync(actor, NetRatelPermissions.SecretUse, tenant, ct).ConfigureAwait(false)))
                    return false;
                continue;
            }
            var permission = kind == AccessResourceKind.Client ? NetRatelPermissions.ClientRead : NetRatelPermissions.SensorRead;
            var allowed = await access.GetAuthorizedResourceIdsAsync(actor, permission, tenant, kind, ct).ConfigureAwait(false);
            if (allowed is not null && (selection!.Mode == AccessResourceMode.All || selected.Except(allowed).Any())) return false;
        }
        return true;
    }

    private static IResult InvalidResourceScope() => Results.ValidationProblem(new Dictionary<string, string[]>
    {
        ["resourceScope"] = ["Choose valid resource selections owned by this tenant."]
    });

    private static Task MarkResourceRestrictedAsync(NetRatelIdentityDbContext identity, IQueryable<string> principalIds, CancellationToken ct) =>
        identity.ApplicationPrincipals.Where(principal => !principal.RequiresResourceAuthorization && principalIds.Contains(principal.Id))
            .ExecuteUpdateAsync(setters => setters.SetProperty(principal => principal.RequiresResourceAuthorization, true), ct);

    private static Task MarkResourceRestrictedAsync(NetRatelIdentityDbContext identity, string principalId, CancellationToken ct) =>
        MarkResourceRestrictedAsync(identity, identity.ApplicationPrincipals.Where(principal => principal.Id == principalId).Select(principal => principal.Id), ct);
}
