using System.Net;
using System.Net.Http.Json;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using NetRatel.API.Endpoints.Auth;
using NetRatel.Infrastructure.Identity;
using NetRatel.Infrastructure.Identity.Authorization;
using NetRatel.Infrastructure.Persistence;
using NetRatel.Shared.Contracts.RemoteSupport;
using NetRatel.Shared.SystemPairing;
using Xunit;

[Collection(ApiIntegrationCollection.Name)]
public sealed class LocalAccountLifecycleIntegrationTests(ApiFactory factory)
{
    [Fact]
    public async Task Managed_desktop_enrollment_requires_a_recent_local_administrator_sign_in()
    {
        var ct = TestContext.Current.CancellationToken;
        var clock = new SignInClock();
        using var runtime = factory.CreateRuntimeSibling(new Dictionary<string, string?>());
        using var web = runtime.WithWebHostBuilder(builder => builder.ConfigureTestServices(services => services.AddSingleton<TimeProvider>(clock)));
        await using var scope = web.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<OrchestratorDbContext>();
        var tenant = new Tenant { Name = "Managed desktop fixture" };
        db.Tenants.Add(tenant);
        await db.SaveChangesAsync(ct);
        var clientId = Guid.NewGuid();
        db.Agents.Add(new Agent { Id = clientId, TenantId = tenant.Id });
        await db.SaveChangesAsync(ct);

        var path = RemoteSupportV3Protocol.AgentPath(tenant.Id, clientId);
        using var admin = web.CreateClient();
        await SignInAsync();
        var fresh = await admin.GetFromJsonAsync<RemoteSupportV3InventoryResponse>(path + "/inventory", ct);
        Assert.True(fresh!.CanManageDesktopEnrollment);
        Assert.True(fresh.LocalReauthentication);
        using var allowed = await admin.GetAsync(path + "/managed-desktop-enrollment", ct);
        Assert.Equal(HttpStatusCode.OK, allowed.StatusCode);
        using var otherClient = await admin.GetAsync(RemoteSupportV3Protocol.AgentPath(tenant.Id, Guid.NewGuid()) + "/managed-desktop-enrollment", ct);
        Assert.Equal(HttpStatusCode.Forbidden, otherClient.StatusCode);

        clock.Advance(TimeSpan.FromMinutes(6));
        var stale = await admin.GetFromJsonAsync<RemoteSupportV3InventoryResponse>(path + "/inventory", ct);
        Assert.False(stale!.CanManageDesktopEnrollment);
        Assert.True(stale.CanRequestManagedStepUp);
        Assert.True(stale.LocalReauthentication);
        using var denied = await admin.GetAsync(path + "/managed-desktop-enrollment", ct);
        Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);

        await SignInAsync();
        using var renewed = await admin.GetAsync(path + "/managed-desktop-enrollment", ct);
        Assert.Equal(HttpStatusCode.OK, renewed.StatusCode);

        async Task SignInAsync()
        {
            using var login = await admin.PostAsJsonAsync("/api/v2/local-auth/login", new
            {
                Email = ApiFactory.LocalAdministratorEmail,
                Password = ApiFactory.LocalAdministratorPassword
            }, ct);
            Assert.Equal(HttpStatusCode.NoContent, login.StatusCode);
        }
    }

    [Fact]
    public async Task Reissuing_and_redeeming_activation_keeps_handoffs_single_use_and_sessions_revocable()
    {
        // Keep login attempts in this scenario on their own production rate-limiter partition.
        using var host = factory.CreateRuntimeSibling(new Dictionary<string, string?>());
        var ct = TestContext.Current.CancellationToken;
        var email = $"activation-{Guid.NewGuid():N}@example.test";
        const string passphrase = "A1! synthetic activation passphrase";
        using var administrator = await host.CreateLocalAdministratorClientAsync();
        administrator.DefaultRequestHeaders.Add("X-NetRatel-Account-Request", "1");
        using var created = await administrator.PostAsJsonAsync("/api/v2/local-auth/users",
            new LocalAuthenticationEndpoints.CreateLocalAccountRequest("Synthetic account", email) { RequireExplicitPermissions = true }, ct);
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var original = Assert.IsType<LocalAuthenticationEndpoints.ActivationResponse>(
            await created.Content.ReadFromJsonAsync<LocalAuthenticationEndpoints.ActivationResponse>(ct));
        using var duplicate = await administrator.PostAsJsonAsync("/api/v2/local-auth/users",
            new LocalAuthenticationEndpoints.CreateLocalAccountRequest("Duplicate synthetic account", email.ToUpperInvariant()), ct);
        Assert.Equal(HttpStatusCode.BadRequest, duplicate.StatusCode);

        await using var scope = host.Services.CreateAsyncScope();
        var identity = scope.ServiceProvider.GetRequiredService<NetRatelIdentityDbContext>();
        var pending = await identity.Users.AsNoTracking().SingleAsync(user => user.Id == original.UserId, ct);
        Assert.True(pending.ActivationPending);
        Assert.False(pending.IsEnabled);
        using var intended = host.CreateClient();
        using var reissue = await administrator.PostAsJsonAsync($"/api/v2/local-auth/users/{original.UserId}/activation",
            new { ExpectedRevision = pending.AuthorizationRevision }, ct);
        Assert.Equal(HttpStatusCode.OK, reissue.StatusCode);
        var current = Assert.IsType<LocalAuthenticationEndpoints.ActivationResponse>(
            await reissue.Content.ReadFromJsonAsync<LocalAuthenticationEndpoints.ActivationResponse>(ct));

        using var stale = await ActivateAsync(original.ActivationToken);
        Assert.Equal(HttpStatusCode.BadRequest, stale.StatusCode);
        using var activated = await ActivateAsync(current.ActivationToken);
        Assert.Equal(HttpStatusCode.NoContent, activated.StatusCode);
        using var replay = await ActivateAsync(current.ActivationToken);
        Assert.Equal(HttpStatusCode.BadRequest, replay.StatusCode);
        using var signIn = await intended.PostAsJsonAsync("/api/v2/local-auth/login", new { Email = email, Password = passphrase }, ct);
        Assert.Equal(HttpStatusCode.NoContent, signIn.StatusCode);
        var ownAccess = Assert.IsType<AccessAdministrationEndpoints.EffectiveAccessSummary>(
            await intended.GetFromJsonAsync<AccessAdministrationEndpoints.EffectiveAccessSummary>("/api/v2/access/self", ct));
        Assert.False(ownAccess.IsInstanceAdministrator);
        Assert.Empty(ownAccess.Permissions);
        Assert.False(ownAccess.Workspace!.IntegrationAdministration);
        Assert.False(ownAccess.Workspace.PlatformSettings);

        var app = scope.ServiceProvider.GetRequiredService<OrchestratorDbContext>();
        var tenant = new Tenant { Name = "Synthetic connection administration" };
        app.Tenants.Add(tenant);
        await app.SaveChangesAsync(ct);
        identity.TenantMemberships.Add(new() { TenantId = tenant.Id, PrincipalId = pending.PrincipalId });
        var operatorId = await identity.AccessRoles.Where(role => role.IsBuiltIn && role.Name == "Operator").Select(role => role.Id).SingleAsync(ct);
        identity.PrincipalRoleAssignments.Add(new() { TenantId = tenant.Id, PrincipalId = pending.PrincipalId, RoleId = operatorId });
        await identity.SaveChangesAsync(ct);
        await VerifyConnectionsAsync(false);
        var role = new AccessRole { Name = "Synthetic connections", TenantId = tenant.Id };
        role.Permissions.Add(new() { Permission = NetRatelPermissions.IntegrationManagement });
        identity.AccessRoles.Add(role);
        var delegated = new PrincipalRoleAssignment { RoleId = role.Id, TenantId = tenant.Id, PrincipalId = pending.PrincipalId };
        identity.PrincipalRoleAssignments.Add(delegated);
        await identity.SaveChangesAsync(ct);
        await VerifyConnectionsAsync(true);
        identity.PrincipalRoleAssignments.Remove(delegated);
        await identity.SaveChangesAsync(ct);
        await VerifyConnectionsAsync(false);

        async Task VerifyConnectionsAsync(bool allowed)
        {
            var refreshed = await intended.GetFromJsonAsync<AccessAdministrationEndpoints.EffectiveAccessSummary>("/api/v2/access/self", ct);
            Assert.Equal(allowed, refreshed!.Workspace!.IntegrationAdministration);
            Assert.False(refreshed.Workspace.HostSetupApproval);
            using var connections = await intended.GetAsync(PairingProtocol.AdminRoute, ct);
            Assert.Equal(allowed ? HttpStatusCode.OK : HttpStatusCode.Forbidden, connections.StatusCode);
        }

        var enabled = await identity.Users.AsNoTracking().SingleAsync(user => user.Id == original.UserId, ct);
        using var revoked = await administrator.PostAsJsonAsync($"/api/v2/local-auth/users/{original.UserId}/revoke-sessions",
            new { ExpectedRevision = enabled.AuthorizationRevision, Reason = "Synthetic session reset" }, ct);
        Assert.Equal(HttpStatusCode.NoContent, revoked.StatusCode);
        using var oldSession = await intended.GetAsync("/api/v2/access/self", ct);
        Assert.Equal(HttpStatusCode.Unauthorized, oldSession.StatusCode);
        using var disabled = await administrator.PostAsync($"/api/v2/local-auth/users/{original.UserId}/disable", null, ct);
        Assert.Equal(HttpStatusCode.NoContent, disabled.StatusCode);
        using var deniedLogin = await intended.PostAsJsonAsync("/api/v2/local-auth/login", new { Email = email, Password = passphrase }, ct);
        Assert.Equal(HttpStatusCode.Unauthorized, deniedLogin.StatusCode);

        var audit = await identity.IdentityAccessAuditEvents.AsNoTracking().Where(entry => entry.TargetId == enabled.PrincipalId)
            .OrderBy(entry => entry.OccurredAtUtc).ToArrayAsync(ct);
        Assert.Equal(["user.created", "user.activation-reissued", "user.activated", "user.sessions-revoked", "user.disabled"],
            audit.Select(entry => entry.Action));
        Assert.All(audit, entry =>
        {
            var values = $"{entry.Before}\n{entry.After}\n{entry.Reason}";
            Assert.DoesNotContain(current.ActivationToken, values, StringComparison.Ordinal);
            Assert.DoesNotContain(original.ActivationToken, values, StringComparison.Ordinal);
            Assert.DoesNotContain(passphrase, values, StringComparison.Ordinal);
        });

        Task<HttpResponseMessage> ActivateAsync(string handoff) => intended.PostAsJsonAsync("/api/v2/local-auth/activate",
            new LocalAuthenticationEndpoints.ActivateLocalAccountRequest(email, handoff, passphrase), ct);
    }

    private sealed class SignInClock : TimeProvider
    {
        private long _offsetTicks;

        public void Advance(TimeSpan offset) => Interlocked.Add(ref _offsetTicks, offset.Ticks);

        public override DateTimeOffset GetUtcNow() => DateTimeOffset.UtcNow.AddTicks(Interlocked.Read(ref _offsetTicks));
    }
}
