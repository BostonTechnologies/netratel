using System.Net;
using System.Net.Http.Json;
using NetRatel.Infrastructure.Identity.Authorization;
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
            new HttpSensorTarget("https://health.example.test/status", Headers: []), Enabled: false, Tags: [], Conditions: []);
        var policy = new SensorTargetPolicyWrite(0, new(source, SensorProtocol.Https,
            "health.example.test", 443, PrivateNetworks: [], HttpSecrets: []));
        var policyId = Guid.NewGuid();
        var policyRoute = $"{route}/target-policies/{policyId:D}";

        using var unauthorisedTarget = await credential.PostAsJsonAsync(route, settings);
        Assert.Equal(HttpStatusCode.Forbidden, unauthorisedTarget.StatusCode);
        using var approved = await credential.PutAsJsonAsync(policyRoute, policy);
        Assert.Equal(HttpStatusCode.OK, approved.StatusCode);
        using var enabled = await credential.PostAsJsonAsync(route, settings with { Enabled = true });
        Assert.Equal(HttpStatusCode.Forbidden, enabled.StatusCode);

        using var created = await credential.PostAsJsonAsync(route, settings);
        Assert.Equal(HttpStatusCode.OK, created.StatusCode);
        var definition = Assert.IsType<SensorDefinition>(await created.Content.ReadFromJsonAsync<SensorDefinition>());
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
        await authority.ChangeCurrentAuthorityAsync("grant", NetRatelPermissions.SensorRead);
        using var revoked = await credential.GetAsync(item);
        Assert.Equal(HttpStatusCode.Forbidden, revoked.StatusCode);
    }
}
