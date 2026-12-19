using System.Reflection;
using System.Security.Claims;
using System.Text.Json;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using NetRatel.Infrastructure.Identity;
using NetRatel.Infrastructure.Identity.Authorization;
using NetRatel.Shared.Contracts.Access;
using Xunit;

namespace NetRatel.Tests.Infrastructure;

public sealed class EffectiveAccessServiceTests
{
    [Fact]
    public void Permission_catalog_covers_each_identifier_and_marks_control_as_sensitive()
    {
        var constants = typeof(NetRatelPermissions).GetFields(BindingFlags.Static | BindingFlags.Public)
            .Where(field => field.IsLiteral && field.FieldType == typeof(string))
            .Select(field => (string)field.GetRawConstantValue()!);
        NetRatelPermissionCatalog.Definitions.Select(definition => definition.Id).Should().BeEquivalentTo(constants);
        NetRatelPermissionCatalog.Definitions.Should().OnlyContain(definition =>
            !string.IsNullOrWhiteSpace(definition.Label) && !string.IsNullOrWhiteSpace(definition.Description));

        var control = NetRatelPermissionCatalog.ById[NetRatelPermissions.RemoteSupportControl];
        control.Actions.Should().Be(PermissionAction.Control);
        control.Sensitivity.Should().Be(PermissionSensitivity.Execution);
        control.Dependencies.Should().Equal(NetRatelPermissions.RemoteSupport);
        NetRatelPermissionCatalog.ById[NetRatelPermissions.ArtifactPublication].Scopes.Should().Be(PermissionScope.Instance);
    }

    [Theory]
    [InlineData(NetRatelPermissions.RemoteSupportPaste)]
    [InlineData(NetRatelPermissions.RemoteSupportVoice)]
    [InlineData(NetRatelPermissions.ManagedMicrophone)]
    public async Task Desktop_extensions_need_a_live_explicit_tenant_grant_even_for_an_admin(string permission)
    {
        await using var db = CreateDb();
        var client = Guid.NewGuid();
        var ct = TestContext.Current.CancellationToken;
        var user = Principal("principal-a");
        var access = new EffectiveAccessService(db, Configuration());
        db.Users.Add(new LocalUser { Id = "admin", PrincipalId = "principal-a", IsEnabled = true, IsInstanceAdministrator = true });
        var role = Role("Support specialist", permission);
        db.AccessRoles.Add(role);
        await db.SaveChangesAsync(ct);
        Assert.False(await access.HasExplicitClientGrantAsync(user, permission, 7, client, ct));
        db.PrincipalRoleAssignments.Add(new() { PrincipalId = "principal-a", RoleId = role.Id, TenantId = 7 });
        await db.SaveChangesAsync(ct);
        Assert.True(await access.HasExplicitClientGrantAsync(user, permission, 7, client, ct));
        Assert.False(await access.HasExplicitClientGrantAsync(user, permission, 8, client, ct));
        role.ResourceScopeJson = AccessResourceScopeStorage.Write(new(new(AccessResourceMode.Selected, [client])));
        await db.SaveChangesAsync(ct);
        Assert.True(await access.HasExplicitClientGrantAsync(user, permission, 7, client, ct));
        Assert.False(await access.HasExplicitClientGrantAsync(user, permission, 7, Guid.NewGuid(), ct));
        Assert.False(await access.HasExplicitClientGrantAsync(CredentialPrincipal("credential-a"), permission, 7, client, ct));
        db.PrincipalRoleAssignments.Remove(db.PrincipalRoleAssignments.Single());
        await db.SaveChangesAsync(ct);
        Assert.False(await access.HasExplicitClientGrantAsync(user, permission, 7, client, ct));
    }

    [Fact]
    public async Task Local_administrator_projects_all_registered_permissions_without_assignments_and_loses_authority_when_disabled()
    {
        await using var db = CreateDb();
        var admin = new LocalUser { Id = "local-admin", PrincipalId = "principal-a", IsEnabled = true, IsInstanceAdministrator = true };
        db.Users.Add(admin);
        var assigned = Role("Synthetic viewer", NetRatelPermissions.RemoteSupport);
        db.AccessRoles.Add(assigned);
        await db.SaveChangesAsync();
        var access = new EffectiveAccessService(db, Configuration());
        var principal = Principal(admin.PrincipalId);

        var snapshot = await access.GetSnapshotAsync(principal, tenantId: null);
        snapshot.IsInstanceAdministrator.Should().BeTrue();
        snapshot.Permissions.Should().BeEquivalentTo(NetRatelPermissions.All);
        (await access.AuthorizeAsync(principal, NetRatelPermissions.RemoteSupportControl, 42)).Should().BeTrue();
        (await access.AuthorizeAsync(principal, "unsupported.permission", 42)).Should().BeFalse();

        admin.IsEnabled = false;
        db.PrincipalRoleAssignments.Add(new() { PrincipalId = admin.PrincipalId, RoleId = assigned.Id, TenantId = 42 });
        await db.SaveChangesAsync();
        (await access.GetSnapshotAsync(principal, 42)).Permissions.Should().BeEmpty();
        (await access.GetAuthorizedTenantIdsAsync(principal, NetRatelPermissions.RemoteSupport)).Should().BeEmpty();
    }

    [Fact]
    public async Task Oidc_administrator_projects_registered_permissions_from_a_historical_role_without_reseeding()
    {
        await using var db = CreateDb();
        var external = new ApplicationPrincipal
        {
            Id = "external-admin", ExternalIssuer = "https://identity.example.test", ExternalSubject = "synthetic-admin"
        };
        var role = Role("InstanceAdministrator", NetRatelPermissions.RemoteSupport);
        role.IsBuiltIn = true;
        role.IsInstanceAdministratorRole = true;
        db.ApplicationPrincipals.Add(external);
        db.AccessRoles.Add(role);
        db.PrincipalRoleAssignments.Add(new() { PrincipalId = external.Id, RoleId = role.Id });
        await db.SaveChangesAsync();
        var identity = new ClaimsPrincipal(new ClaimsIdentity([
            new("iss", external.ExternalIssuer), new("sub", external.ExternalSubject), new("netratel_principal_id", external.Id)
        ], "Oidc"));
        var access = new EffectiveAccessService(db, Configuration());

        var snapshot = await access.GetSnapshotAsync(identity, 42);
        snapshot.IsInstanceAdministrator.Should().BeTrue();
        snapshot.Permissions.Should().BeEquivalentTo(NetRatelPermissions.All);
        (await access.AuthorizeAsync(identity, NetRatelPermissions.RemoteSupportControl, 42)).Should().BeTrue();
        role.Permissions.Should().ContainSingle().Which.Permission.Should().Be(NetRatelPermissions.RemoteSupport);
    }

    [Fact]
    public async Task Saved_job_authority_rehydrates_only_current_validated_external_roles_and_attenuates_credentials()
    {
        await using var db = CreateDb();
        var saved = new ApplicationPrincipal
        {
            Id = "principal-a", ExternalIssuer = "https://identity.example.test", ExternalSubject = "synthetic-operator",
            ExternalAuthorityClaimsJson = JsonSerializer.Serialize(new[] { new ExternalAuthorityClaim("roles", "Operator") }),
            ExternalAuthorityIssuedAtUtc = DateTimeOffset.UtcNow.AddMinutes(-1), ExternalAuthorityExpiresAtUtc = DateTimeOffset.UtcNow.AddMinutes(5)
        };
        db.ApplicationPrincipals.Add(saved);
        var credential = Credential("scheduled-job-credential");
        credential.Grants.Add(new() { CredentialId = credential.Id, TenantId = 7, Permission = NetRatelPermissions.JobManagement });
        db.IntegrationCredentials.Add(credential); await db.SaveChangesAsync();
        var access = new EffectiveAccessService(db, Configuration());
        var identity = new ClaimsPrincipal(new ClaimsIdentity([new("netratel_principal_id", saved.Id)], "NetclawSavedAuthority"));
        var attenuated = new ClaimsPrincipal(new ClaimsIdentity([new("netratel_principal_id", saved.Id),
            new("netratel_integration_credential_id", credential.Id)], "NetclawSavedAuthority"));
        identity.Claims.Should().NotContain(claim => claim.Type == "roles");
        (await access.AuthorizeAsync(identity, NetRatelPermissions.JobManagement, 7)).Should().BeTrue();
        (await access.AuthorizeAsync(attenuated, NetRatelPermissions.JobManagement, 7)).Should().BeTrue();
        (await access.AuthorizeAsync(attenuated, NetRatelPermissions.JobManagement, 8)).Should().BeFalse();
        credential.RevokedAtUtc = DateTimeOffset.UtcNow; await db.SaveChangesAsync();
        (await access.AuthorizeAsync(attenuated, NetRatelPermissions.JobManagement, 7)).Should().BeFalse();
        saved.ExternalAuthorityExpiresAtUtc = DateTimeOffset.UtcNow.AddSeconds(-1); await db.SaveChangesAsync();
        (await access.AuthorizeAsync(identity, NetRatelPermissions.JobManagement, 7)).Should().BeFalse();
    }
    [Fact]
    public async Task Flow_deletion_is_independent_and_current_credential_expiry_revocation_and_owner_grants_are_enforced()
    {
        await using var db = CreateDb();
        var role = Role("Synthetic flow author", NetRatelPermissions.FlowEdit, NetRatelPermissions.FlowPublish, NetRatelPermissions.FlowExecute);
        db.AccessRoles.Add(role);
        db.Users.Add(new LocalUser { Id = "owner", UserName = "owner", PrincipalId = "principal-a", IsEnabled = true });
        db.PrincipalRoleAssignments.Add(new() { PrincipalId = "principal-a", RoleId = role.Id, TenantId = 7 });
        var credential = Credential("flow-credential"); var expiry = credential.ExpiresAtUtc;
        credential.Grants.Add(new() { CredentialId = credential.Id, TenantId = 7, Permission = NetRatelPermissions.FlowDelete });
        db.IntegrationCredentials.Add(credential); await db.SaveChangesAsync();
        var access = new EffectiveAccessService(db, Configuration()); var principal = CredentialPrincipal(credential.Id);
        (await access.AuthorizeAsync(principal, NetRatelPermissions.FlowDelete, 7)).Should().BeFalse();
        (await access.AuthorizeAsync(Principal("principal-a"), NetRatelPermissions.FlowDelete, 7)).Should().BeFalse();
        role.Permissions.Add(new() { Permission = NetRatelPermissions.FlowDelete }); await db.SaveChangesAsync();
        (await access.AuthorizeAsync(principal, NetRatelPermissions.FlowDelete, 7)).Should().BeTrue();
        (await access.AuthorizeAsync(principal, NetRatelPermissions.FlowDelete, 8)).Should().BeFalse();
        credential.ExpiresAtUtc.Should().Be(expiry); credential.Grants.Should().Contain(grant => grant.Permission == NetRatelPermissions.TelemetryRead);
        credential.ExpiresAtUtc = DateTimeOffset.UtcNow.AddMinutes(-1); await db.SaveChangesAsync();
        (await access.AuthorizeAsync(principal, NetRatelPermissions.FlowDelete, 7)).Should().BeFalse();
        credential.ExpiresAtUtc = expiry; credential.RevokedAtUtc = DateTimeOffset.UtcNow; await db.SaveChangesAsync();
        (await access.AuthorizeAsync(principal, NetRatelPermissions.FlowDelete, 7)).Should().BeFalse();
        credential.RevokedAtUtc = null; role.Permissions.Remove(role.Permissions.Single(permission => permission.Permission == NetRatelPermissions.FlowDelete)); await db.SaveChangesAsync();
        (await access.AuthorizeAsync(principal, NetRatelPermissions.FlowDelete, 7)).Should().BeFalse();
    }

    [Fact]
    public async Task Tenant_permission_and_role_scope_are_evaluated_together()
    {
        await using var db = CreateDb();
        var observer = Role("Observer", NetRatelPermissions.TelemetryRead);
        var editor = Role("ScriptEditor", NetRatelPermissions.ScriptEdit);
        db.AccessRoles.AddRange(observer, editor);
        db.PrincipalRoleAssignments.AddRange(
            new PrincipalRoleAssignment { PrincipalId = "principal-a", RoleId = observer.Id, TenantId = 1 },
            new PrincipalRoleAssignment { PrincipalId = "principal-a", RoleId = editor.Id, TenantId = 2 });
        await db.SaveChangesAsync();
        var access = new EffectiveAccessService(db, Configuration());
        var principal = Principal("principal-a");

        (await access.AuthorizeAsync(principal, NetRatelPermissions.TelemetryRead, 1)).Should().BeTrue();
        (await access.AuthorizeAsync(principal, NetRatelPermissions.ScriptEdit, 2)).Should().BeTrue();
        (await access.AuthorizeAsync(principal, NetRatelPermissions.ScriptEdit, 1)).Should().BeFalse();
        (await access.AuthorizeAsync(principal, NetRatelPermissions.TelemetryRead, 2)).Should().BeFalse();
        (await access.AuthorizeAsync(principal, NetRatelPermissions.ScriptEdit, tenantId: null)).Should().BeFalse();
        (await access.GetAuthorizedTenantIdsAsync(principal, NetRatelPermissions.TelemetryRead)).Should().Equal(1);
        (await access.GetAuthorizedTenantIdsAsync(principal, NetRatelPermissions.ScriptEdit)).Should().Equal(2);
        (await access.GetAuthorizedTenantIdsAsync(principal, NetRatelPermissions.JobManagement)).Should().BeEmpty();
    }

    [Fact]
    public async Task Resource_permissions_and_profile_pairs_follow_current_direct_and_group_grant_boundaries()
    {
        await using var db = CreateDb();
        const int tenant = 7;
        const string vendor = "synthetic-vendor";
        var selected = Guid.NewGuid();
        var excluded = Guid.NewGuid();
        var approvedProfile = Guid.NewGuid();
        var excludedProfile = Guid.NewGuid();
        db.ApplicationPrincipals.Add(new() { Id = vendor, RequiresResourceAuthorization = true });
        db.Users.Add(new() { Id = "vendor", UserName = "vendor", PrincipalId = vendor, IsEnabled = true });
        db.TenantMemberships.Add(new() { TenantId = tenant, PrincipalId = vendor });

        var observer = Role("Scoped observer", NetRatelPermissions.ClientRead, NetRatelPermissions.TerminalAccess,
            NetRatelPermissions.RunAs, NetRatelPermissions.SecretUse);
        observer.TenantId = tenant;
        observer.ResourceScopeJson = Encode([selected, excluded], [approvedProfile]);
        var group = new AccessGroup { TenantId = tenant, Name = "Synthetic equipment vendors" };
        var membership = new AccessGroupMembership { GroupId = group.Id, PrincipalId = vendor };
        db.AccessGroups.Add(group);
        db.AccessGroupMemberships.Add(membership);
        db.AccessGroupRoleAssignments.Add(new() { GroupId = group.Id, RoleId = observer.Id, ResourceScopeJson = Encode([selected], [approvedProfile]) });

        var edit = Role("Edit another client", NetRatelPermissions.ClientUpdate, NetRatelPermissions.SecretUse);
        edit.TenantId = tenant;
        edit.ResourceScopeJson = Encode([excluded], [excludedProfile]);
        var empty = Role("Empty selection", NetRatelPermissions.ClientDelete);
        empty.TenantId = tenant;
        empty.ResourceScopeJson = Encode([], []);
        db.AccessRoles.AddRange(observer, edit, empty);
        db.PrincipalRoleAssignments.AddRange(new PrincipalRoleAssignment { TenantId = tenant, PrincipalId = vendor, RoleId = edit.Id },
            new PrincipalRoleAssignment { TenantId = tenant, PrincipalId = vendor, RoleId = empty.Id });
        await db.SaveChangesAsync();

        var access = new EffectiveAccessService(db, Configuration());
        var principal = Principal(vendor);
        (await access.GetAuthorizedResourceIdsAsync(principal, NetRatelPermissions.ClientRead, tenant, AccessResourceKind.Client)).Should().Equal(selected);
        (await access.GetAuthorizedResourceIdsAsync(principal, NetRatelPermissions.ClientUpdate, tenant, AccessResourceKind.Client)).Should().Equal(excluded);
        (await access.GetAuthorizedResourceIdsAsync(principal, NetRatelPermissions.ClientDelete, tenant, AccessResourceKind.Client)).Should().BeEmpty();
        (await access.GetAuthorizedResourceIdsAsync(principal, NetRatelPermissions.ClientRead, tenant + 1, AccessResourceKind.Client)).Should().BeEmpty();
        (await access.AuthorizeAsync(principal, NetRatelPermissions.ClientRead, tenant)).Should().BeFalse();
        (await access.GetTerminalCredentialProfileIdsAsync(principal, tenant, selected)).Should().Equal(approvedProfile);
        (await access.GetTerminalCredentialProfileIdsAsync(principal, tenant, excluded)).Should().BeEmpty();

        db.AccessGroupMemberships.Remove(membership);
        await db.SaveChangesAsync();
        (await access.GetAuthorizedResourceIdsAsync(principal, NetRatelPermissions.ClientRead, tenant, AccessResourceKind.Client)).Should().BeEmpty();
        (await access.GetTerminalCredentialProfileIdsAsync(principal, tenant, selected)).Should().BeEmpty();
        (await access.HasRestrictedGrantsAsync(principal)).Should().BeTrue();

        static string Encode(Guid[] clients, Guid[] profiles) => AccessResourceScopeStorage.Write(new(
            new(AccessResourceMode.Selected, clients), CredentialProfiles: new(AccessResourceMode.Selected, profiles)));
    }

    [Fact]
    public async Task Legacy_operator_is_a_deliberate_compatibility_path()
    {
        await using var db = CreateDb();
        var access = new EffectiveAccessService(db, Configuration());
        var operatorPrincipal = new ClaimsPrincipal(new ClaimsIdentity([new Claim("roles", "Operator")], "Oidc"));

        (await access.AuthorizeAsync(operatorPrincipal, NetRatelPermissions.RemoteSupport, 42)).Should().BeTrue();
    }

    [Fact]
    public async Task Catalog_reconciliation_never_overwrites_existing_or_custom_roles()
    {
        await using var db = CreateDb();
        var existing = Role("Observer", NetRatelPermissions.AuditRead);
        existing.IsBuiltIn = true;
        var custom = Role("CustomRead", NetRatelPermissions.TelemetryRead);
        db.AccessRoles.AddRange(existing, custom);
        await db.SaveChangesAsync();
        var access = new EffectiveAccessService(db, Configuration());

        await access.ReconcileBuiltInRolesAsync();
        await access.ReconcileBuiltInRolesAsync();

        (await db.AccessRoles.SingleAsync(role => role.Name == "Observer")).Permissions
            .Select(permission => permission.Permission).Should().ContainSingle().Which.Should().Be(NetRatelPermissions.AuditRead);
        (await db.AccessRoles.SingleAsync(role => role.Name == "CustomRead")).IsBuiltIn.Should().BeFalse();
    }

    [Fact]
    public async Task Integration_credential_is_attenuated_even_when_its_owner_is_an_instance_administrator()
    {
        await using var db = CreateDb();
        db.Users.Add(new LocalUser { Id = "owner", UserName = "owner", PrincipalId = "principal-a", IsEnabled = true, IsInstanceAdministrator = true });
        db.IntegrationCredentials.Add(new IntegrationCredential
        {
            Id = "credential-a",
            PublicId = "credential-a",
            TokenPrefix = "nrt_ic_test",
            SecretHash = "hash",
            OwnerPrincipalId = "principal-a",
            Purpose = IntegrationCredentialPurpose.Api,
            Name = "restricted",
            ExpiresAtUtc = DateTimeOffset.UtcNow.AddDays(1),
            Grants = [new IntegrationCredentialGrant { CredentialId = "credential-a", TenantId = 7, Permission = NetRatelPermissions.TelemetryRead }]
        });
        await db.SaveChangesAsync();
        var access = new EffectiveAccessService(db, Configuration());
        var credentialPrincipal = new ClaimsPrincipal(new ClaimsIdentity(
            [new Claim("netratel_principal_id", "principal-a"), new Claim("netratel_integration_credential_id", "credential-a")], "IntegrationCredential"));

        (await access.AuthorizeAsync(credentialPrincipal, NetRatelPermissions.TelemetryRead, 7)).Should().BeTrue();
        (await access.AuthorizeAsync(credentialPrincipal, NetRatelPermissions.ScriptEdit, 7)).Should().BeFalse();
        (await access.AuthorizeAsync(credentialPrincipal, NetRatelPermissions.TelemetryRead, 8)).Should().BeFalse();
        (await access.AuthorizeAsync(credentialPrincipal, NetRatelPermissions.McpDiscoveryRead, null)).Should().BeFalse();

        db.IntegrationCredentials.Single().InstanceGrants.Add(new IntegrationCredentialInstanceGrant
        {
            CredentialId = "credential-a",
            Permission = NetRatelPermissions.McpDiscoveryRead
        });
        await db.SaveChangesAsync();

        (await access.AuthorizeAsync(credentialPrincipal, NetRatelPermissions.McpDiscoveryRead, null)).Should().BeTrue();

        db.IntegrationCredentials.Single().InstanceGrants.Add(new IntegrationCredentialInstanceGrant
        {
            CredentialId = "credential-a",
            Permission = NetRatelPermissions.TenantAdministration
        });
        await db.SaveChangesAsync();

        (await access.AuthorizeAsync(credentialPrincipal, NetRatelPermissions.TenantAdministration, null)).Should().BeTrue();
    }

    [Fact]
    public async Task Credentials_issued_before_and_after_role_reduction_lose_removed_authority_immediately()
    {
        await using var db = CreateDb();
        var observer = Role("Observer", NetRatelPermissions.TelemetryRead);
        db.Users.Add(new LocalUser { Id = "owner", UserName = "owner", PrincipalId = "principal-a", IsEnabled = true });
        db.AccessRoles.Add(observer);
        db.PrincipalRoleAssignments.Add(new PrincipalRoleAssignment { PrincipalId = "principal-a", RoleId = observer.Id, TenantId = 7 });
        db.IntegrationCredentials.AddRange(
            Credential("credential-before"),
            Credential("credential-after"));
        await db.SaveChangesAsync();

        var access = new EffectiveAccessService(db, Configuration());
        (await access.AuthorizeAsync(CredentialPrincipal("credential-before"), NetRatelPermissions.TelemetryRead, 7)).Should().BeTrue();
        (await access.AuthorizeAsync(CredentialPrincipal("credential-after"), NetRatelPermissions.TelemetryRead, 7)).Should().BeTrue();

        db.PrincipalRoleAssignments.Remove(db.PrincipalRoleAssignments.Single());
        await db.SaveChangesAsync();

        (await access.AuthorizeAsync(CredentialPrincipal("credential-before"), NetRatelPermissions.TelemetryRead, 7)).Should().BeFalse();
        (await access.AuthorizeAsync(CredentialPrincipal("credential-after"), NetRatelPermissions.TelemetryRead, 7)).Should().BeFalse();
    }

    private static NetRatelIdentityDbContext CreateDb() => new(new DbContextOptionsBuilder<NetRatelIdentityDbContext>()
        .UseInMemoryDatabase(Guid.NewGuid().ToString("N"))
        .Options);

    private static IConfiguration Configuration() => new ConfigurationBuilder().AddInMemoryCollection().Build();

    private static ClaimsPrincipal Principal(string principalId) => new(new ClaimsIdentity(
        [new Claim("netratel_principal_id", principalId)], "local"));

    private static ClaimsPrincipal CredentialPrincipal(string credentialId) => new(new ClaimsIdentity(
        [new Claim("netratel_principal_id", "principal-a"), new Claim("netratel_integration_credential_id", credentialId)], "IntegrationCredential"));

    private static IntegrationCredential Credential(string id) => new()
    {
        Id = id,
        PublicId = id,
        TokenPrefix = "nrt_ic_test",
        SecretHash = $"hash-{id}",
        OwnerPrincipalId = "principal-a",
        Purpose = IntegrationCredentialPurpose.Api,
        Name = id,
        ExpiresAtUtc = DateTimeOffset.UtcNow.AddDays(1),
        Grants = [new IntegrationCredentialGrant { CredentialId = id, TenantId = 7, Permission = NetRatelPermissions.TelemetryRead }]
    };

    private static AccessRole Role(string name, params string[] permissions)
    {
        var role = new AccessRole { Name = name, DelegationRank = 10 };
        foreach (var permission in permissions)
        {
            role.Permissions.Add(new AccessRolePermission { Permission = permission });
        }

        return role;
    }
}
