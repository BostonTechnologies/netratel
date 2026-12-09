using System.Net;
using System.Net.Http.Json;
using NetRatel.Infrastructure.Identity.Authorization;
using Xunit;

[Trait("category", "integration")]
[Collection(ApiIntegrationCollection.Name)]
public sealed class ClientReleaseManagementAuthorizationHttpTests(ApiFactory factory)
{
    [Fact]
    public async Task TenantAdministratorCannotAccessInstanceReleaseRoutesOrManagedAdmission()
    {
        await using var tenant = await CurrentPermissionApiFixture.CreateAsync(factory,
            [NetRatelPermissions.TenantAdministration], [NetRatelPermissions.TenantAdministration]);
        using var credential = tenant.CredentialClient();
        foreach (var caller in new[] { credential, tenant.LocalAccount })
        {
            using var rest = await caller.GetAsync("/api/v1/client-updates/local-releases/retention");
            Assert.Equal(HttpStatusCode.Forbidden, rest.StatusCode);
            using var managed = await caller.PostAsJsonAsync(
                "/api/v2/mcp/operator/application/netratel_client_releases/storage_summary", new { request = new { } });
            Assert.Equal(HttpStatusCode.Forbidden, managed.StatusCode);
        }
    }
}
