using System.Net;
using System.Net.Http.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using NetRatel.API.Endpoints.Auth;
using NetRatel.API.Endpoints.Client;
using NetRatel.Application.Monitoring;
using NetRatel.Application.Telemetry;
using NetRatel.Application.Secrets;
using NetRatel.Shared.Contracts;
using NetRatel.Shared.Contracts.Secrets;
using NetRatel.Infrastructure.Identity;
using NetRatel.Infrastructure.Identity.Authorization;
using NetRatel.Infrastructure.Metrics;
using NetRatel.Infrastructure.Persistence;
using NetRatel.Shared.Contracts.Access;
using NetRatel.Shared.Contracts.FileSystem;
using NetRatel.Shared.Contracts.Monitoring;
using Xunit;

[Collection(ApiIntegrationCollection.Name)]
public sealed class ScopedAccessAdministrationIntegrationTests(ApiFactory factory)
{
    [Fact]
    public async Task Fleet_projects_scoped_terminal_only_for_an_explicit_profile_mapped_to_the_target()
    {
        using var host = factory.CreateRuntimeSibling(new Dictionary<string, string?>());
        var ct = TestContext.Current.CancellationToken;
        var email = $"terminal-{Guid.NewGuid():N}@example.test";
        using var vendor = await host.CreateLocalUserClientAsync(email, "A1! synthetic vendor passphrase");
        await using var scope = host.Services.CreateAsyncScope();
        var app = scope.ServiceProvider.GetRequiredService<OrchestratorDbContext>();
        var identity = scope.ServiceProvider.GetRequiredService<NetRatelIdentityDbContext>();
        var tenant = new Tenant { Name = "Synthetic saved-account targets" };
        app.Tenants.Add(tenant);
        await app.SaveChangesAsync(ct);
        var clients = new[] { "Linux", "Linux", "Windows" }.Select((os, i) => new Agent
        {
            Id = Guid.NewGuid(), TenantId = tenant.Id, Name = $"Terminal fixture {i}",
            DeviceInfoJson = System.Text.Json.JsonSerializer.Serialize(new { os })
        }).ToArray();
        app.Agents.AddRange(clients);
        await app.SaveChangesAsync(ct);
        var vault = scope.ServiceProvider.GetRequiredService<ITenantSecretService>();
        var profile = await vault.SaveProfileAsync(tenant.Id, null, new("Fixture terminal account", ExecutionIdentityMode.UnixPrivilegedLocal,
            "rbacfixture", null, null, null, new([clients[0].Id], "10077", false, true), null), ct);
        var principal = await identity.Users.Where(user => user.Email == email).Select(user => user.PrincipalId).SingleAsync(ct);
        identity.TenantMemberships.Add(new() { PrincipalId = principal, TenantId = tenant.Id });
        var all = new AccessResourceScope(new(AccessResourceMode.Selected, clients.Select(client => client.Id).ToArray()),
            new(AccessResourceMode.None), new(AccessResourceMode.All));
        var role = new AccessRole { Name = "Scoped terminal", TenantId = tenant.Id, ResourceScopeJson = AccessResourceScopeStorage.Write(all) };
        foreach (var permission in new[] { NetRatelPermissions.ClientRead, NetRatelPermissions.TerminalAccess, NetRatelPermissions.RunAs, NetRatelPermissions.SecretUse })
            role.Permissions.Add(new() { Permission = permission });
        identity.AccessRoles.Add(role);
        identity.PrincipalRoleAssignments.Add(new() { TenantId = tenant.Id, PrincipalId = principal, RoleId = role.Id });
        await identity.SaveChangesAsync(ct);
        await VerifyAsync(null);
        role.ResourceScopeJson = AccessResourceScopeStorage.Write(all with { CredentialProfiles = new(AccessResourceMode.Selected, [profile.Id]) });
        await identity.SaveChangesAsync(ct);
        await VerifyAsync(clients[0].Id);
        const string missing = "/api/v2/gateway-terminal/expired-fixture-handle";
        var expectedTarget = $"?restoreTenantId={tenant.Id}&restoreAgentId={clients[0].Id:D}&restoreShell=bash";
        using var staleHandle = await vendor.GetAsync(missing + expectedTarget, ct);
        Assert.Equal(HttpStatusCode.NotFound, staleHandle.StatusCode);
        using var unbound = await vendor.GetAsync(missing, ct);
        Assert.Equal(HttpStatusCode.Forbidden, unbound.StatusCode);
        using var stream = await vendor.GetAsync(missing + "/stream" + expectedTarget, ct);
        Assert.Equal(HttpStatusCode.Forbidden, stream.StatusCode);
        role.ResourceScopeJson = AccessResourceScopeStorage.Write(all);
        await identity.SaveChangesAsync(ct);
        await VerifyAsync(null);

        async Task VerifyAsync(Guid? eligible)
        {
            var fleet = await vendor.GetFromJsonAsync<ClientPresenceListDto>($"/api/v2/client-presence/?tenantId={tenant.Id}", ct);
            Assert.Equal(clients.Select(client => client.Id).Order(), fleet!.Items.Select(row => row.AgentId).Order());
            foreach (var row in fleet.Items)
            {
                Assert.Equal(row.AgentId == eligible, row.Actions!.Terminal);
                Assert.Equal(row.AgentId == eligible, row.Actions.SavedTerminalAccountRequired);
                Assert.Equal(row.AgentId != eligible, row.Actions.ScopedTerminalPrerequisiteMissing);
                Assert.False(row.Actions.Files);
            }
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task File_routes_apply_exact_client_grants_before_dispatch(bool throughGroup)
    {
        var ct = TestContext.Current.CancellationToken;
        using var host = factory.CreateRuntimeSibling(new Dictionary<string, string?>());
        using var admin = await host.CreateLocalAdministratorClientAsync();
        var email = $"file-{Guid.NewGuid():N}@example.test";
        using var operatorClient = await host.CreateLocalUserClientAsync(email, "A1! synthetic file operator passphrase");
        foreach (var client in new[] { admin, operatorClient })
            client.DefaultRequestHeaders.Add("X-NetRatel-Account-Request", "1");
        await using var scope = host.Services.CreateAsyncScope();
        var app = scope.ServiceProvider.GetRequiredService<OrchestratorDbContext>();
        var identity = scope.ServiceProvider.GetRequiredService<NetRatelIdentityDbContext>();
        var tenant = new Tenant { Name = $"Synthetic file browser tenant {Guid.NewGuid():N}" };
        var other = new Tenant { Name = $"Synthetic file browser other tenant {Guid.NewGuid():N}" };
        app.Tenants.AddRange(tenant, other);
        await app.SaveChangesAsync(ct);
        var allowed = NewClient(tenant, "Scoped client");
        var excluded = NewClient(tenant, "Excluded client");
        var foreign = NewClient(other, "Foreign client");
        app.Agents.AddRange(allowed, excluded, foreign);
        await app.SaveChangesAsync(ct);

        var principal = await identity.Users.Where(user => user.Email == email).Select(user => user.PrincipalId).SingleAsync(ct);
        identity.TenantMemberships.Add(new() { PrincipalId = principal, TenantId = tenant.Id });
        identity.PrincipalRoleAssignments.Add(new() { TenantId = tenant.Id, PrincipalId = principal,
            RoleId = (await CreateRoleAsync("Fleet read", [NetRatelPermissions.ClientRead], allowed, excluded)).Id });
        var files = await CreateRoleAsync("Client filesystem", [NetRatelPermissions.FileRead], allowed);
        if (throughGroup)
        {
            var group = new AccessGroup { TenantId = tenant.Id, Name = "Synthetic file operators" };
            identity.AccessGroups.Add(group);
            identity.AccessGroupMemberships.Add(new() { GroupId = group.Id, PrincipalId = principal });
            identity.AccessGroupRoleAssignments.Add(new() { GroupId = group.Id, RoleId = files.Id });
        }
        else identity.PrincipalRoleAssignments.Add(new() { TenantId = tenant.Id, PrincipalId = principal, RoleId = files.Id });
        await identity.SaveChangesAsync(ct);

        var fleet = await operatorClient.GetFromJsonAsync<ClientPresenceListDto>($"/api/v2/client-presence/?tenantId={tenant.Id}", ct);
        Assert.True(fleet!.Items.Single(client => client.AgentId == allowed.Id).Actions!.Files);
        Assert.False(fleet.Items.Single(client => client.AgentId == excluded.Id).Actions!.Files);
        var route = PathFor(allowed);
        foreach (var suffix in new[] { "?path=%2Ftmp", "/roots", "/stat?path=%2Ftmp%2Fsample", "/file?path=%2Ftmp%2Fsample" })
        {
            using var read = await operatorClient.GetAsync(route + suffix, ct);
            // No native transport in this fixture. This error proves that the
            // real API reached gateway admission with the exact read grant.
            Assert.Equal(HttpStatusCode.Conflict, read.StatusCode);
            Assert.Contains("session_unavailable", await read.Content.ReadAsStringAsync(ct), StringComparison.Ordinal);
        }
        using var excludedRead = await operatorClient.GetAsync(PathFor(excluded) + "/roots", ct);
        using var foreignRead = await operatorClient.GetAsync(PathFor(foreign) + "/roots", ct);
        Assert.Equal(HttpStatusCode.Forbidden, excludedRead.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, foreignRead.StatusCode);
        using var adminRead = await admin.GetAsync(PathFor(excluded) + "/roots", ct);
        Assert.Equal(HttpStatusCode.Conflict, adminRead.StatusCode);

        using var deniedWrite = await operatorClient.PostAsJsonAsync(route + "/directory", new GatewayFileSystemCreateDirectoryRequest("/tmp", "fixture"), ct);
        Assert.Equal(HttpStatusCode.Forbidden, deniedWrite.StatusCode);
        files.Permissions.Add(new() { Permission = NetRatelPermissions.FileWrite });
        await identity.SaveChangesAsync(ct);
        using var write = await operatorClient.PostAsJsonAsync(route + "/directory", new GatewayFileSystemCreateDirectoryRequest("/tmp", "fixture"), ct);
        Assert.Equal(HttpStatusCode.Conflict, write.StatusCode);
        var move = new GatewayFileSystemMutationRequest("move", [new("/tmp/a", "/tmp/b")]);
        using var deniedMove = await operatorClient.PostAsJsonAsync(route + "/entries", move, ct);
        Assert.Equal(HttpStatusCode.Forbidden, deniedMove.StatusCode);
        using var deniedReplace = await operatorClient.PutAsync(route + "/content?path=%2Ftmp%2Fa&replace=true&expectedVersion=fixture",
            new ByteArrayContent([1]), ct);
        Assert.Equal(HttpStatusCode.Forbidden, deniedReplace.StatusCode);

        var delete = new GatewayFileSystemMutationRequest("delete", [new("/tmp/a")]);
        identity.Remove(files.Permissions.Single(permission => permission.Permission == NetRatelPermissions.FileWrite));
        files.Permissions.Add(new() { Permission = NetRatelPermissions.FileDelete });
        await identity.SaveChangesAsync(ct);
        using var deleteOnly = await operatorClient.PostAsJsonAsync(route + "/entries", delete, ct);
        Assert.Equal(HttpStatusCode.OK, deleteOnly.StatusCode);
        using var stillDeniedMove = await operatorClient.PostAsJsonAsync(route + "/entries", move, ct);
        Assert.Equal(HttpStatusCode.Forbidden, stillDeniedMove.StatusCode);

        identity.Remove(files.Permissions.Single(permission => permission.Permission == NetRatelPermissions.FileRead));
        await identity.SaveChangesAsync(ct);
        using var revoked = await operatorClient.GetAsync(route + "/roots", ct);
        Assert.Equal(HttpStatusCode.Forbidden, revoked.StatusCode);

        static Agent NewClient(Tenant tenant, string name) => new() { TenantId = tenant.Id, Id = Guid.NewGuid(), Name = name };
        static string PathFor(Agent agent) => $"/api/v2/agents/{agent.TenantId}/{agent.Id:D}/filesystem";
        async Task<AccessRole> CreateRoleAsync(string name, IEnumerable<string> permissions, params Agent[] targets)
        {
            var selected = new AccessResourceScope(new(AccessResourceMode.Selected, targets.Select(agent => agent.Id).ToArray()),
                new(AccessResourceMode.None), new(AccessResourceMode.None));
            var role = new AccessRole { Name = name, TenantId = tenant.Id, ResourceScopeJson = AccessResourceScopeStorage.Write(selected) };
            foreach (var permission in permissions) role.Permissions.Add(new() { Permission = permission });
            identity.AccessRoles.Add(role);
            await identity.SaveChangesAsync(ct);
            return role;
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Reviewed_assignment_changes_preserve_ceilings_and_revoke_narrowed_clients(bool throughGroup)
    {
        // Keep login attempts in this scenario on their own production rate-limiter partition.
        using var host = factory.CreateRuntimeSibling(new Dictionary<string, string?>());
        var ct = TestContext.Current.CancellationToken;
        using var admin = await host.CreateLocalAdministratorClientAsync();
        admin.DefaultRequestHeaders.Add("X-NetRatel-Account-Request", "1");
        var email = $"assignment-{Guid.NewGuid():N}@example.test";
        using var vendor = await host.CreateLocalUserClientAsync(email, "A1! synthetic vendor passphrase");
        await using var scope = host.Services.CreateAsyncScope();
        var app = scope.ServiceProvider.GetRequiredService<OrchestratorDbContext>();
        var identity = scope.ServiceProvider.GetRequiredService<NetRatelIdentityDbContext>();
        var tenant = new Tenant { Name = $"Example lifecycle {Guid.NewGuid():N}" };
        app.Tenants.Add(tenant);
        await app.SaveChangesAsync(ct);
        var devices = Enumerable.Range(1, 13).Select(index =>
            new Agent { Id = Guid.NewGuid(), TenantId = tenant.Id, Name = $"Example client {index}" }).ToArray();
        app.Agents.AddRange(devices);
        await app.SaveChangesAsync(ct);
        var principal = await identity.Users.Where(user => user.Email == email).Select(user => user.PrincipalId).SingleAsync(ct);
        identity.TenantMemberships.Add(new() { PrincipalId = principal, TenantId = tenant.Id });
        var managerEmail = $"delegator-{Guid.NewGuid():N}@example.test";
        using var manager = await host.CreateLocalUserClientAsync(managerEmail, "A1! synthetic manager passphrase");
        manager.DefaultRequestHeaders.Add("X-NetRatel-Account-Request", "1");
        var managerId = await identity.Users.Where(user => user.Email == managerEmail).Select(user => user.PrincipalId).SingleAsync(ct);
        identity.TenantMemberships.Add(new() { PrincipalId = managerId, TenantId = tenant.Id });
        var management = new AccessRole { Name = "Scoped assignment reviewer", TenantId = tenant.Id, DelegationRank = 50 };
        management.Permissions.Add(new() { Permission = NetRatelPermissions.UserRoleAdministration });
        management.Permissions.Add(new() { Permission = NetRatelPermissions.ClientRead });
        identity.AccessRoles.Add(management);
        var managementGrant = new PrincipalRoleAssignment { PrincipalId = managerId, RoleId = management.Id, TenantId = tenant.Id };
        identity.PrincipalRoleAssignments.Add(managementGrant);
        await identity.SaveChangesAsync(ct);
        AccessResourceScope Selected(int count) => new(new(AccessResourceMode.Selected, devices.Take(count).Select(client => client.Id).ToArray()));
        using var created = await admin.PostAsJsonAsync("/api/v2/access/roles",
            new AccessAdministrationEndpoints.CreateAccessRoleRequest("Scoped fleet", null, 5, tenant.Id, [NetRatelPermissions.ClientRead])
            { ResourceScope = Selected(3) }, ct);
        created.EnsureSuccessStatusCode();
        var role = (await created.Content.ReadFromJsonAsync<AccessAdministrationEndpoints.AccessRoleResponse>(ct))!;
        var directPath = $"/api/v2/access/principals/{principal}/assignments";
        AccessAdministrationEndpoints.AccessGroupResponse? group = null;
        AccessAdministrationEndpoints.RoleAssignmentResponse? direct = null;
        if (throughGroup)
        {
            using var response = await admin.PostAsJsonAsync("/api/v2/access/groups", new { tenantId = tenant.Id, name = "Support" }, ct);
            response.EnsureSuccessStatusCode();
            group = (await response.Content.ReadFromJsonAsync<AccessAdministrationEndpoints.AccessGroupResponse>(ct))!;
            using var membership = await admin.PutAsync($"/api/v2/access/groups/{group.Id}/members/{principal}?tenantId={tenant.Id}&expectedRevision={group.Revision}", null, ct);
            membership.EnsureSuccessStatusCode();
            group = (await membership.Content.ReadFromJsonAsync<AccessAdministrationEndpoints.AccessGroupResponse>(ct))!;
        }
        await SaveAsync(new(false, Selected(3)));
        await VerifyFleetAsync(3);
        await ResizeRoleAsync(13);
        await VerifyFleetAsync(3);
        var staleRevision = group?.Revision ?? direct!.Revision;
        await SaveAsync(new(false, Selected(13)));
        await VerifyFleetAsync(13);
        await SaveAsync(new(false, Selected(3)), staleRevision);
        await VerifyFleetAsync(13);
        await ResizeRoleAsync(3);
        await VerifyFleetAsync(3);
        await SaveAsync(new(true, null), actor: manager);
        await ResizeRoleAsync(13);
        await VerifyFleetAsync(13);
        await ResizeRoleAsync(2);
        await VerifyFleetAsync(2);

        identity.PrincipalRoleAssignments.Remove(managementGrant);
        await identity.SaveChangesAsync(ct);
        using var blocked = await admin.PutAsJsonAsync($"/api/v2/access/roles/{role.Id}",
            new AccessAdministrationEndpoints.UpdateAccessRoleRequest(tenant.Id, role.Revision, role.Name, null, 5, role.Permissions)
            { ResourceScope = Selected(3) }, ct);
        Assert.Equal(HttpStatusCode.Conflict, blocked.StatusCode);
        Assert.Contains("follow_role_approval_required", await blocked.Content.ReadAsStringAsync(ct));
        await VerifyFleetAsync(2);
        await SaveAsync(new(true, null));
        await ResizeRoleAsync(3);
        await VerifyFleetAsync(3);

        async Task SaveAsync(AssignmentScopeChange change, long? stale = null, HttpClient? actor = null)
        {
            var reviewer = actor ?? admin;
            using var response = group is null ? await reviewer.PutAsJsonAsync(directPath,
                new AccessAdministrationEndpoints.AssignRoleRequest(role.Id, tenant.Id)
                {
                    ExpectedRoleRevision = role.Revision, AssignmentId = direct?.Id, ExpectedAssignmentRevision = stale ?? direct?.Revision,
                    ResourceScope = change.ResourceScope, FollowRoleScope = change.FollowRoleScope
                }, ct) : await reviewer.PutAsJsonAsync($"/api/v2/access/groups/{group.Id}/roles/{role.Id}?tenantId={tenant.Id}&expectedRevision={stale ?? group.Revision}&expectedRoleRevision={role.Revision}", change, ct);
            if (stale.HasValue) { Assert.Equal(HttpStatusCode.Conflict, response.StatusCode); return; }
            response.EnsureSuccessStatusCode();
            if (group is null)
            {
                direct = (await response.Content.ReadFromJsonAsync<AccessAdministrationEndpoints.RoleAssignmentResponse>(ct))!;
                Assert.Equal(change.FollowRoleScope, direct.FollowRoleScope);
            }
            else
            {
                group = (await response.Content.ReadFromJsonAsync<AccessAdministrationEndpoints.AccessGroupResponse>(ct))!;
                Assert.Equal(change.FollowRoleScope, Assert.Single(group.RoleScopes).FollowRoleScope);
            }
        }

        async Task ResizeRoleAsync(int count)
        {
            using var response = await admin.PutAsJsonAsync($"/api/v2/access/roles/{role.Id}",
                new AccessAdministrationEndpoints.UpdateAccessRoleRequest(tenant.Id, role.Revision, role.Name, null, 5, role.Permissions)
                { ResourceScope = Selected(count) }, ct);
            response.EnsureSuccessStatusCode();
            role = (await response.Content.ReadFromJsonAsync<AccessAdministrationEndpoints.AccessRoleResponse>(ct))!;
        }

        async Task VerifyFleetAsync(int count)
        {
            var fleet = await vendor.GetStringAsync($"/api/v1/tenants/{tenant.Id}/agents", ct);
            Assert.All(devices.Take(count), client => Assert.Contains(client.Id.ToString("D"), fleet));
            Assert.All(devices.Skip(count), client => Assert.DoesNotContain(client.Id.ToString("D"), fleet));
        }
    }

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
        var profile = new CredentialProfileRecord { TenantId = tenant.Id, Id = Guid.NewGuid(),
            DisplayName = "Example execution account", MappingJson = "{}", MappingRevision = 1, Revision = 1 };
        app.CredentialProfiles.Add(profile);
        await app.SaveChangesAsync(ct);
        var principalId = await identity.Users.Where(user => user.Email == email).Select(user => user.PrincipalId).SingleAsync(ct);
        identity.TenantMemberships.Add(new() { TenantId = tenant.Id, PrincipalId = principalId });
        await identity.SaveChangesAsync(ct);

        var roleDraft = new AccessAdministrationEndpoints.CreateAccessRoleRequest($"Vendor equipment {suffix}", null, 5, tenant.Id,
            [NetRatelPermissions.ClientRead, NetRatelPermissions.TelemetryRead])
        {
            ResourceScope = new(new(AccessResourceMode.Selected, devices.Take(3).Select(device => device.Id).ToArray()),
                new(AccessResourceMode.None), new(AccessResourceMode.Selected, [profile.Id]))
        };
        using var wrongOwner = await admin.PostAsJsonAsync("/api/v2/access/roles",
            roleDraft with { ResourceScope = new(new(AccessResourceMode.Selected, [foreign.Id])) }, ct);
        Assert.Equal(HttpStatusCode.BadRequest, wrongOwner.StatusCode);
        using var roleResponse = await admin.PostAsJsonAsync("/api/v2/access/roles", roleDraft, ct);
        Assert.Equal(HttpStatusCode.Created, roleResponse.StatusCode);
        var role = (await roleResponse.Content.ReadFromJsonAsync<AccessAdministrationEndpoints.AccessRoleResponse>(ct))!;
        var listedRole = await ReadListedRoleAsync();
        Assert.Equal(role.Revision, listedRole.Revision);
        Assert.Equal(devices.Take(3).Select(device => device.Id), listedRole.ResourceScope!.Clients!.Ids);
        Assert.Equal(AccessResourceMode.None, listedRole.ResourceScope.Sensors!.Mode);
        Assert.Equal(new[] { profile.Id }, listedRole.ResourceScope.CredentialProfiles!.Ids);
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

        Assert.Equal(new[] { "clients" }, (await vendor.GetFromJsonAsync<WorkspaceReadCapabilities>("/api/v1/global-search/capabilities", ct))!.SearchSections);
        var dashboard = (await vendor.GetFromJsonAsync<OperationsDashboardDto>($"/api/v2/tenants/{tenant.Id}/monitoring/dashboard", ct))!;
        Assert.Equal(3, dashboard.OfflineClients + dashboard.OnlineClients);
        Assert.False(dashboard.CanReadAlerts);
        Assert.False(dashboard.CanReadJobs);
        Assert.Equal(HttpStatusCode.Forbidden, (await vendor.GetAsync($"/api/v2/tenants/{otherTenant.Id}/monitoring/dashboard", ct)).StatusCode);

        var router = scope.ServiceProvider.GetRequiredService<IClientTelemetryRouter>();
        var now = DateTimeOffset.UtcNow;
        var targets = devices.Append(foreign).Select(device => new FleetTelemetryClient(device.TenantId, device.Id)).ToArray();
        foreach (var target in targets)
        {
            var snapshot = new TelemetrySnapshot(new(target.TenantId, target.AgentId), 1, 1, now, now,
                new(17.25, null, null), new(8192, 2048, 6144, 25), [new("/", 50, 10, 40, 20)], [new("eth0", 2048, 1024)], null);
            Assert.Equal(TelemetryMessageDisposition.Accepted, (await router.RecordAsync(new(snapshot), ct)).Disposition);
        }
        using var cardResponse = await vendor.PostAsJsonAsync("/api/v2/agent-telemetry/fleet", targets, ct);
        cardResponse.EnsureSuccessStatusCode();
        var cards = (await cardResponse.Content.ReadFromJsonAsync<AgentTelemetrySnapshotResponse[]>(ct))!;
        Assert.Equal(devices.Take(3).Select(device => device.Id).Order(), cards.Select(card => card.AgentId).Order());
        Assert.All(cards, card => Assert.Equal(17.25, card.Cpu!.UsagePercent));
        Assert.Equal(HttpStatusCode.Forbidden, (await vendor.GetAsync("/api/v2/agent-telemetry", ct)).StatusCode);
        var monitoringPath = $"/api/v2/tenants/{tenant.Id}/monitoring";
        var metricsPath = $"{monitoringPath}/metrics/agents/{devices[0].Id:D}";
        Assert.Equal(HttpStatusCode.Forbidden, (await vendor.GetAsync(metricsPath + "/catalogue", ct)).StatusCode);

        var path = $"/api/v2/access/roles/{role.Id}";
        var draft = new AccessAdministrationEndpoints.UpdateAccessRoleRequest(tenant.Id, role.Revision, role.Name, null, 5, role.Permissions)
        { ResourceScope = listedRole.ResourceScope with { Clients = new(AccessResourceMode.All) } };
        using var impactResponse = await admin.PostAsJsonAsync(path + "/impact", draft, ct);
        impactResponse.EnsureSuccessStatusCode();
        var impact = (await impactResponse.Content.ReadFromJsonAsync<AccessRoleChangeImpact>(ct))!;
        Assert.Equal(new AccessRoleGrantImpact(1, 0, 0), impact.Groups);
        using var edit = await admin.PutAsJsonAsync(path, draft, ct);
        Assert.Equal(HttpStatusCode.OK, edit.StatusCode);
        var reopened = await ReadListedRoleAsync();
        Assert.Equal(role.Revision + 1, reopened.Revision);
        Assert.Equal(AccessResourceMode.All, reopened.ResourceScope!.Clients!.Mode);
        Assert.Equal(AccessResourceMode.None, reopened.ResourceScope.Sensors!.Mode);
        Assert.Equal(new[] { profile.Id }, reopened.ResourceScope.CredentialProfiles!.Ids);
        using var staleEdit = await admin.PutAsJsonAsync(path, draft, ct);
        Assert.Equal(HttpStatusCode.Conflict, staleEdit.StatusCode);
        Assert.DoesNotContain(devices[3].Id.ToString("D"), await vendor.GetStringAsync(fleet, ct));

        using var historyOnly = await admin.PutAsJsonAsync(path, draft with
        {
            ExpectedRevision = reopened.Revision,
            Permissions = [NetRatelPermissions.ClientRead, NetRatelPermissions.MetricHistoryRead],
            ResourceScope = null
        }, ct);
        historyOnly.EnsureSuccessStatusCode();
        Assert.Equal(HttpStatusCode.Forbidden, (await vendor.GetAsync($"/api/v2/agents/{tenant.Id}/{devices[0].Id:D}/telemetry", ct)).StatusCode);
        var permissions = (await vendor.GetFromJsonAsync<MonitoringPermissionsDto>(monitoringPath + "/permissions", ct))!;
        Assert.False(permissions.CanRead);
        Assert.True(permissions.CanReadMetrics);
        var picker = (await vendor.GetFromJsonAsync<MonitoringClientPageDto>(monitoringPath + "/clients?metrics=true", ct))!;
        Assert.Equal(devices.Take(3).Select(device => device.Id).Order(), picker.Items.Select(item => item.AgentId).Order());
        await VerifyRetainedSampleAsync();

        using var remove = await admin.DeleteAsync($"{groupPath}/members/{principalId}?tenantId={tenant.Id}&expectedRevision={group.Revision}", ct);
        Assert.Equal(HttpStatusCode.OK, remove.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await vendor.GetAsync(fleet, ct)).StatusCode);
        var self = await vendor.GetFromJsonAsync<AccessAdministrationEndpoints.EffectiveAccessSummary>("/api/v2/access/self", ct);
        Assert.True(self!.IsResourceScoped);
        Assert.False(self.CanReadFleet);
        Assert.Empty(self.Workspace!.SearchSections);
        using var revokedCards = await vendor.PostAsJsonAsync("/api/v2/agent-telemetry/fleet", targets, ct);
        Assert.Empty((await revokedCards.Content.ReadFromJsonAsync<AgentTelemetrySnapshotResponse[]>(ct))!);
        Assert.Equal(HttpStatusCode.Forbidden, (await vendor.GetAsync(metricsPath + "/catalogue", ct)).StatusCode);

        async Task<AccessAdministrationEndpoints.AccessRoleResponse> ReadListedRoleAsync()
        {
            var roles = await admin.GetFromJsonAsync<AccessAdministrationEndpoints.AccessRoleResponse[]>($"/api/v2/access/roles?tenantId={tenant.Id}", ct);
            return Assert.Single(roles!, listed => listed.Id == role.Id);
        }

        async Task VerifyRetainedSampleAsync()
        {
            var worker = scope.ServiceProvider.GetRequiredService<MetricHistoryWorker>();
            var sampleAt = DateTimeOffset.UtcNow;
            var fence = new MonitoringEvidenceFence(new(tenant.Id, devices[0].Id), Guid.NewGuid(), 1, Guid.NewGuid(), 1);
            var window = new MetricMeasurementWindow(sampleAt.AddSeconds(-5), sampleAt, 5_000_000, sampleAt);
            var sample = new TelemetrySnapshot(fence.Client, fence.ConnectionEpoch, 2, sampleAt, sampleAt,
                new(43, null, null) { Window = window }, null, [], [], null, IsAuthoritative: true)
            { CpuQuality = MetricMeasurementQuality.Valid };
            worker.Offer(fence, sample, 512);

            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
            deadline.CancelAfter(TimeSpan.FromSeconds(8));
            using var poll = new PeriodicTimer(TimeSpan.FromMilliseconds(200));
            MetricSeriesDescription? cpu = null;
            do
            {
                var catalogue = await vendor.GetFromJsonAsync<MetricCatalogue>(metricsPath + "/catalogue", deadline.Token);
                cpu = catalogue?.Series.SingleOrDefault(series => series.Kind == MetricHistoryKind.CpuPercent);
            }
            while (cpu is null && await poll.WaitForNextTickAsync(deadline.Token));

            using var query = await vendor.PostAsJsonAsync(metricsPath + "/query",
                new MetricHistoryRange([cpu!.Id], sampleAt.AddMinutes(-1), DateTimeOffset.UtcNow), ct);
            query.EnsureSuccessStatusCode();
            var history = (await query.Content.ReadFromJsonAsync<MetricHistoryResponse>(ct))!;
            Assert.Contains(Assert.Single(history.Series).Points, point => point.Statistics.Last == 43);
            Assert.Equal(HttpStatusCode.Forbidden,
                (await vendor.GetAsync($"{monitoringPath}/metrics/agents/{devices[3].Id:D}/catalogue", ct)).StatusCode);
        }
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
