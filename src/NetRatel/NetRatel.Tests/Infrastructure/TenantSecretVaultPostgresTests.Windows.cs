using System.Net;
using System.Net.Sockets;
using System.Security.Claims;
using NetRatel.API.Services.RemoteSupport;
using NetRatel.Shared.Contracts.RemoteSupport;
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
    public Task Existing_profiles_require_review_and_only_explicit_same_role_grants_are_discoverable() =>
        ExerciseProfilesAsync(null);

    [Fact(Explicit = true), Trait("Category", "manual-integration")]
    public Task Admin_and_vendor_saved_profiles_authenticate_with_pinned_NLA_shadow_desktop() =>
        ExerciseProfilesAsync(Environment.GetEnvironmentVariable("NETRATEL_TEST_RDP_PIN")
            ?? throw new InvalidOperationException("Missing lab certificate pin."));

    private async Task ExerciseProfilesAsync(string? pin)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var services = await CreateServicesAsync(ct);
        await using var scope = services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<OrchestratorDbContext>();
        var vault = scope.ServiceProvider.GetRequiredService<ITenantSecretService>();
        var tenant = new Tenant { Name = "Lab" };
        var other = new Tenant { Name = "Other" };
        db.Tenants.AddRange(tenant, other);
        await db.SaveChangesAsync(ct);
        var id = tenant.Id;
        Agent Windows(int tenantId) => new() { Id = Guid.NewGuid(), TenantId = tenantId, DeviceInfoJson = """{"os":"Windows 11"}""" };
        var first = Windows(id);
        var second = Windows(id);
        var foreign = Windows(other.Id);
        db.Agents.AddRange(first, second, foreign);
        await db.SaveChangesAsync(ct);
        var key = new ClientKey(id, first.Id);
        var local = Assert.Single(await vault.ListConnectionsAsync(id, false, ct));
        async Task<SecretReference> Store(string name, string value)
        {
            var entry = await vault.WriteAsync(id, local.Id, new() { Name = name, Value = value }, ct);
            return new(1, local.Id, entry.Locator, null, SecretVersionMode.LatestAtExecution, null);
        }
        var user = await Store("Account", "fixture");
        var password = await Store("Password", "synthetic-only");
        var request = new SaveCredentialProfileRequest("Lab", ExecutionIdentityMode.WindowsPassword, null, user,
            null, password, new([first.Id], null, true, true), null);
        List<CredentialProfile> profiles = [];
        for (int i = 1; i <= 3; i++)
            profiles.Add(await vault.SaveProfileAsync(id, null, request with { DisplayName = $"Lab {i}" }, ct));

        await using var identity = new NetRatelIdentityDbContext(new DbContextOptionsBuilder<NetRatelIdentityDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
        ClaimsPrincipal Account(string name, bool admin)
        {
            identity.ApplicationPrincipals.Add(new() { Id = name, RequiresResourceAuthorization = !admin });
            identity.Users.Add(new() { Id = name, UserName = name, PrincipalId = name, IsEnabled = true, IsInstanceAdministrator = admin });
            return new(new ClaimsIdentity([new Claim("netratel_principal_id", name)], LocalAuthenticationOptions.Scheme));
        }
        var administrator = Account("admin", true);
        var vendor = Account("vendor", false);
        var membership = new TenantMembership { TenantId = id, PrincipalId = "vendor" };
        identity.TenantMemberships.Add(membership);
        var role = new AccessRole { Name = "Approved", TenantId = id, DelegationRank = 10,
            ResourceScopeJson = AccessResourceScopeStorage.Write(new(new(AccessResourceMode.Selected, [first.Id]),
                CredentialProfiles: new(AccessResourceMode.Selected, profiles.Select(p => p.Id).ToArray()))) };
        var separate = new AccessRole { Name = "Separate", TenantId = id, DelegationRank = 10,
            ResourceScopeJson = AccessResourceScopeStorage.Write(new(new(AccessResourceMode.Selected, [first.Id]))) };
        separate.Permissions.Add(new() { Permission = NetRatelPermissions.RemoteSupport });
        foreach (var permission in new[] { NetRatelPermissions.RunAs, NetRatelPermissions.SecretUse, NetRatelPermissions.ManagedRemoteAccess })
            role.Permissions.Add(new() { Permission = permission });
        foreach (var item in new[] { role, separate })
        {
            identity.AccessRoles.Add(item);
            identity.PrincipalRoleAssignments.Add(new() { PrincipalId = "vendor", RoleId = item.Id, TenantId = id });
        }
        await identity.SaveChangesAsync(ct);
        var accounts = new ExecutionAccountService(db, vault, new EffectiveAccessService(identity, new ConfigurationBuilder().Build()));
        Assert.Equal(3, (await accounts.ListAsync(id, first.Id, true, ct)).Length);
        Assert.Equal(3, (await accounts.ListAsync(id, first.Id, false, ct)).Length);
        var before = await accounts.WindowsSelectionAsync(administrator, key, ct, true);
        Assert.Empty(before.Options);
        Assert.Equal(3, before.Reviews.Length);
        Assert.All(before.Reviews, review => Assert.Contains("is off", Assert.Single(review.Reasons)));
        var enabled = request with { Scope = request.Scope with { ManagedRemoteAccess = true } };
        foreach (var item in profiles)
            await vault.SaveProfileAsync(id, item.Id, enabled with { DisplayName = item.DisplayName, ExpectedRevision = item.Revision }, ct);
        var excluded = await vault.SaveProfileAsync(id, null, enabled with { DisplayName = "Other profile" }, ct);
        await vault.SaveProfileAsync(id, null, enabled with { DisplayName = "Other device", Scope = new([second.Id], null, false, false, true) }, ct);
        await vault.SaveProfileAsync(id, null, request with { DisplayName = "Restricted", Scope = new([first.Id], "S-1-5-21-123", true, true) }, ct);
        var adminView = await accounts.WindowsSelectionAsync(administrator, key, ct, true);
        Assert.Equal(4, adminView.Options.Length);
        Assert.Equal(2, adminView.Reviews.Length);
        Assert.True((await accounts.WindowsSelectionAsync(vendor, key, ct)).Denied);
        role.Permissions.Add(new() { Permission = NetRatelPermissions.RemoteSupport });
        await identity.SaveChangesAsync(ct);
        var delegated = await accounts.WindowsSelectionAsync(vendor, key, ct, true);
        Assert.Empty(delegated.Reviews);
        Assert.Equal(profiles.Select(p => p.Id).Order(), delegated.Options.Select(p => p.Id).Order());
        Assert.All(delegated.Options, option => Assert.Equal(SecretProviderKind.Local, option.Provider));
        var metadata = System.Text.Json.JsonSerializer.Serialize(delegated);
        Assert.DoesNotContain("fixture", metadata);
        Assert.DoesNotContain("synthetic-only", metadata);
        using var projection = System.Text.Json.JsonDocument.Parse(metadata);
        foreach (var option in projection.RootElement.GetProperty("Options").EnumerateArray())
            Assert.Equal(["DisplayName", "Id", "Provider", "Revision"], option.EnumerateObject().Select(x => x.Name).Order());
        Assert.Empty((await accounts.WindowsSelectionAsync(vendor, new(id, second.Id), ct)).Options);
        Assert.Empty((await accounts.WindowsSelectionAsync(vendor, new(other.Id, foreign.Id), ct)).Options);
        await Assert.ThrowsAsync<ExecutionAccountException>(() => accounts.ResolveWindowsAsync(vendor, key, excluded.Id, excluded.MappingRevision, ct));
        foreach (var actor in new[] { administrator, vendor })
        {
            var chosen = delegated.Options[0];
            var result = await accounts.ResolveWindowsAsync(actor, key, chosen.Id, chosen.Revision, ct);
            Assert.Equal(chosen.Id.ToString("D"), result.ProfileId);
            if (pin is not null)
                foreach (var quality in Enum.GetValues<RemoteSupportV3Quality>())
                    await VerifyDesktopAsync(new() { Username = result.Username, Password = result.Password,
                        Domain = result.Domain, Width = 1280, Height = 720, Quality = quality }, pin, ct);
        }
        identity.TenantMemberships.Remove(membership);
        await identity.SaveChangesAsync(ct);
        Assert.Empty((await accounts.WindowsSelectionAsync(vendor, key, ct)).Options);
    }

    private static async Task CheckExternalProfileAsync(OrchestratorDbContext db, ITenantSecretService vault, int tenantId,
        SecretProviderKind kind, SecretReference password, string expected, CancellationToken ct)
    {
        var client = new Agent { Id = Guid.NewGuid(), TenantId = tenantId, DeviceInfoJson = """{"os":"Windows 11"}""" };
        db.Agents.Add(client);
        await db.SaveChangesAsync(ct);
        await using var identity = new NetRatelIdentityDbContext(new DbContextOptionsBuilder<NetRatelIdentityDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
        identity.ApplicationPrincipals.Add(new() { Id = "admin" });
        identity.Users.Add(new() { Id = "admin", UserName = "admin", PrincipalId = "admin", IsEnabled = true, IsInstanceAdministrator = true });
        await identity.SaveChangesAsync(ct);
        var admin = new ClaimsPrincipal(new ClaimsIdentity([new Claim("netratel_principal_id", "admin")], LocalAuthenticationOptions.Scheme));
        var accounts = new ExecutionAccountService(db, vault, new EffectiveAccessService(identity, new ConfigurationBuilder().Build()));
        var key = new ClientKey(tenantId, client.Id);
        var saved = await vault.SaveProfileAsync(tenantId, null, new("Operator", ExecutionIdentityMode.WindowsPassword, "fixture", null,
            null, password, new([client.Id], null, false, false, true), null), ct);
        var option = Assert.Single((await accounts.WindowsSelectionAsync(admin, key, ct)).Options);
        Assert.Equal(kind, option.Provider);
        Assert.Equal(saved.Id, option.Id);
        Assert.Equal(expected, (await accounts.ResolveWindowsAsync(admin, key, option.Id, option.Revision, ct)).Password);
        await vault.DeleteProfileAsync(tenantId, saved.Id, saved.Revision, ct);
    }

    private static async Task VerifyDesktopAsync(GuacamoleSession.Login login, string pin, CancellationToken ct)
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        budget.CancelAfter(TimeSpan.FromSeconds(25));
        using var daemon = new TcpClient();
        await daemon.ConnectAsync(IPAddress.Loopback, 14822, budget.Token);
        var stream = daemon.GetStream();
        using var reader = await GuacamoleSession.ConnectAsync(stream, 13390, pin, login, budget.Token);
        var painted = false;
        while (true)
        {
            var fields = await GuacamoleSession.InstructionAsync(reader, budget.Token);
            Assert.DoesNotContain(fields[0], new[] { "error", "disconnect", "required" });
            painted |= GuacamoleSession.IsDesktopUpdate(fields);
            if (fields[0] == "sync" && painted) return;
        }
    }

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
        Assert.Empty((await accounts.WindowsSelectionAsync(principal, key, ct)).Options);
        var profile = await vault.SaveProfileAsync(id, original.Id, request with
        {
            Scope = new([agent.Id], null, false, false, true), ExpectedRevision = original.Revision
        }, ct);
        Assert.Equal(profile.Id, Assert.Single((await accounts.WindowsSelectionAsync(principal, key, ct)).Options).Id);
        Assert.Empty((await accounts.WindowsSelectionAsync(principal, new(id, Guid.NewGuid()), ct)).Options);
        Assert.Empty((await accounts.WindowsSelectionAsync(principal, new(id + 1, agent.Id), ct)).Options);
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
