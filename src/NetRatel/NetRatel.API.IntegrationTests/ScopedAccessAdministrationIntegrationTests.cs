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

        using var created = await tenantAdmin.PostAsJsonAsync("/api/v2/access/roles",
            new AccessAdministrationEndpoints.CreateAccessRoleRequest($"Observer {suffix}", "Synthetic role", 10, tenant.Id, [NetRatelPermissions.TelemetryRead]), ct);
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
