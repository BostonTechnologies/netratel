using System.Globalization;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using Akka.Actor;
using Akka.Cluster;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using NetRatel.API.Security.Local;
using NetRatel.Akka.Configuration;
using NetRatel.Application.Presence;
using NetRatel.Application.RemoteSupport;
using NetRatel.Infrastructure.Identity;
using NetRatel.Infrastructure.Identity.Authorization;
using NetRatel.Infrastructure.Identity.Branding;
using NetRatel.Infrastructure.Persistence;
using NetRatel.Shared.Contracts.RemoteSupport;

namespace NetRatel.API.Services.RemoteSupport;

internal sealed record RemoteSupportV3Login(RemoteSupportV3Operator Operator, ClaimsPrincipal Principal, DateTimeOffset ExpiresAtUtc)
{
    public override string ToString() => nameof(RemoteSupportV3Login);
}

internal sealed class RemoteSupportV3Admission(
    IOptionsMonitor<RemoteSupportV3Policy> policy,
    IServiceScopeFactory scopeFactory,
    IClientPresenceRouter presence,
    IConfiguration configuration,
    TimeProvider clock,
    ILogger<RemoteSupportV3Admission> logger,
    NetRatelAkkaOptions? akkaOptions = null,
    ActorSystem? actorSystem = null)
{
    public bool Allows(int tenantId) => PolicyBlocker(tenantId) is null;

    public string? PolicyBlocker(int tenantId) => PolicyBlocker(tenantId, policy.CurrentValue);

    private string? PolicyBlocker(int tenantId, RemoteSupportV3Policy current)
    {
        if (!current.Enabled) return "server_disabled";
        if (!current.Allows(tenantId)) return "tenant_disabled";
        if ((!current.SingleReplicaViewOnly && !current.SingleReplicaAttendedControl) ||
            (akkaOptions?.Cluster.IsClustered == true &&
             (actorSystem is null || Cluster.Get(actorSystem).State.Members.Count > 1)))
            return "unsupported_topology";
        return RemoteSupportV3Protocol.ParseHttpsOrigin(current.ViewerOrigin) is null ? "invalid_viewer_origin" : null;
    }

    public void LogBlocker(ClientKey client, string reason) =>
        logger.LogDebug("Remote Support V3 readiness blocked for tenant {TenantId}, agent {AgentId}. Reason={ReadinessCode}",
            client.TenantId, client.AgentId, reason);

    public bool AllowsOrigin(string origin) =>
        RemoteSupportV3Protocol.ParseHttpsOrigin(origin) is { } candidate &&
        candidate.Equals(RemoteSupportV3Protocol.ParseHttpsOrigin(policy.CurrentValue.ViewerOrigin));

    public Task<ClientPresenceSnapshot> GetPresenceAsync(ClientKey client, CancellationToken ct) =>
        presence.GetSnapshotAsync(client, ct);

    public static bool Matches(ClientPresenceSnapshot snapshot, RemoteSupportV3Agent agent) =>
        snapshot.IsAuthoritative && snapshot.Status == ClientPresenceStatus.Online &&
        snapshot.ConnectionId == agent.ConnectionId && snapshot.ConnectionEpoch == agent.ConnectionEpoch &&
        RemoteSupportV3Readiness.ClientBlocker(snapshot.Capabilities) is null;

    public async Task<RemoteSupportV3Login?> ReadLoginAsync(HttpContext http)
    {
        var principal = http.User;
        if (principal.Identity?.IsAuthenticated != true)
            return null;

        if (principal.HasClaim("auth_mode", "local") &&
            principal.FindFirstValue(ClaimTypes.NameIdentifier) is { Length: > 0 } localSubject)
        {
            var local = await http.AuthenticateAsync(LocalAuthenticationOptions.Scheme).ConfigureAwait(false);
            var cookieName = LocalAuthenticationOptions.FromConfiguration(configuration).CookieName;
            if (!local.Succeeded || local.Properties?.ExpiresUtc is not { } expiration ||
                expiration <= clock.GetUtcNow() || !http.Request.Cookies.TryGetValue(cookieName, out var cookie) ||
                string.IsNullOrWhiteSpace(cookie))
                return null;

            // Store a digest of the authenticated session binding. This also binds
            // existing local login tickets issued before the V3 routes shipped.
            var loginSession = Hash(localSubject, cookie);
            return new(new(localSubject, loginSession), principal, expiration);
        }

        var oidc = principal.Identities.FirstOrDefault(identity => identity.IsAuthenticated && identity.AuthenticationType == "Oidc");
        var subject = oidc?.FindFirst("sub")?.Value ?? oidc?.FindFirst(ClaimTypes.NameIdentifier)?.Value;
        var issuer = oidc?.FindFirst("iss")?.Value;
        var sessionId = oidc?.FindFirst("sid")?.Value ?? oidc?.FindFirst("jti")?.Value;
        if (oidc is null || string.IsNullOrWhiteSpace(subject) || string.IsNullOrWhiteSpace(issuer) ||
            string.IsNullOrWhiteSpace(sessionId) ||
            !long.TryParse(oidc.FindFirst("exp")?.Value, NumberStyles.None, CultureInfo.InvariantCulture, out var seconds) ||
            seconds <= clock.GetUtcNow().ToUnixTimeSeconds() || seconds > DateTimeOffset.MaxValue.ToUnixTimeSeconds())
            return null;

        return new(new(Hash(issuer, subject), Hash(issuer, sessionId)), principal, DateTimeOffset.FromUnixTimeSeconds(seconds));
    }

    public async Task<bool> IsAuthorizedAsync(RemoteSupportV3Login login, ClientKey client, CancellationToken ct)
    {
        if (!client.IsValid || login.ExpiresAtUtc <= clock.GetUtcNow())
            return false;

        await using var scope = scopeFactory.CreateAsyncScope();
        var services = scope.ServiceProvider;
        if (login.Principal.HasClaim("auth_mode", "local"))
        {
            var users = services.GetRequiredService<UserManager<LocalUser>>();
            var user = await users.FindByIdAsync(login.Operator.Subject).ConfigureAwait(false);
            if (user is null || !LocalSessionValidator.IsValid(login.Principal, user)) return false;
        }

        var access = services.GetRequiredService<IEffectiveAccessService>();
        if (!await access.AuthorizeAsync(login.Principal, NetRatelPermissions.RemoteSupport, client.TenantId, ct).ConfigureAwait(false))
            return false;

        var db = services.GetRequiredService<OrchestratorDbContext>();
        return await (
            from agent in db.Agents.AsNoTracking()
            join tenant in db.Tenants.AsNoTracking() on agent.TenantId equals tenant.Id
            where agent.Id == client.AgentId && agent.TenantId == client.TenantId && agent.IsEnabled &&
                agent.Status == AgentStatus.Active && agent.RevokedAtUtc == null && agent.DeletedAtUtc == null &&
                agent.SupersededByAgentId == null && tenant.DeletedAtUtc == null
            select agent.Id).AnyAsync(ct).ConfigureAwait(false);
    }

    public bool AllowsControl(int tenantId) => ControlPolicyBlocker(tenantId) is null;

    public string? ControlPolicyBlocker(int tenantId)
    {
        var current = policy.CurrentValue;
        var blocker = PolicyBlocker(tenantId, current);
        if (blocker is not null) return blocker;
        if (current.AllowsControl(tenantId)) return null;
        return current.SingleReplicaAttendedControl && !current.SingleReplicaViewOnly
            ? RemoteSupportV3Readiness.ControlTenantDisabled : RemoteSupportV3Readiness.ControlPolicyDisabled;
    }

    public async Task<bool> IsControlAuthorizedAsync(RemoteSupportV3Login login, ClientKey client, CancellationToken ct)
    {
        if (!AllowsControl(client.TenantId) || !await IsAuthorizedAsync(login, client, ct).ConfigureAwait(false))
            return false;

        return await HasControlPermissionAsync(login, client, ct).ConfigureAwait(false);
    }

    // Status callers use this after establishing the caller's access to the view.
    public async Task<bool> HasControlPermissionAsync(RemoteSupportV3Login login, ClientKey client, CancellationToken ct)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        var access = scope.ServiceProvider.GetRequiredService<IEffectiveAccessService>();
        return await access.AuthorizeAsync(login.Principal, NetRatelPermissions.RemoteSupportControl, client.TenantId, ct)
            .ConfigureAwait(false);
    }

    public async Task<string> GetSupportOrganizationAsync(CancellationToken ct)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        var branding = scope.ServiceProvider.GetRequiredService<IDeploymentBrandingService>();
        var effective = await branding.GetEffectiveAsync(ct).ConfigureAwait(false);
        return Label(effective.OrganizationName.Value, "NetRatel");
    }

    public static string Label(string? display, string fallback) =>
        RemoteSupportV3Protocol.ValidText(display, RemoteSupportV3Protocol.MaximumLabelLength) ? display! : fallback;

    private static string Hash(string authority, string value) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{authority.Length}:{authority}:{value}")));
}
