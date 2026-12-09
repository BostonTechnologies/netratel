using System.Net;
using System.Net.Http.Json;
using NetRatel.Infrastructure.Identity.Authorization;
using NetRatel.Shared.Contracts.Jobs;
using Xunit;

[Trait("category", "integration")]
[Collection(ApiIntegrationCollection.Name)]
public sealed class JobRetentionAuthorizationHttpTests(ApiFactory factory)
{
    [Fact]
    public async Task TenantAdministrationGrantsOnlyItsOwnJobRetentionPolicy()
    {
        await using var tenant = await CurrentPermissionApiFixture.CreateAsync(factory,
            [NetRatelPermissions.TenantAdministration], [NetRatelPermissions.TenantAdministration]);
        using var credential = tenant.CredentialClient();
        var own = $"/api/v2/tenants/{tenant.TenantId}/jobs/retention";
        var foreign = $"/api/v2/tenants/{tenant.ForeignTenantId}/jobs/retention";
        using var ownRead = await credential.GetAsync(own + "/settings");
        Assert.Equal(HttpStatusCode.OK, ownRead.StatusCode);
        var policy = await ownRead.Content.ReadFromJsonAsync<JobRetentionPolicy>();
        Assert.NotNull(policy);
        Assert.False(policy.Enabled);
        var write = new SaveJobRetentionPolicy(policy.Revision, false, new(31, 32, 33), "Reviewed policy");
        using var foreignRead = await credential.GetAsync(foreign + "/status");
        using var foreignWrite = await credential.PutAsJsonAsync(foreign + "/settings", write);
        Assert.Equal(HttpStatusCode.Forbidden, foreignRead.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, foreignWrite.StatusCode);
        using var ownWrite = await credential.PutAsJsonAsync(own + "/settings", write);
        Assert.Equal(HttpStatusCode.OK, ownWrite.StatusCode);
        using var staleWrite = await credential.PutAsJsonAsync(own + "/settings", write);
        Assert.Equal(HttpStatusCode.Conflict, staleWrite.StatusCode);
    }
}
