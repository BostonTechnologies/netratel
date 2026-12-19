using Microsoft.EntityFrameworkCore;
using NetRatel.API.Services.Secrets;
using NetRatel.Application.Presence;
using NetRatel.Application.RemoteSupport;
using NetRatel.Application.Secrets;
using NetRatel.Infrastructure.Identity.Authorization;
using NetRatel.Infrastructure.Persistence;
using NetRatel.Shared.Contracts.Access;
using NetRatel.Shared.Contracts.RemoteSupport;

namespace NetRatel.API.Services.RemoteSupport;

internal sealed record WindowsReadiness(string? Blocker, WindowsCredentialOption[] Credentials, bool Discover = true, bool ProfilesUnavailable = false)
{
    public bool RequireSaved { get; init; }
    public bool ProfilesDenied { get; init; }
    public WindowsCredentialReview[] Reviews { get; init; } = [];
}

internal sealed class WindowsAccess(RemoteSupportV3Admission admission, RemoteSupportV3Runtime runtime,
    IServiceScopeFactory scopes, TimeProvider clock, BrowserRdpHost? provider = null)
{
    // Only inventory is best effort. Opening and continuing a session always recheck full authority.
    internal static async Task<WindowsReadiness> PreviewAsync(Func<CancellationToken, Task<WindowsReadiness>> check,
        bool admin, ILogger<WindowsAccess> log, CancellationToken ct)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(2));
        try { return await check(deadline.Token).ConfigureAwait(false); }
        catch (Exception error) when (!ct.IsCancellationRequested && error is not OutOfMemoryException)
        {
            log.LogWarning("Windows sign-in readiness failed ({FailureType}).", error.GetType().Name);
            return new("windows_readiness_unavailable", [], admin);
        }
    }

    public async Task<WindowsReadiness> CheckAsync(ClientKey client, RemoteSupportV3Login login, bool admin,
        string? blocker, CancellationToken ct, bool continuing = false, Guid? profile = null)
    {
        await using var scope = scopes.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var access = services.GetRequiredService<IEffectiveAccessService>();
        var allowed = await access.AuthorizeResourceAsync(login.Principal, NetRatelPermissions.ManagedRemoteAccess,
            client.TenantId, new(AccessResourceKind.Client, client.AgentId), ct);
        if (!admin && !allowed) return new("permission_required", [], false);
        if (admin && provider is { Enabled: false }) return new("windows_provider_disabled", []);
        if (provider?.Ready != true) return new(RemoteSupportV3Readiness.ManagedSignInProviderUnavailable, []);
        if (!allowed) return new("permission_required", []);
        if (blocker is not null) return new(blocker, []);
        var db = services.GetRequiredService<OrchestratorDbContext>();
        var target = await (from a in db.Agents.AsNoTracking()
                            join t in db.Tenants on a.TenantId equals t.Id
                            where a.TenantId == client.TenantId && a.Id == client.AgentId && t.DeletedAtUtc == null
                            select new { t.ManagedAccessPolicyJson, a.Tags }).SingleOrDefaultAsync(ct);
        var policy = ManagedAccessPolicy.Read(target?.ManagedAccessPolicyJson);
        if (!policy.Enabled || target is null) return new("windows_policy_disabled", []);
        var groups = policy.Groups.Length == 0 ? [] : await db.ExecutionGroupMembers.AsNoTracking()
            .Where(m => m.TenantId == client.TenantId && m.AgentId == client.AgentId &&
                m.Group.TenantId == client.TenantId && m.Group.Enabled && !m.Group.Archived)
            .Select(m => m.GroupId).ToArrayAsync(ct);
        if (!policy.Allows(client.AgentId, target.Tags, groups)) return new("windows_device_excluded", []);
        if (!continuing && !admission.HasManagedStepUp(login)) return new(RemoteSupportV3Readiness.ManagedStepUpRequired, []);
        var edge = runtime.FindAgent(client);
        if (edge is null) return new("client_gateway_unavailable", []);
        if (!edge.BrowserRdp) return new(RemoteSupportV3Readiness.UnsupportedClientVersion, []);
        var presence = await admission.GetPresenceAsync(client, ct);
        if (!RemoteSupportV3Admission.Matches(presence, edge.Agent)) return new("client_offline", []);
        var host = RemoteSupportV3ManagedSignInHostStatus.Read(presence.Capabilities);
        if (host != RemoteSupportV3ManagedSignInHostStatus.Configured) return new(host, []);
        if (edge.ListenerPin is null) return new("certificate_unavailable", []);
        if (!continuing && await RemoteSupportLifecycleStore.WindowsRows(db).AnyAsync(r =>
            r.TenantId == client.TenantId && r.AgentId == client.AgentId && r.TerminalAtUtc == null &&
            r.V3RouteExpiresAtUtc > clock.GetUtcNow() && r.ExpiresAtUtc > clock.GetUtcNow(), ct))
            return new("target_busy", []);
        if (continuing && profile is null) return new(null, []) { RequireSaved = policy.RequireSavedCredential };
        try
        {
            var profiles = await services.GetRequiredService<ExecutionAccountService>().WindowsSelectionAsync(
                login.Principal, client, ct, includeReview: admin);
            return new(null, profiles.Options)
            {
                RequireSaved = policy.RequireSavedCredential, ProfilesDenied = profiles.Denied, Reviews = profiles.Reviews
            };
        }
        catch (SecretProviderException) { return new(null, [], ProfilesUnavailable: true) { RequireSaved = policy.RequireSavedCredential }; }
    }

    public async Task<bool> MicrophoneAsync(RemoteSupportV3Login login, RemoteSupportV3ControlEdge edge, CancellationToken ct) =>
        provider?.MicrophoneReady == true && await admission.ExtensionAsync(login, edge,
            RemoteSupportV3AccessMode.ManagedWindowsSignIn, NetRatelPermissions.ManagedMicrophone, ct);

    public async Task<bool> PasteAsync(RemoteSupportV3Login login, RemoteSupportV3ControlEdge edge, CancellationToken ct) =>
        provider?.PasteReady == true && await admission.ExtensionAsync(login, edge, RemoteSupportV3AccessMode.ManagedWindowsSignIn, NetRatelPermissions.RemoteSupportPaste, ct);

    public async Task<bool> CurrentAsync(RemoteSupportSessionRecord row, RemoteSupportV3Login login,
        RemoteSupportV3ControlEdge edge, bool starting, CancellationToken ct) =>
        await FailureAsync(row, login, edge, starting, ct) is null;

    public async Task<string?> FailureAsync(RemoteSupportSessionRecord row, RemoteSupportV3Login login,
        RemoteSupportV3ControlEdge edge, bool starting, CancellationToken ct)
    {
        if (edge.Token.IsCancellationRequested || edge.Agent.ConnectionId != row.V3AgentConnectionId ||
            edge.Agent.ConnectionEpoch != row.V3AgentConnectionEpoch || runtime.FindAgent(edge.Client) != edge ||
            !await admission.IsAuthorizedAsync(login, edge.Client, ct) || starting && !admission.HasManagedStepUp(login))
            return "authorization_revoked";
        var check = await CheckAsync(edge.Client, login, false, null, ct, true, row.V3WindowsProfileId);
        if (check.Blocker is not null) return check.Blocker switch
        {
            "client_gateway_unavailable" or "client_offline" => "tunnel_unavailable",
            "certificate_unavailable" => "certificate_unavailable",
            RemoteSupportV3Readiness.ManagedSignInProviderUnavailable => "gateway_unavailable",
            _ => "authorization_revoked"
        };
        if (check.ProfilesUnavailable) return "secret_provider_unavailable";
        return Eligible(check, row.V3WindowsProfileId, row.V3WindowsMappingRevision) ? null : "profile_unavailable";
    }

    public static bool Eligible(WindowsReadiness check, Guid? profile, long? revision) =>
        profile is null ? !check.RequireSaved && revision is null : check.Credentials.Any(p => p.Id == profile && p.Revision == revision);

    public static RemoteSupportV3SessionView View(RemoteSupportSessionRecord row) =>
        new(row.Id, row.State, row.TerminalReasonCode, row.ExpiresAtUtc!.Value, row.V3RouteExpiresAtUtc!.Value,
            row.CreatedAtUtc, EndedAtUtc: row.TerminalAtUtc) { AccessMode = RemoteSupportV3AccessMode.ManagedWindowsSignIn };
}
