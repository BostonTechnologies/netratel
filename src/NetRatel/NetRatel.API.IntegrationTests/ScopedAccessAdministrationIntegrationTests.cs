using System.Net;
using System.Net.Http.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using NetRatel.API.Endpoints.Auth;
using NetRatel.Infrastructure.Identity;
using NetRatel.Infrastructure.Identity.Authorization;
using NetRatel.Infrastructure.Persistence;
using NetRatel.Shared.Contracts.Access;
using Xunit;

[Collection(ApiIntegrationCollection.Name)]
public sealed class ScopedAccessAdministrationIntegrationTests(ApiFactory factory)
{
    [Fact]
    public async Task Local_vendor_inherits_selected_clients_and_role_expansion_cannot_widen_an_existing_grant()
    {
        var ct = TestContext.Current.CancellationToken;
        var suffix = Guid.NewGuid().ToString("N");
        var email = $"fixture-vendor-{suffix}@example.test";
        using var admin = await factory.CreateLocalAdministratorClientAsync();
        using var vendor = await factory.CreateLocalUserClientAsync(email, "A1! synthetic vendor passphrase");
        admin.DefaultRequestHeaders.Add("X-NetRatel-Account-Request", "1");
        await using var scope = factory.Services.CreateAsyncScope();
        var app = scope.ServiceProvider.GetRequiredService<OrchestratorDbContext>();
        var identity = scope.ServiceProvider.GetRequiredService<NetRatelIdentityDbContext>();
        var tenant = new Tenant { Name = $"Example vendor access {suffix}" };
        var otherTenant = new Tenant { Name = $"Example excluded {suffix}" };
        app.Tenants.AddRange(tenant, otherTenant);
        await app.SaveChangesAsync(ct);
        var devices = new[] { "App Server 01", "App Server 02", "SQL Server", "Backup Server" }
            .Select(name => new Agent { Id = Guid.NewGuid(), TenantId = tenant.Id, Name = name }).ToArray();
        var foreign = new Agent { Id = Guid.NewGuid(), TenantId = otherTenant.Id, Name = "Foreign device" };
        app.Agents.AddRange(devices.Append(foreign));
        await app.SaveChangesAsync(ct);
        var principalId = await identity.Users.Where(user => user.Email == email).Select(user => user.PrincipalId).SingleAsync(ct);
        identity.TenantMemberships.Add(new() { TenantId = tenant.Id, PrincipalId = principalId });
        await identity.SaveChangesAsync(ct);

        var roleDraft = new AccessAdministrationEndpoints.CreateAccessRoleRequest($"Vendor equipment {suffix}", null, 5, tenant.Id,
            [NetRatelPermissions.ClientRead])
        {
            ResourceScope = new(new(AccessResourceMode.Selected, devices.Take(3).Select(device => device.Id).ToArray()))
        };
        using var wrongOwner = await admin.PostAsJsonAsync("/api/v2/access/roles",
            roleDraft with { ResourceScope = new(new(AccessResourceMode.Selected, [foreign.Id])) }, ct);
        Assert.Equal(HttpStatusCode.BadRequest, wrongOwner.StatusCode);
        using var roleResponse = await admin.PostAsJsonAsync("/api/v2/access/roles", roleDraft, ct);
        Assert.Equal(HttpStatusCode.Created, roleResponse.StatusCode);
        var role = (await roleResponse.Content.ReadFromJsonAsync<AccessAdministrationEndpoints.AccessRoleResponse>(ct))!;
        using var groupResponse = await admin.PostAsJsonAsync("/api/v2/access/groups", new { TenantId = tenant.Id, Name = $"Vendor team {suffix}" }, ct);
        Assert.Equal(HttpStatusCode.Created, groupResponse.StatusCode);
        var group = (await groupResponse.Content.ReadFromJsonAsync<AccessAdministrationEndpoints.AccessGroupResponse>(ct))!;
        var groupPath = $"/api/v2/access/groups/{group.Id}";
        using var assign = await admin.PutAsync($"{groupPath}/roles/{role.Id}?tenantId={tenant.Id}&expectedRevision={group.Revision}&expectedRoleRevision={role.Revision}", null, ct);
        Assert.Equal(HttpStatusCode.OK, assign.StatusCode);
        group = (await assign.Content.ReadFromJsonAsync<AccessAdministrationEndpoints.AccessGroupResponse>(ct))!;
        using var add = await admin.PutAsync($"{groupPath}/members/{principalId}?tenantId={tenant.Id}&expectedRevision={group.Revision}", null, ct);
        Assert.Equal(HttpStatusCode.OK, add.StatusCode);
        group = (await add.Content.ReadFromJsonAsync<AccessAdministrationEndpoints.AccessGroupResponse>(ct))!;

        var fleet = $"/api/v1/tenants/{tenant.Id}/agents";
        var listed = await vendor.GetStringAsync(fleet, ct);
        Assert.All(devices.Take(3), device => Assert.Contains(device.Id.ToString("D"), listed));
        Assert.DoesNotContain(devices[3].Id.ToString("D"), listed);
        Assert.Equal(HttpStatusCode.OK, (await vendor.GetAsync($"{fleet}/{devices[0].Id:D}", ct)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await vendor.GetAsync($"{fleet}/{devices[3].Id:D}", ct)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await vendor.GetAsync($"/api/v1/tenants/{otherTenant.Id}/agents/{foreign.Id:D}", ct)).StatusCode);

        using var edit = await admin.PutAsJsonAsync($"/api/v2/access/roles/{role.Id}",
            new AccessAdministrationEndpoints.UpdateAccessRoleRequest(tenant.Id, role.Revision, role.Name, null, 5, [NetRatelPermissions.ClientRead])
            { ResourceScope = new(new(AccessResourceMode.All)) }, ct);
        Assert.Equal(HttpStatusCode.OK, edit.StatusCode);
        Assert.DoesNotContain(devices[3].Id.ToString("D"), await vendor.GetStringAsync(fleet, ct));
        using var remove = await admin.DeleteAsync($"{groupPath}/members/{principalId}?tenantId={tenant.Id}&expectedRevision={group.Revision}", ct);
        Assert.Equal(HttpStatusCode.OK, remove.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await vendor.GetAsync(fleet, ct)).StatusCode);
        var self = await vendor.GetFromJsonAsync<AccessAdministrationEndpoints.EffectiveAccessSummary>("/api/v2/access/self", ct);
        Assert.True(self!.IsResourceScoped);
        Assert.False(self.CanReadFleet);
    }

    [Fact]
    public async Task Tenant_group_grants_follow_role_revisions_and_cannot_be_used_for_self_elevation()
    {
        var ct = TestContext.Current.CancellationToken;
        var suffix = Guid.NewGuid().ToString("N");
        var memberEmail = $"member-{suffix}@example.test";
        var delegateEmail = $"delegate-{suffix}@example.test";
        using var admin = await factory.CreateLocalAdministratorClientAsync();
        using var member = await factory.CreateLocalUserClientAsync(memberEmail, "A1! synthetic member passphrase");
        using var tenantAdmin = await factory.CreateLocalUserClientAsync(delegateEmail, "A1! synthetic delegate passphrase");
        admin.DefaultRequestHeaders.Add("X-NetRatel-Account-Request", "1");
        tenantAdmin.DefaultRequestHeaders.Add("X-NetRatel-Account-Request", "1");

        await using var scope = factory.Services.CreateAsyncScope();
        var app = scope.ServiceProvider.GetRequiredService<OrchestratorDbContext>();
        var db = scope.ServiceProvider.GetRequiredService<NetRatelIdentityDbContext>();
        var tenant = new Tenant { Name = $"Access scope {suffix}" };
        var otherTenant = new Tenant { Name = $"Other scope {suffix}" };
        app.Tenants.AddRange(tenant, otherTenant);
        await app.SaveChangesAsync(ct);

        var recipientId = await db.Users.Where(user => user.Email == memberEmail).Select(user => user.PrincipalId).SingleAsync(ct);
        var delegateId = await db.Users.Where(user => user.Email == delegateEmail).Select(user => user.PrincipalId).SingleAsync(ct);
        var seedRole = new AccessRole { Name = $"Scoped delegate {suffix}", TenantId = tenant.Id, DelegationRank = 100 };
        seedRole.Permissions.Add(new() { Permission = NetRatelPermissions.UserRoleAdministration });
        seedRole.Permissions.Add(new() { Permission = NetRatelPermissions.TelemetryRead });
        db.AccessRoles.Add(seedRole);
        db.TenantMemberships.AddRange(new TenantMembership { TenantId = tenant.Id, PrincipalId = delegateId },
            new TenantMembership { TenantId = tenant.Id, PrincipalId = recipientId });
        db.PrincipalRoleAssignments.Add(new() { PrincipalId = delegateId, RoleId = seedRole.Id, TenantId = tenant.Id });
        await db.SaveChangesAsync(ct);

        var observer = new AccessAdministrationEndpoints.CreateAccessRoleRequest(
            $"Observer {suffix}", "Synthetic role", 10, tenant.Id, [NetRatelPermissions.TelemetryRead]);
        using var outOfScope = await tenantAdmin.PostAsJsonAsync("/api/v2/access/roles",
            observer with { ResourceScope = new(new(AccessResourceMode.All)) }, ct);
        Assert.Equal(HttpStatusCode.Forbidden, outOfScope.StatusCode);
        using var created = await tenantAdmin.PostAsJsonAsync("/api/v2/access/roles", observer, ct);
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var role = await ReadAsync<AccessAdministrationEndpoints.AccessRoleResponse>(created);
        var retrieved = await tenantAdmin.GetFromJsonAsync<AccessAdministrationEndpoints.AccessRoleResponse>(created.Headers.Location, ct);
        Assert.Equal(role.Id, retrieved!.Id);
        Assert.Equal(role.Revision, retrieved.Revision);
        var rolePath = $"/api/v2/access/roles/{role.Id}";
        var roleQuery = $"?tenantId={tenant.Id}&expectedRevision={role.Revision}";
        var edit = new AccessAdministrationEndpoints.UpdateAccessRoleRequest(tenant.Id, role.Revision, role.Name, role.Description, 10,
            [NetRatelPermissions.MonitoringRead]);
        using var widened = await tenantAdmin.PutAsJsonAsync(rolePath, edit, ct);
        Assert.Equal(HttpStatusCode.Forbidden, widened.StatusCode);

        using var cloned = await tenantAdmin.PostAsJsonAsync($"{rolePath}/clone",
            new AccessAdministrationEndpoints.CloneAccessRoleRequest(tenant.Id, role.Revision, $"Observer copy {suffix}"), ct);
        Assert.Equal(HttpStatusCode.Created, cloned.StatusCode);
        var copy = await ReadAsync<AccessAdministrationEndpoints.AccessRoleResponse>(cloned);
        Assert.Equal(role.Permissions, copy.Permissions);
        using var deleted = await tenantAdmin.DeleteAsync($"/api/v2/access/roles/{copy.Id}?tenantId={tenant.Id}&expectedRevision={copy.Revision}", ct);
        Assert.Equal(HttpStatusCode.NoContent, deleted.StatusCode);

        using var createdGroup = await tenantAdmin.PostAsJsonAsync("/api/v2/access/groups", new { TenantId = tenant.Id, Name = $"Support {suffix}" }, ct);
        Assert.Equal(HttpStatusCode.Created, createdGroup.StatusCode);
        var group = await ReadAsync<AccessAdministrationEndpoints.AccessGroupResponse>(createdGroup);
        var groupPath = $"/api/v2/access/groups/{group.Id}";
        using var assigned = await tenantAdmin.PutAsync($"{groupPath}/roles/{role.Id}?tenantId={tenant.Id}&expectedRevision={group.Revision}", null, ct);
        Assert.Equal(HttpStatusCode.OK, assigned.StatusCode);
        group = await ReadAsync<AccessAdministrationEndpoints.AccessGroupResponse>(assigned);
        var groupQuery = $"?tenantId={tenant.Id}&expectedRevision={group.Revision}";
        using var self = await tenantAdmin.PutAsync($"{groupPath}/members/{delegateId}{groupQuery}", null, ct);
        Assert.Equal(HttpStatusCode.Forbidden, self.StatusCode);
        using var foreign = await tenantAdmin.PutAsync($"{groupPath}/members/{recipientId}?tenantId={otherTenant.Id}&expectedRevision={group.Revision}", null, ct);
        Assert.Equal(HttpStatusCode.Forbidden, foreign.StatusCode);
        using var added = await tenantAdmin.PutAsync($"{groupPath}/members/{recipientId}{groupQuery}", null, ct);
        Assert.Equal(HttpStatusCode.OK, added.StatusCode);
        var currentGroup = await ReadAsync<AccessAdministrationEndpoints.AccessGroupResponse>(added);
        var groups = await tenantAdmin.GetFromJsonAsync<AccessAdministrationEndpoints.AccessGroupResponse[]>($"/api/v2/access/groups?tenantId={tenant.Id}", ct);
        Assert.Contains(groups!, item => item.Id == group.Id && item.PrincipalIds.Contains(recipientId));

        var inspector = $"/api/v2/access/principals/{recipientId}/effective?tenantId=";
        await AssertOnlyRolePermissionAsync(NetRatelPermissions.TelemetryRead);
        var directory = $"/api/v2/access/effective-subjects?permission={NetRatelPermissions.TelemetryRead}&tenantId=";
        var matches = await tenantAdmin.GetFromJsonAsync<EffectiveAccessSubjects>(directory + tenant.Id, ct);
        Assert.Contains(recipientId, matches!.PrincipalIds);
        using var foreignMembers = await tenantAdmin.GetAsync(directory + otherTenant.Id, ct);
        Assert.Equal(HttpStatusCode.Forbidden, foreignMembers.StatusCode);
        var foreignInspection = await admin.GetFromJsonAsync<EffectiveAccessInspection>(inspector + otherTenant.Id, ct);
        Assert.Empty(foreignInspection!.Grants);
        using var inUse = await admin.DeleteAsync(rolePath + roleQuery, ct);
        Assert.Equal(HttpStatusCode.Conflict, inUse.StatusCode);

        using var edited = await admin.PutAsJsonAsync(rolePath, edit, ct);
        Assert.Equal(HttpStatusCode.OK, edited.StatusCode);
        var revised = await ReadAsync<AccessAdministrationEndpoints.AccessRoleResponse>(edited);
        Assert.True(revised.Revision > role.Revision);
        await AssertOnlyRolePermissionAsync(NetRatelPermissions.MonitoringRead);
        using var stale = await admin.PostAsync($"{rolePath}/archive{roleQuery}", null, ct);
        Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);

        using var removedMember = await admin.DeleteAsync($"{groupPath}/members/{recipientId}?tenantId={tenant.Id}&expectedRevision={currentGroup.Revision}", ct);
        Assert.Equal(HttpStatusCode.OK, removedMember.StatusCode);
        var afterRemoval = await admin.GetFromJsonAsync<EffectiveAccessInspection>(inspector + tenant.Id, ct);
        Assert.Empty(afterRemoval!.Grants);
        using var archived = await admin.PostAsync($"{rolePath}/archive?tenantId={tenant.Id}&expectedRevision={revised.Revision}", null, ct);
        Assert.Equal(HttpStatusCode.OK, archived.StatusCode);
        Assert.NotNull((await ReadAsync<AccessAdministrationEndpoints.AccessRoleResponse>(archived)).ArchivedAtUtc);

        async Task AssertOnlyRolePermissionAsync(string expected)
        {
            var inspection = await admin.GetFromJsonAsync<EffectiveAccessInspection>(inspector + tenant.Id, ct);
            var grant = Assert.Single(inspection!.Grants);
            Assert.Equal(expected, grant.Permission);
            Assert.Equal("Group inheritance", grant.Source);
            Assert.Equal(group.Id, grant.GroupId);
        }

        async Task<T> ReadAsync<T>(HttpResponseMessage result) where T : class =>
            Assert.IsType<T>(await result.Content.ReadFromJsonAsync<T>(ct));
    }
}
