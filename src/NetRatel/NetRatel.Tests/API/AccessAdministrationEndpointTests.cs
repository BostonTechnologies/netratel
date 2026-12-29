using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Encodings.Web;
using System.Text.Json;
using AwesomeAssertions;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using NetRatel.API.Endpoints.Auth;
using NetRatel.API.Security.Authorization;
using NetRatel.API.Security.Local;
using NetRatel.Infrastructure.Identity;
using NetRatel.Infrastructure.Identity.Authorization;
using NetRatel.Infrastructure.Persistence;
using NetRatel.Shared.Contracts.Access;
using Xunit;

namespace NetRatel.Tests.API;

public sealed class AccessAdministrationEndpointTests
{
    [Fact]
    public async Task Validated_directory_claims_refresh_without_linking_equal_identities_from_other_issuers()
    {
        using var app = await BuildAppAsync();
        await using var scope = app.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<NetRatelIdentityDbContext>();
        var resolver = new ApplicationPrincipalResolver(db);
        var issuedAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var first = await resolver.ResolveExternalAsync(Principal("https://first.example.test", "Example analyst", issuedAt));
        var second = await resolver.ResolveExternalAsync(Principal("https://second.example.test", "Another analyst", issuedAt));
        Assert.NotEqual(first, second);
        Assert.Equal(first, await resolver.ResolveExternalAsync(Principal("https://first.example.test", "Updated analyst", issuedAt + 1)));
        Assert.Equal(first, await resolver.ResolveExternalAsync(Principal("https://first.example.test", "Older name", issuedAt)));
        var saved = await db.ApplicationPrincipals.SingleAsync(row => row.Id == first);
        Assert.Equal("Updated analyst", saved.ExternalDisplayName);
        Assert.Equal("analyst", saved.ExternalPreferredUsername);
        Assert.Equal("analyst@example.test", saved.ExternalEmail);
        Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(issuedAt - 10), saved.ExternalLastSignInAtUtc);
        Assert.DoesNotContain("analyst@example.test", saved.ExternalAuthorityClaimsJson!, StringComparison.Ordinal);

        await SeedAsync(app.Services);
        db.TenantMemberships.AddRange(
            new TenantMembership { PrincipalId = first!, TenantId = 1, CreatedAtUtc = DateTimeOffset.UtcNow },
            new TenantMembership { PrincipalId = first!, TenantId = 2, CreatedAtUtc = DateTimeOffset.UtcNow },
            new TenantMembership { PrincipalId = second!, TenantId = 2, CreatedAtUtc = DateTimeOffset.UtcNow });
        await db.SaveChangesAsync();
        using var client = app.GetTestClient();
        client.DefaultRequestHeaders.Add("X-NetRatel-Principal", "tenant-admin");
        var results = await client.GetFromJsonAsync<AccessAdministrationEndpoints.ExternalPrincipalAccessResponse[]>(
            "/api/v2/access/external-principals?tenantId=1");
        var visible = Assert.Single(results!);
        Assert.Equal(first, visible.PrincipalId);
        Assert.Equal("Updated analyst", visible.DisplayName);
        Assert.Equal("https://first.example.test", visible.Issuer);
        Assert.Equal("analyst@example.test", visible.Email);
        Assert.Equal(1, Assert.Single(visible.TenantMemberships));

        ClaimsPrincipal Principal(string issuer, string name, long issued) => new(new ClaimsIdentity(
        [
            new("iss", issuer), new("sub", "shared-subject"), new("iat", issued.ToString()), new("exp", (issued + 3600).ToString()),
            new("auth_time", (issuedAt - 10).ToString()), new("name", name), new("preferred_username", "analyst"),
            new("email", "analyst@example.test")
        ], "Oidc"));
    }

    [Fact]
    public void Provider_userinfo_is_bound_to_the_subject_and_contributes_only_display_claims()
    {
        using var profile = JsonDocument.Parse("""
            {"sub":"example-subject","name":"Example analyst","preferred_username":"analyst","email":"analyst@example.test","roles":["Operator"]}
            """);
        Assert.Empty(OidcUserProfile.ReadClaims(profile.RootElement, "different-subject", "https://login.example.test"));
        var claims = OidcUserProfile.ReadClaims(profile.RootElement, "example-subject", "https://login.example.test");
        Assert.Equal(new[] { "name", "preferred_username", "email" }, claims.Select(claim => claim.Type));
    }

    [Fact]
    public async Task Access_self_returns_all_registered_permissions_for_an_unassigned_local_administrator()
    {
        using var app = await BuildAppAsync();
        await using var scope = app.Services.CreateAsyncScope();
        var identity = scope.ServiceProvider.GetRequiredService<NetRatelIdentityDbContext>();
        identity.Users.Add(new LocalUser { Id = "admin", PrincipalId = "admin-principal", IsEnabled = true, IsInstanceAdministrator = true });
        await identity.SaveChangesAsync();
        using var client = app.GetTestClient();
        client.DefaultRequestHeaders.Add("X-NetRatel-Principal", "admin-principal");

        var summary = await client.GetFromJsonAsync<AccessAdministrationEndpoints.EffectiveAccessSummary>("/api/v2/access/self");

        summary.Should().NotBeNull();
        summary!.IsInstanceAdministrator.Should().BeTrue();
        summary.Permissions.Should().BeEquivalentTo(NetRatelPermissions.All);
    }

    [Fact]
    public async Task Tenant_administrator_can_assign_a_lower_rank_role_in_its_own_tenant()
    {
        using var app = await BuildAppAsync();
        await SeedAsync(app.Services);
        await using var scope = app.Services.CreateAsyncScope();
        var identity = scope.ServiceProvider.GetRequiredService<NetRatelIdentityDbContext>();
        identity.TenantMemberships.Add(new() { PrincipalId = "member", TenantId = 1, CreatedAtUtc = DateTimeOffset.UtcNow });
        await identity.SaveChangesAsync();
        var client = app.GetTestClient();
        client.DefaultRequestHeaders.Add("X-NetRatel-Principal", "tenant-admin");

        var response = await client.PutAsJsonAsync(
            "/api/v2/access/principals/member/assignments",
            new AccessAdministrationEndpoints.AssignRoleRequest("operator", 1));

        response.StatusCode.Should().Be(HttpStatusCode.Created, await response.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Delegation_cannot_assign_roles_to_the_actor_or_to_principals_outside_the_tenant()
    {
        using var app = await BuildAppAsync();
        await SeedAsync(app.Services);
        await using var scope = app.Services.CreateAsyncScope();
        var identity = scope.ServiceProvider.GetRequiredService<NetRatelIdentityDbContext>();
        identity.TenantMemberships.AddRange(
            new TenantMembership { PrincipalId = "tenant-admin", TenantId = 1, CreatedAtUtc = DateTimeOffset.UtcNow },
            new TenantMembership { PrincipalId = "member", TenantId = 2, CreatedAtUtc = DateTimeOffset.UtcNow });
        await identity.SaveChangesAsync();
        using var client = app.GetTestClient();
        client.DefaultRequestHeaders.Add("X-NetRatel-Principal", "tenant-admin");
        var granting = new AccessAdministrationEndpoints.AssignRoleRequest("operator", 1);

        using var self = await client.PutAsJsonAsync("/api/v2/access/principals/tenant-admin/assignments", granting);
        using var unrelated = await client.PutAsJsonAsync("/api/v2/access/principals/member/assignments", granting);
        using var undisclosed = await client.PutAsJsonAsync("/api/v2/access/principals/missing/assignments", granting);

        self.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        unrelated.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        undisclosed.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await identity.IdentityAccessAuditEvents.AsNoTracking().CountAsync()).Should().Be(0);
    }

    [Fact]
    public async Task Tenant_administrator_cannot_assign_a_role_at_its_ceiling_or_manage_another_tenant()
    {
        using var app = await BuildAppAsync();
        await SeedAsync(app.Services);
        var client = app.GetTestClient();
        client.DefaultRequestHeaders.Add("X-NetRatel-Principal", "tenant-admin");

        var atCeiling = await client.PutAsJsonAsync(
            "/api/v2/access/principals/member/assignments",
            new AccessAdministrationEndpoints.AssignRoleRequest("peer-admin", 1));
        var otherTenant = await client.PutAsJsonAsync(
            "/api/v2/access/principals/member/assignments",
            new AccessAdministrationEndpoints.AssignRoleRequest("operator", 2));

        atCeiling.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        otherTenant.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task Tenant_administrator_discovers_only_its_named_administration_scope()
    {
        using var app = await BuildAppAsync();
        await SeedAsync(app.Services);
        var client = app.GetTestClient();
        client.DefaultRequestHeaders.Add("X-NetRatel-Principal", "tenant-admin");

        var response = await client.GetAsync("/api/v2/access/tenants");

        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        var tenants = await response.Content.ReadFromJsonAsync<List<AccessAdministrationEndpoints.AccessTenantResponse>>();
        tenants.Should().BeEquivalentTo([new AccessAdministrationEndpoints.AccessTenantResponse(1, "Tenant A")]);
    }

    [Fact]
    public async Task Delegated_removal_requires_the_roles_permissions_even_when_its_rank_is_lower()
    {
        using var app = await BuildAppAsync();
        await SeedAsync(app.Services);
        await using var scope = app.Services.CreateAsyncScope();
        var identity = scope.ServiceProvider.GetRequiredService<NetRatelIdentityDbContext>();
        var confidential = Role("sensitive-role", 100, NetRatelPermissions.SecretReveal);
        identity.AccessRoles.Add(confidential);
        identity.TenantMemberships.Add(new() { PrincipalId = "member", TenantId = 1 });
        identity.PrincipalRoleAssignments.Add(new() { Id = "sensitive", PrincipalId = "member", RoleId = confidential.Id, TenantId = 1 });
        await identity.SaveChangesAsync();

        using var administrator = app.GetTestClient();
        administrator.DefaultRequestHeaders.Add("X-NetRatel-Principal", "tenant-admin");
        using var blocked = await administrator.DeleteAsync("/api/v2/access/principals/member/assignments/sensitive");
        blocked.StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await identity.PrincipalRoleAssignments.AsNoTracking().AnyAsync(assignment => assignment.Id == "sensitive")).Should().BeTrue();
    }

    [Fact]
    public async Task Tenant_membership_discovery_does_not_require_or_supply_a_tenant_role()
    {
        using var app = await BuildAppAsync();
        await SeedAsync(app.Services);
        await using var scope = app.Services.CreateAsyncScope();
        var identity = scope.ServiceProvider.GetRequiredService<NetRatelIdentityDbContext>();
        identity.TenantMemberships.AddRange(
            new TenantMembership { PrincipalId = "member", TenantId = 1, CreatedAtUtc = DateTimeOffset.UtcNow },
            new TenantMembership { PrincipalId = "member", TenantId = 2, CreatedAtUtc = DateTimeOffset.UtcNow });
        await identity.SaveChangesAsync();
        using var client = app.GetTestClient();
        client.DefaultRequestHeaders.Add("X-NetRatel-Principal", "member");

        var tenants = await client.GetFromJsonAsync<AccessAdministrationEndpoints.AccessTenantResponse[]>("/api/v2/access/self/tenants");
        tenants.Should().BeEquivalentTo([
            new AccessAdministrationEndpoints.AccessTenantResponse(1, "Tenant A"),
            new AccessAdministrationEndpoints.AccessTenantResponse(2, "Tenant B")]);
        using var denied = await client.GetAsync("/api/v2/access/permissions?tenantId=2");
        denied.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task Delegated_invitation_creates_membership_only_for_the_intended_account_once()
    {
        using var app = await BuildAppAsync();
        await SeedAsync(app.Services);
        await using var scope = app.Services.CreateAsyncScope();
        var identity = scope.ServiceProvider.GetRequiredService<NetRatelIdentityDbContext>();
        identity.Users.Add(new LocalUser { Id = "invited-user", PrincipalId = "member", EmailConfirmed = true, NormalizedEmail = "MEMBER@EXAMPLE.TEST" });
        await identity.SaveChangesAsync();
        using var administrator = app.GetTestClient();
        administrator.DefaultRequestHeaders.Add("X-NetRatel-Principal", "tenant-admin");
        var request = new AccessAdministrationEndpoints.IssueMembershipInvitationRequest("member@example.test");
        using var foreign = await administrator.PostAsJsonAsync("/api/v2/access/tenants/2/invitations", request);
        foreign.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        using var issued = await administrator.PostAsJsonAsync("/api/v2/access/tenants/1/invitations", request);
        issued.StatusCode.Should().Be(HttpStatusCode.Created);
        var invitation = await issued.Content.ReadFromJsonAsync<AccessAdministrationEndpoints.MembershipInvitationResponse>();
        var redeem = new AccessAdministrationEndpoints.RedeemMembershipInvitationRequest(invitation!.Token);
        using var forwarded = await administrator.PostAsJsonAsync("/api/v2/access/self/tenant-invitations", redeem);
        forwarded.StatusCode.Should().Be(HttpStatusCode.BadRequest);

        using var recipient = app.GetTestClient();
        recipient.DefaultRequestHeaders.Add("X-NetRatel-Principal", "member");
        using var unknown = await administrator.PostAsJsonAsync("/api/v2/access/tenants/1/invitations",
            new AccessAdministrationEndpoints.IssueMembershipInvitationRequest("unregistered@example.test"));
        unknown.StatusCode.Should().Be(issued.StatusCode);
        var unknownInvitation = await unknown.Content.ReadFromJsonAsync<AccessAdministrationEndpoints.MembershipInvitationResponse>();
        using var wrongRecipient = await recipient.PostAsJsonAsync("/api/v2/access/self/tenant-invitations",
            new AccessAdministrationEndpoints.RedeemMembershipInvitationRequest(unknownInvitation!.Token));
        wrongRecipient.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var user = await identity.Users.SingleAsync(account => account.PrincipalId == "member");
        user.IsEnabled = false;
        await identity.SaveChangesAsync();
        using var disabledRecipient = await recipient.PostAsJsonAsync("/api/v2/access/self/tenant-invitations", redeem);
        disabledRecipient.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        user.IsEnabled = true;
        await identity.SaveChangesAsync();
        using var expiring = await administrator.PostAsJsonAsync("/api/v2/access/tenants/1/invitations", request);
        var expiringInvitation = await expiring.Content.ReadFromJsonAsync<AccessAdministrationEndpoints.MembershipInvitationResponse>();
        var digest = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(expiringInvitation!.Token)));
        var expiringRow = await identity.TenantMembershipInvitations.SingleAsync(invite => invite.TokenDigest == digest);
        identity.Entry(expiringRow).Property(invite => invite.ExpiresAtUtc).CurrentValue = DateTimeOffset.UtcNow.AddMinutes(-1);
        await identity.SaveChangesAsync();
        using var expired = await recipient.PostAsJsonAsync("/api/v2/access/self/tenant-invitations",
            new AccessAdministrationEndpoints.RedeemMembershipInvitationRequest(expiringInvitation.Token));
        expired.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        using var accepted = await recipient.PostAsJsonAsync("/api/v2/access/self/tenant-invitations", redeem);
        accepted.StatusCode.Should().Be(HttpStatusCode.OK);
        using var replay = await recipient.PostAsJsonAsync("/api/v2/access/self/tenant-invitations", redeem);
        replay.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await identity.TenantMemberships.AsNoTracking().AnyAsync(member => member.PrincipalId == "member" && member.TenantId == 1)).Should().BeTrue();
        (await identity.PrincipalRoleAssignments.AsNoTracking().AnyAsync(assignment => assignment.PrincipalId == "member")).Should().BeFalse();
        (await identity.IdentityAccessAuditEvents.AsNoTracking().AnyAsync(entry => entry.After != null && entry.After.Contains(invitation.Token))).Should().BeFalse();
    }

    [Fact]
    public async Task Tenant_permission_catalog_is_limited_to_the_callers_effective_scope()
    {
        using var app = await BuildAppAsync();
        await SeedAsync(app.Services);
        using var client = app.GetTestClient();
        client.DefaultRequestHeaders.Add("X-NetRatel-Principal", "tenant-admin");

        var definitions = await client.GetFromJsonAsync<NetRatelPermissionDefinition[]>("/api/v2/access/permissions?tenantId=1");
        definitions!.Select(item => item.Id)
            .Should().BeEquivalentTo([NetRatelPermissions.TelemetryRead, NetRatelPermissions.UserRoleAdministration]);
        using var otherTenant = await client.GetAsync("/api/v2/access/permissions?tenantId=2");
        otherTenant.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        using var instance = await client.GetAsync("/api/v2/access/permissions");
        instance.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task Removing_a_redundant_role_preserves_the_only_local_administrators_direct_authority()
    {
        using var app = await BuildAppAsync();
        await using var scope = app.Services.CreateAsyncScope();
        var identity = scope.ServiceProvider.GetRequiredService<NetRatelIdentityDbContext>();
        var admin = new LocalUser { Id = "admin", PrincipalId = "admin-principal", IsEnabled = true, IsInstanceAdministrator = true };
        var role = Role("instance-role", 1000, NetRatelPermissions.UserRoleAdministration);
        role.IsBuiltIn = true;
        role.IsInstanceAdministratorRole = true;
        identity.ApplicationPrincipals.Add(new() { Id = admin.PrincipalId, LocalUserId = admin.Id });
        identity.Users.Add(admin);
        identity.AccessRoles.Add(role);
        identity.PrincipalRoleAssignments.Add(new() { Id = "redundant", PrincipalId = admin.PrincipalId, RoleId = role.Id });
        await identity.SaveChangesAsync();
        using var client = app.GetTestClient();
        client.DefaultRequestHeaders.Add("X-NetRatel-Principal", admin.PrincipalId);

        using var deletion = await client.DeleteAsync("/api/v2/access/principals/admin-principal/assignments/redundant");

        deletion.StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await new InstanceAdministratorInvariant(identity).ViableAdministratorCountAsync(TestContext.Current.CancellationToken)).Should().Be(1);
    }

    [Fact]
    public async Task Scoped_operator_discovers_only_named_credential_tenant_scopes()
    {
        using var app = await BuildAppAsync();
        await SeedAsync(app.Services);
        var client = app.GetTestClient();
        client.DefaultRequestHeaders.Add("X-NetRatel-Principal", "tenant-admin");

        var response = await client.GetAsync("/api/v2/account/integration-credentials/tenant-scopes");

        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        var tenants = await response.Content.ReadFromJsonAsync<List<IntegrationCredentialEndpoints.CredentialTenantScopeResponse>>();
        tenants.Should().BeEquivalentTo([new IntegrationCredentialEndpoints.CredentialTenantScopeResponse(1, "Tenant A")]);
    }

    [Fact]
    public async Task Credential_creation_reports_the_invalid_field_without_persisting_a_partial_credential()
    {
        using var app = await BuildAppAsync();
        await SeedAsync(app.Services);
        var client = app.GetTestClient();
        client.DefaultRequestHeaders.Add("X-NetRatel-Principal", "tenant-admin");

        var validExpiry = DateTimeOffset.UtcNow.AddDays(7);
        var grant = new IntegrationCredentialGrantRequest(1, NetRatelPermissions.TelemetryRead);
        await AssertFieldAsync(new(" ", IntegrationCredentialPurpose.Api, validExpiry, [grant]), "name");
        await AssertFieldAsync(new("Invalid endpoint", IntegrationCredentialPurpose.HttpMcp, validExpiry,
            [grant], "what ?"), "resource");
        await AssertFieldAsync(new("Expired", IntegrationCredentialPurpose.Api, DateTimeOffset.UtcNow.AddMinutes(-1),
            [grant]), "expiresAtUtc");

        await using var scope = app.Services.CreateAsyncScope();
        (await scope.ServiceProvider.GetRequiredService<NetRatelIdentityDbContext>()
            .IntegrationCredentials.CountAsync()).Should().Be(0);

        async Task AssertFieldAsync(IntegrationCredentialEndpoints.CreateIntegrationCredentialRequest request, string field)
        {
            using var response = await client.PostAsJsonAsync("/api/v2/account/integration-credentials/", request);
            response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
            using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            body.RootElement.GetProperty("errors").TryGetProperty(field, out var messages).Should().BeTrue();
            messages.GetArrayLength().Should().BePositive();
        }
    }

    private static async Task<IHost> BuildAppAsync()
    {
        var builder = WebApplication.CreateBuilder();
        var identityRoot = new InMemoryDatabaseRoot();
        var applicationRoot = new InMemoryDatabaseRoot();
        var identityDatabaseName = $"access-admin-identity-{Guid.NewGuid():N}";
        var applicationDatabaseName = $"access-admin-app-{Guid.NewGuid():N}";
        builder.WebHost.UseTestServer();
        builder.Services.AddAuthentication(TestAuthenticationHandler.SchemeName)
            .AddScheme<AuthenticationSchemeOptions, TestAuthenticationHandler>(TestAuthenticationHandler.SchemeName, _ => { });
        builder.Services.AddAuthorization(options =>
        {
            options.AddPolicy("AccessAdministration", policy =>
            {
                policy.AddAuthenticationSchemes(TestAuthenticationHandler.SchemeName);
                policy.RequireAuthenticatedUser();
            });
            options.AddPolicy("InteractiveAccount", policy =>
            {
                policy.AddAuthenticationSchemes(TestAuthenticationHandler.SchemeName);
                policy.RequireAuthenticatedUser();
            });
        });
        builder.Services.AddSingleton<IConfiguration>(new ConfigurationBuilder().AddInMemoryCollection().Build());
        builder.Services.AddDbContext<NetRatelIdentityDbContext>(options => options.UseInMemoryDatabase(identityDatabaseName, identityRoot));
        builder.Services.AddDbContext<OrchestratorDbContext>(options => options.UseInMemoryDatabase(applicationDatabaseName, applicationRoot));
        builder.Services.AddIdentityCore<LocalUser>()
            .AddRoles<IdentityRole>()
            .AddEntityFrameworkStores<NetRatelIdentityDbContext>();
        builder.Services.AddScoped<IEffectiveAccessService, EffectiveAccessService>();
        builder.Services.AddScoped<IIntegrationCredentialService, IntegrationCredentialService>();
        builder.Services.AddSingleton(TimeProvider.System);
        builder.Services.AddScoped<IIntegrationCredentialGrantValidator, IntegrationCredentialGrantValidator>();
        builder.Services.AddScoped<InstanceAdministratorInvariant>();
        builder.Services.AddScoped<IAuthorizationHandler, EffectiveAccessHandler>();

        var app = builder.Build();
        app.UseAuthentication();
        app.UseAuthorization();
        app.MapAccessAdministrationEndpoints();
        app.MapIntegrationCredentialEndpoints();
        await app.StartAsync();
        return app;
    }

    private static async Task SeedAsync(IServiceProvider services)
    {
        await using var scope = services.CreateAsyncScope();
        var identity = scope.ServiceProvider.GetRequiredService<NetRatelIdentityDbContext>();
        var app = scope.ServiceProvider.GetRequiredService<OrchestratorDbContext>();
        var tenantAdministrator = Role("tenant-admin-role", 800, NetRatelPermissions.UserRoleAdministration, NetRatelPermissions.TelemetryRead);
        var peerAdministrator = Role("peer-admin", 800, NetRatelPermissions.UserRoleAdministration, NetRatelPermissions.TelemetryRead);
        var operatorRole = Role("operator", 600, NetRatelPermissions.TelemetryRead);
        identity.ApplicationPrincipals.AddRange(
            new ApplicationPrincipal { Id = "tenant-admin" },
            new ApplicationPrincipal { Id = "member" });
        identity.AccessRoles.AddRange(tenantAdministrator, peerAdministrator, operatorRole);
        identity.PrincipalRoleAssignments.Add(new PrincipalRoleAssignment
        {
            PrincipalId = "tenant-admin",
            RoleId = tenantAdministrator.Id,
            TenantId = 1
        });
        app.Tenants.AddRange(new Tenant { Id = 1, Name = "Tenant A" }, new Tenant { Id = 2, Name = "Tenant B" });
        await identity.SaveChangesAsync();
        await app.SaveChangesAsync();
    }

    private static AccessRole Role(string id, int delegationRank, params string[] permissions)
    {
        var role = new AccessRole { Id = id, Name = id, DelegationRank = delegationRank };
        foreach (var permission in permissions)
        {
            role.Permissions.Add(new AccessRolePermission { Permission = permission });
        }

        return role;
    }

    private sealed class TestAuthenticationHandler(
        IOptionsMonitor<AuthenticationSchemeOptions> options,
        ILoggerFactory logger,
        UrlEncoder encoder)
        : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
    {
        public const string SchemeName = "AccessAdminTest";

        protected override Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            var principalId = Request.Headers["X-NetRatel-Principal"].ToString();
            return string.IsNullOrWhiteSpace(principalId)
                ? Task.FromResult(AuthenticateResult.Fail("Missing test principal."))
                : Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(
                    new ClaimsPrincipal(new ClaimsIdentity([new Claim("netratel_principal_id", principalId)], SchemeName)),
                    SchemeName)));
        }
    }
}
