using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using NetRatel.Infrastructure;
using NetRatel.Infrastructure.Identity.Authorization;
using NetRatel.Infrastructure.Persistence;
using NetRatel.Shared.Contracts.Sensors;
using Xunit;

[Trait("category", "integration")]
[Collection(ApiIntegrationCollection.Name)]
public sealed class SensorAuthorityHttpTests(ApiFactory factory)
{
    [Fact]
    public async Task Tenant_authority_and_target_approval_gate_sensor_configuration()
    {
        string[] grants = [NetRatelPermissions.SensorRead, NetRatelPermissions.SensorManage,
            NetRatelPermissions.SensorTargetPolicyManage];
        await using var authority = await CurrentPermissionApiFixture.CreateAsync(factory, grants, grants,
            includeForeignCredentialGrants: true);
        using var credential = authority.CredentialClient();
        var route = $"/api/v2/tenants/{authority.TenantId}/sensors";
        var foreign = $"/api/v2/tenants/{authority.ForeignTenantId}/sensors";
        var source = new SensorSource(SensorSourceKind.Server);
        var settings = new SensorSettings("Synthetic endpoint", source,
            new HttpSensorTarget("https://health.example.test/status"), Enabled: false) { Conditions = [] };
        var reviewRoute = route + "/target-approval";
        using var reviewResponse = await credential.PostAsJsonAsync(reviewRoute, settings);
        reviewResponse.EnsureSuccessStatusCode();
        var review = Assert.IsType<SensorTargetReview>(await reviewResponse.Content.ReadFromJsonAsync<SensorTargetReview>());
        Assert.False(review.Approved);
        var suggestion = Assert.IsType<SensorTargetApproval>(review.SuggestedApproval);
        Assert.Equal(source, suggestion.Source);
        Assert.Equal("health.example.test", suggestion.Host);
        Assert.Equal(443, suggestion.Port);
        Assert.Equal(SensorProtocol.Https, suggestion.Protocol);
        Assert.Empty(suggestion.PrivateNetworks);
        Assert.Empty(suggestion.HttpSecrets);
        Assert.Null(suggestion.RepeatSafePostPath);
        Assert.Empty((await credential.GetFromJsonAsync<SensorTargetPolicyDefinition[]>(route + "/target-policies"))!);
        var policy = new SensorTargetPolicyWrite(0, suggestion);
        var policyId = Guid.NewGuid();
        var policyRoute = $"{route}/target-policies/{policyId:D}";

        using var unauthorisedTarget = await credential.PostAsJsonAsync(route, settings);
        Assert.Equal(HttpStatusCode.Forbidden, unauthorisedTarget.StatusCode);
        var problem = await unauthorisedTarget.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("sensor_target_policy_required", problem.GetProperty("code").GetString());
        using var foreignReview = await credential.PostAsJsonAsync(foreign + "/target-approval", settings);
        Assert.Equal(HttpStatusCode.Forbidden, foreignReview.StatusCode);
        using var approved = await credential.PutAsJsonAsync(policyRoute, policy);
        Assert.Equal(HttpStatusCode.OK, approved.StatusCode);
        using var approvedReview = await credential.PostAsJsonAsync(reviewRoute, settings);
        approvedReview.EnsureSuccessStatusCode();
        Assert.Equal(new SensorTargetReview(true), await approvedReview.Content.ReadFromJsonAsync<SensorTargetReview>());
        using var enabled = await credential.PostAsJsonAsync(route, settings with { Enabled = true });
        Assert.Equal(HttpStatusCode.Forbidden, enabled.StatusCode);

        using var created = await credential.PostAsJsonAsync(route, settings);
        Assert.Equal(HttpStatusCode.OK, created.StatusCode);
        var definition = Assert.IsType<SensorDefinition>(await created.Content.ReadFromJsonAsync<SensorDefinition>());
        Assert.Empty(definition.Settings.Conditions);
        var item = $"{route}/{definition.SensorId:D}";
        Assert.Equal("https://health.example.test:443", definition.TargetLabel);
        using var foreignRead = await credential.GetAsync($"{foreign}/{definition.SensorId:D}");
        Assert.Equal(HttpStatusCode.Forbidden, foreignRead.StatusCode);
        using var foreignApproval = await credential.PutAsJsonAsync($"{foreign}/target-policies/{policyId:D}", policy);
        Assert.Equal(HttpStatusCode.Forbidden, foreignApproval.StatusCode);

        var page = Assert.IsType<SensorListPage>(await credential.GetFromJsonAsync<SensorListPage>(route + "?pageSize=20"));
        Assert.Equal(definition.SensorId, Assert.Single(page.Items).SensorId);
        var tenants = Assert.IsType<SensorTenant[]>(await credential.GetFromJsonAsync<SensorTenant[]>("/api/v2/sensors/tenants"));
        Assert.Equal(authority.TenantId, Assert.Single(tenants).TenantId);
        using var stale = await credential.PutAsJsonAsync(item, new SensorWrite(definition.Revision + 1, settings));
        Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);

        foreach (var host in new[] { "169.254.169.254", "127.0.0.1" })
        {
            var prohibited = policy with { Approval = policy.Approval with { Host = host } };
            using var blocked = await credential.PutAsJsonAsync($"{route}/target-policies/{Guid.NewGuid():D}", prohibited);
            Assert.Equal(HttpStatusCode.Forbidden, blocked.StatusCode);
        }
        using var test = await credential.PostAsJsonAsync(route + "/test", settings);
        Assert.Equal(HttpStatusCode.Forbidden, test.StatusCode);
        await authority.ChangeCurrentAuthorityAsync("grant", NetRatelPermissions.SensorTargetPolicyManage);
        var differentPort = settings with { Target = new HttpSensorTarget("https://health.example.test:444/status") };
        using var restrictedReview = await credential.PostAsJsonAsync(reviewRoute, differentPort);
        restrictedReview.EnsureSuccessStatusCode();
        Assert.Equal(new SensorTargetReview(false), await restrictedReview.Content.ReadFromJsonAsync<SensorTargetReview>());
        await authority.ChangeCurrentAuthorityAsync("grant", NetRatelPermissions.SensorRead);
        using var revoked = await credential.GetAsync(item);
        Assert.Equal(HttpStatusCode.Forbidden, revoked.StatusCode);
    }

    [Fact]
    public async Task Sensor_client_search_uses_reported_hostnames_and_respects_the_tenant()
    {
        string[] grants = [NetRatelPermissions.SensorRead];
        await using var authority = await CurrentPermissionApiFixture.CreateAsync(factory, grants, grants);
        using var credential = authority.CredentialClient();
        var picked = Guid.NewGuid();
        await using (var scope = authority.Host.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<OrchestratorDbContext>();
            db.Agents.AddRange(
                new Agent { Id = picked, TenantId = authority.TenantId, Name = picked.ToString("D"),
                    DeviceInfoJson = """{"hostName":"APP-01"}""", IsEnabled = true },
                new Agent { Id = Guid.NewGuid(), TenantId = authority.TenantId, Name = "Fixture directory",
                    DeviceInfoJson = """{"otherField":"app"}""", IsEnabled = true },
                new Agent { Id = Guid.NewGuid(), TenantId = authority.ForeignTenantId,
                    DeviceInfoJson = """{"hostName":"APP-02"}""", IsEnabled = true });
            await db.SaveChangesAsync();
        }
        var route = $"/api/v2/tenants/{authority.TenantId}/sensors/clients";
        var match = Assert.Single((await credential.GetFromJsonAsync<SensorClientOption[]>(route + "?search=app"))!);
        Assert.Equal(picked, match.AgentId);
        Assert.Equal("APP-01", match.Name);
        Assert.Equal("APP-01", match.HostName);
        Assert.Equal(match, Assert.Single((await credential.GetFromJsonAsync<SensorClientOption[]>($"{route}?search={picked:D}"))!));
    }
}
