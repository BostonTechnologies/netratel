using System.Globalization;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using Akka.Actor;
using Akka.Cluster;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using NetRatel.API.Security;
using NetRatel.API.Security.Local;
using NetRatel.Akka.Configuration;
using NetRatel.Application.Presence;
using NetRatel.Application.RemoteSupport;
using NetRatel.Infrastructure.Identity;
using NetRatel.Infrastructure.Identity.Authorization;
using NetRatel.Infrastructure.Identity.Branding;
using NetRatel.Infrastructure.Persistence;
using NetRatel.Shared.Contracts.RemoteSupport;
using NetRatel.Shared.Contracts.Access;

namespace NetRatel.API.Services.RemoteSupport;

internal sealed record RemoteSupportV3Login(RemoteSupportV3Operator Operator, ClaimsPrincipal Principal, DateTimeOffset ExpiresAtUtc)
{
    public bool UsesLocalSignIn => Principal.Identities.Any(identity =>
        identity.IsAuthenticated && identity.AuthenticationType == LocalAuthenticationOptions.Scheme);
    public long? LocalSignInTime { get; init; }

    public override string ToString() => nameof(RemoteSupportV3Login);
}

internal sealed class RemoteSupportV3Admission(
    IRemoteSupportV3PolicySource policy,
    IServiceScopeFactory scopeFactory,
    IClientPresenceRouter presence,
    IConfiguration configuration,
    TimeProvider clock,
    ILogger<RemoteSupportV3Admission> logger,
    NetRatelAkkaOptions? akkaOptions = null,
    ActorSystem? actorSystem = null,
    RemoteSupportV3ReplicaPeers? peers = null)
{
    public bool TopologySupported
    {
        get
        {
            if (akkaOptions?.Cluster.IsClustered != true) return true;
            if (actorSystem is null) return false;
            var cluster = Cluster.Get(actorSystem);
            return cluster.SelfMember.Status == MemberStatus.Up &&
                (peers is not null || cluster.State.Members.Count == 1);
        }
    }

    public async Task<bool> AllowsViewAsync(ClientKey client, CancellationToken ct) =>
        await PolicyBlockerAsync(client, ct).ConfigureAwait(false) is null;

    public Task<string?> PolicyBlockerAsync(ClientKey client, CancellationToken ct) =>
        GetPolicyBlockerAsync(client, control: false, ct);

    public async Task<string?> GatewayPolicyBlockerAsync(ClientKey client, bool managedCapable, CancellationToken ct)
    {
        var blocker = await PolicyBlockerAsync(client, ct).ConfigureAwait(false);
        if (blocker == RemoteSupportV3Readiness.ViewPolicyDisabled && managedCapable)
            return await GetViewerOriginAsync(ct).ConfigureAwait(false) is null ? "invalid_viewer_origin" : null;
        return blocker;
    }

    private async Task<string?> GetPolicyBlockerAsync(ClientKey client, bool control, CancellationToken ct)
    {
        if (!TopologySupported) return "unsupported_topology";
        var current = await policy.ReadAsync(client.TenantId, client.AgentId, ct).ConfigureAwait(false);
        if (!current.AllowsView) return RemoteSupportV3Readiness.ViewPolicyDisabled;
        if (control && !current.AllowsControl) return RemoteSupportV3Readiness.ControlPolicyDisabled;
        return await GetViewerOriginAsync(ct).ConfigureAwait(false) is null ? "invalid_viewer_origin" : null;
    }

    public void LogBlocker(ClientKey client, string reason) =>
        logger.LogDebug("Remote Support V3 readiness blocked for tenant {TenantId}, agent {AgentId}. Reason={ReadinessCode}",
            client.TenantId, client.AgentId, reason);

    public async Task<bool> AllowsOriginAsync(string origin, CancellationToken ct) =>
        RemoteSupportV3Protocol.ParseHttpsOrigin(origin) is { } candidate &&
        candidate.Equals(await GetViewerOriginAsync(ct).ConfigureAwait(false));

    public async Task<Uri?> GetViewerOriginAsync(CancellationToken ct)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        var branding = scope.ServiceProvider.GetRequiredService<IDeploymentBrandingService>();
        var effective = await branding.GetEffectiveAsync(ct).ConfigureAwait(false);
        return Uri.TryCreate(effective.SiteUrl.Value, UriKind.Absolute, out var site)
            ? RemoteSupportV3Protocol.ParseHttpsOrigin(site.GetLeftPart(UriPartial.Authority)) : null;
    }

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
            if (!local.Succeeded || local.Principal?.FindFirstValue(ClaimTypes.NameIdentifier) != localSubject ||
                local.Properties?.ExpiresUtc is not { } expiration ||
                expiration <= clock.GetUtcNow() || !http.Request.Cookies.TryGetValue(cookieName, out var cookie) ||
                string.IsNullOrWhiteSpace(cookie))
                return null;

            // Store a digest of the authenticated session binding. This also binds
            // existing local login tickets issued before the V3 routes shipped.
            var loginSession = Hash(localSubject, cookie);
            return new(new(localSubject, loginSession), principal, expiration)
            {
                LocalSignInTime = long.TryParse(local.Properties.GetString(LocalAuthenticationOptions.InteractiveSignInTime),
                    NumberStyles.None, CultureInfo.InvariantCulture, out var signInTime) ? signInTime : null
            };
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
        await using var scope = scopeFactory.CreateAsyncScope();
        var services = scope.ServiceProvider;
        if (!await IsCurrentLoginAsync(login, services).ConfigureAwait(false)) return false;

        var access = services.GetRequiredService<IEffectiveAccessService>();
        var permitted = await access.AuthorizeResourceAsync(login.Principal, NetRatelPermissions.RemoteSupport, client.TenantId,
            new(AccessResourceKind.Client, client.AgentId), ct)
            .ConfigureAwait(false);
        if (!permitted || !client.IsValid)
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

    public async Task<RemoteSupportV3Login?> ReadTenantAdministratorAsync(HttpContext http, int tenantId, CancellationToken ct)
    {
        if (tenantId <= 0 || await ReadLoginAsync(http).ConfigureAwait(false) is not { } login) return null;
        await using var scope = scopeFactory.CreateAsyncScope();
        var services = scope.ServiceProvider;
        if (!await IsCurrentLoginAsync(login, services).ConfigureAwait(false)) return null;
        var access = services.GetRequiredService<IEffectiveAccessService>();
        if (!await access.AuthorizeAsync(login.Principal, NetRatelPermissions.RemoteSupport, tenantId, ct).ConfigureAwait(false) ||
            !await access.AuthorizeAsync(login.Principal, NetRatelPermissions.TenantAdministration, tenantId, ct).ConfigureAwait(false))
            return null;
        var db = services.GetRequiredService<OrchestratorDbContext>();
        return await db.Tenants.AsNoTracking().AnyAsync(row => row.Id == tenantId && row.DeletedAtUtc == null, ct)
            .ConfigureAwait(false) ? login : null;
    }

    private async Task<bool> IsCurrentLoginAsync(RemoteSupportV3Login login, IServiceProvider services)
    {
        if (login.ExpiresAtUtc <= clock.GetUtcNow()) return false;
        if (!login.Principal.HasClaim("auth_mode", "local")) return true;
        var users = services.GetRequiredService<UserManager<LocalUser>>();
        var user = await users.FindByIdAsync(login.Operator.Subject).ConfigureAwait(false);
        return user is not null && LocalSessionValidator.IsValid(login.Principal, user);
    }

    public Task<string?> ControlPolicyBlockerAsync(ClientKey client, CancellationToken ct) =>
        GetPolicyBlockerAsync(client, control: true, ct);

    public async Task<bool> IsControlAuthorizedAsync(RemoteSupportV3Login login, ClientKey client, CancellationToken ct)
    {
        if (await ControlPolicyBlockerAsync(client, ct).ConfigureAwait(false) is not null ||
            !await IsAuthorizedAsync(login, client, ct).ConfigureAwait(false))
            return false;

        return await HasControlPermissionAsync(login, client, ct).ConfigureAwait(false);
    }

    public async Task<RemoteSupportV3ManagedDesktopEnrollment?> GetManagedDesktopEnrollmentAsync(
        RemoteSupportV3Login login, ClientKey client, bool control, CancellationToken ct)
    {
        if (!HasManagedStepUp(login) ||
            !await IsAuthorizedAsync(login, client, ct).ConfigureAwait(false) ||
            !await HasManagedDesktopPermissionAsync(login, client, control, ct).ConfigureAwait(false))
            return null;

        var current = await ReadPolicyAsync(client, ct).ConfigureAwait(false);
        return current.IsValid && current.ManagedDesktop is { } enrolled && enrolled.ExpiresAtUtc > clock.GetUtcNow() &&
            (!control || enrolled.AllowControl) ? enrolled : null;
    }

    public Task<RemoteSupportV3Policy> ReadPolicyAsync(ClientKey client, CancellationToken ct) =>
        policy.ReadAsync(client.TenantId, client.AgentId, ct);

    public async Task<bool> HasManagedDesktopPermissionAsync(RemoteSupportV3Login login, ClientKey client,
        bool control, CancellationToken ct)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        var access = scope.ServiceProvider.GetRequiredService<IEffectiveAccessService>();
        var resource = new AccessResource(AccessResourceKind.Client, client.AgentId);
        return await access.AuthorizeResourceAsync(login.Principal, NetRatelPermissions.RemoteSupportManagedDesktop,
                client.TenantId, resource, ct).ConfigureAwait(false) &&
            (!control || await access.AuthorizeResourceAsync(login.Principal, NetRatelPermissions.RemoteSupportManagedDesktopControl,
                client.TenantId, resource, ct).ConfigureAwait(false));
    }

    public bool HasManagedStepUp(RemoteSupportV3Login login) => HasManagedStepUp(login, clock);

    internal static bool HasManagedStepUp(RemoteSupportV3Login login, TimeProvider clock)
    {
        if (!login.UsesLocalSignIn) return OidcStepUp.HasRecentMfa(login.Principal, clock);

        var now = clock.GetUtcNow().ToUnixTimeSeconds();
        // Sliding cookie renewal preserves the original interactive sign-in time.
        return login.LocalSignInTime is { } signInTime && signInTime >= now - 300 && signInTime <= now;
    }

    public async Task<bool> IsSessionAuthorizedAsync(RemoteSupportV3Login login, ClientKey client,
        RemoteSupportV3Session session, bool control, CancellationToken ct)
    {
        if (session.ManagedDesktopEnrollmentId is not { } id)
            return control ? await IsControlAuthorizedAsync(login, client, ct).ConfigureAwait(false) :
                await AllowsViewAsync(client, ct).ConfigureAwait(false) && await IsAuthorizedAsync(login, client, ct).ConfigureAwait(false);

        var enrollment = await GetManagedDesktopEnrollmentAsync(login, client, control, ct).ConfigureAwait(false);
        return enrollment?.Matches(id, session.Target, clock.GetUtcNow()) == true;
    }

    public async Task<bool> AllowsAgentControlAsync(ClientKey client, RemoteSupportV3Session session, CancellationToken ct) =>
        session.ManagedDesktopEnrollmentId is { }
            ? (await policy.ReadAsync(client.TenantId, client.AgentId, ct).ConfigureAwait(false))
                .AllowsControlFor(session, clock.GetUtcNow())
            : await ControlPolicyBlockerAsync(client, ct).ConfigureAwait(false) is null;

    // Status callers use this after establishing the caller's access to the view.
    public async Task<bool> HasControlPermissionAsync(RemoteSupportV3Login login, ClientKey client, CancellationToken ct)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        var access = scope.ServiceProvider.GetRequiredService<IEffectiveAccessService>();
        return await access.AuthorizeResourceAsync(login.Principal, NetRatelPermissions.RemoteSupportControl, client.TenantId,
            new(AccessResourceKind.Client, client.AgentId), ct)
            .ConfigureAwait(false);
    }

    public RemoteSupportExtensionSettings ExtensionDefaults(int tenantId)
    {
        bool Enabled(RemoteSupportV3AccessMode mode, string feature) =>
            bool.TryParse(configuration[$"RemoteSupport:Extensions:{tenantId}:{mode}:{feature}"], out var enabled) && enabled;

        return new()
        {
            AttendedPaste = Enabled(RemoteSupportV3AccessMode.Attended, "Paste"),
            AttendedVoice = Enabled(RemoteSupportV3AccessMode.Attended, "Voice"),
            ManagedDesktopPaste = Enabled(RemoteSupportV3AccessMode.ManagedDesktop, "Paste"),
            WindowsPaste = Enabled(RemoteSupportV3AccessMode.ManagedWindowsSignIn, "Paste"),
            WindowsMicrophone = Enabled(RemoteSupportV3AccessMode.ManagedWindowsSignIn, "Microphone")
        };
    }

    public async Task<bool> ExtensionAsync(RemoteSupportV3Login login, RemoteSupportV3ControlEdge edge,
        RemoteSupportV3AccessMode mode, string permission, CancellationToken ct)
    {
        var client = edge.Client;
        Func<RemoteSupportExtensionSettings, bool?>? setting = (mode, permission) switch
        {
            (RemoteSupportV3AccessMode.Attended, NetRatelPermissions.RemoteSupportPaste) when edge.Paste => x => x.AttendedPaste,
            (RemoteSupportV3AccessMode.Attended, NetRatelPermissions.RemoteSupportVoice) when edge.Voice => x => x.AttendedVoice,
            (RemoteSupportV3AccessMode.ManagedDesktop, NetRatelPermissions.RemoteSupportPaste) when edge.Paste => x => x.ManagedDesktopPaste,
            (RemoteSupportV3AccessMode.ManagedWindowsSignIn, NetRatelPermissions.RemoteSupportPaste) when edge.Paste => x => x.WindowsPaste,
            (RemoteSupportV3AccessMode.ManagedWindowsSignIn, NetRatelPermissions.ManagedMicrophone) when edge.Microphone => x => x.WindowsMicrophone,
            _ => null
        };
        if (setting is null || edge.Token.IsCancellationRequested || login.ExpiresAtUtc <= clock.GetUtcNow()) return false;

        await using var scope = scopeFactory.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<OrchestratorDbContext>();
        var overrides = await db.Tenants.AsNoTracking()
            .Where(t => t.Id == client.TenantId && t.DeletedAtUtc == null)
            .Select(TenantRemoteSupportExtensions.Projection).SingleOrDefaultAsync(ct);
        if (overrides is null || (setting(overrides) ?? setting(ExtensionDefaults(client.TenantId))) != true) return false;
        var access = scope.ServiceProvider.GetRequiredService<IEffectiveAccessService>();
        return await access.HasExplicitClientGrantAsync(login.Principal, permission, client.TenantId, client.AgentId, ct);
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
