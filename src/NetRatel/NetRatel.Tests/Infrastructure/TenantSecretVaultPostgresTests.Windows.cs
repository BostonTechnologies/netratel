using System.Security.Claims;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using NetRatel.API.Security.Local;
using NetRatel.API.Services.Secrets;
using NetRatel.Application.Presence;
using NetRatel.Application.Secrets;
using NetRatel.Infrastructure.Identity;
using NetRatel.Infrastructure.Identity.Authorization;
using NetRatel.Infrastructure.Persistence;
using NetRatel.Shared.Contracts.Access;
using NetRatel.Shared.Contracts.Secrets;
using Xunit;

namespace NetRatel.Tests.Infrastructure;

public sealed partial class TenantSecretVaultPostgresTests
{
    [Fact]
    public async Task Windows_profile_requires_joint_grant_and_current_mapping_and_resolves_rotation_at_use()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var services = await CreateServicesAsync(ct);
        await using var scope = services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<OrchestratorDbContext>();
        var vault = scope.ServiceProvider.GetRequiredService<ITenantSecretService>();
        var tenant = new Tenant { Name = "Windows lab" };
        db.Tenants.Add(tenant);
        await db.SaveChangesAsync(ct);
        var id = tenant.Id;
        var agent = new Agent { Id = Guid.NewGuid(), TenantId = id, DeviceInfoJson = """{"os":"Windows 11"}""" };
        db.Agents.Add(agent);
        await db.SaveChangesAsync(ct);
        var key = new ClientKey(id, agent.Id);
        var local = Assert.Single(await vault.ListConnectionsAsync(id, false, ct));
        var entry = await vault.WriteAsync(id, local.Id, new() { Name = "Synthetic", Value = "first" }, ct);
        var reference = new SecretReference(1, local.Id, entry.Locator, null, SecretVersionMode.LatestAtExecution, null);
        var request = new SaveCredentialProfileRequest("Lab", ExecutionIdentityMode.WindowsPassword,
            "operator@example.test", null, null, reference, new([agent.Id], null, true, false), null);
        var original = await vault.SaveProfileAsync(id, null, request, ct);

        await using var identity = new NetRatelIdentityDbContext(new DbContextOptionsBuilder<NetRatelIdentityDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
        const string vendor = "fixture-vendor";
        identity.ApplicationPrincipals.Add(new() { Id = vendor, RequiresResourceAuthorization = true });
        identity.Users.Add(new() { Id = vendor, UserName = vendor, PrincipalId = vendor, IsEnabled = true });
        identity.TenantMemberships.Add(new() { TenantId = id, PrincipalId = vendor });
        var role = new AccessRole { Name = "Windows operator", TenantId = id, DelegationRank = 10,
            ResourceScopeJson = AccessResourceScopeStorage.Write(new(new(AccessResourceMode.Selected, [agent.Id]),
                CredentialProfiles: new(AccessResourceMode.Selected, [original.Id]))) };
        foreach (var permission in new[] { NetRatelPermissions.RemoteSupport, NetRatelPermissions.ManagedRemoteAccess,
            NetRatelPermissions.RunAs, NetRatelPermissions.SecretUse })
            role.Permissions.Add(new AccessRolePermission { Permission = permission });
        identity.AccessRoles.Add(role);
        var grant = new PrincipalRoleAssignment { TenantId = id, PrincipalId = vendor, RoleId = role.Id };
        identity.PrincipalRoleAssignments.Add(grant);
        await identity.SaveChangesAsync(ct);
        var principal = new ClaimsPrincipal(new ClaimsIdentity(
            [new Claim("netratel_principal_id", vendor)], LocalAuthenticationOptions.Scheme));
        var accounts = new ExecutionAccountService(db, vault, new EffectiveAccessService(identity, new ConfigurationBuilder().Build()));
        Assert.Empty(await accounts.WindowsProfilesAsync(principal, key, ct));
        var profile = await vault.SaveProfileAsync(id, original.Id, request with
        {
            Scope = new([agent.Id], null, false, false, true), ExpectedRevision = original.Revision
        }, ct);
        Assert.Equal(profile.Id, Assert.Single(await accounts.WindowsProfilesAsync(principal, key, ct)).Id);
        Assert.Empty(await accounts.WindowsProfilesAsync(principal, new(id, Guid.NewGuid()), ct));
        Assert.Empty(await accounts.WindowsProfilesAsync(principal, new(id + 1, agent.Id), ct));
        await Assert.ThrowsAsync<ExecutionAccountException>(() =>
            accounts.ResolveWindowsAsync(principal, key, original.Id, original.MappingRevision, ct));
        async Task<string> Resolve() =>
            (await accounts.ResolveWindowsAsync(principal, key, profile.Id, profile.MappingRevision, ct)).Password;
        Assert.Equal("first", await Resolve());
        await vault.WriteAsync(id, local.Id, new()
        {
            Locator = entry.Locator, Value = "rotated", ExpectedRevision = entry.Revision, ExpectedVersion = entry.Version
        }, ct);
        Assert.Equal("rotated", await Resolve());
        identity.PrincipalRoleAssignments.Remove(grant);
        await identity.SaveChangesAsync(ct);
        await Assert.ThrowsAsync<ExecutionAccountException>(Resolve);
        identity.PrincipalRoleAssignments.Add(grant);
        await identity.SaveChangesAsync(ct);
        Assert.Equal("rotated", await Resolve());
        await vault.DeleteProfileAsync(id, profile.Id, profile.Revision, ct);
        await Assert.ThrowsAsync<ExecutionAccountException>(Resolve);
    }
}
