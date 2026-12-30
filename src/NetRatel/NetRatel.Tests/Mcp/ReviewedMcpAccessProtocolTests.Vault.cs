using System.Globalization;
using System.Security.Claims;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using NetRatel.API.Endpoints;
using NetRatel.API.Services.Jobs;
using NetRatel.Application.Events;
using NetRatel.Application.Jobs;
using NetRatel.Application.Operations;
using NetRatel.Application.Secrets;
using NetRatel.Infrastructure.Events;
using NetRatel.Infrastructure.Identity;
using NetRatel.Infrastructure.Identity.Authorization;
using NetRatel.Infrastructure.Services;
using NetRatel.Shared.Contracts.Secrets;
using NetRatel.Web.Services.Tenants;
using Xunit;

namespace NetRatel.Tests.Mcp;

public sealed partial class ReviewedMcpAccessProtocolTests
{
    // Run inside the opt-in provider fixture. All callers share the real connection
    // and reference. The API checks the same scoped grant on each separate request.
    internal static async Task VerifyProviderMetadataAsync(IServiceProvider fixture, int tenantId,
        Guid connectionId, SecretEntryMetadata entry, CancellationToken ct)
    {
        var database = fixture.GetRequiredService<IConfiguration>().GetConnectionString("NetRatelDb")!;
        var signing = NetRatelMcpHttpTests.LocalCredentialDelegationOptions();
        await using var api = await StartCredentialProtocolApiAsync(database,
            "https://mcp.dev.example/mcp", signing, ct, services =>
            {
                services.AddSingleton(fixture.GetRequiredService<ITenantSecretService>());
                services.AddScoped<IJobNodeDirectory, JobNodeDirectory>();
                services.AddScoped<IJobTargetResolver, JobTargetResolver>();
                services.AddScoped<JobTargetApiService>();
                services.AddScoped<IEventRecorder, OutboxEventRecorder>();
            }, directStdio: true, mapRoutes: app => app.MapSecretVaultEndpoints());
        await using var scope = api.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var identity = services.GetRequiredService<NetRatelIdentityDbContext>();
        await identity.Database.MigrateAsync(ct);
        var (principal, _) = await SeedCredentialOwnerAsync(services, identity, false, ct);
        var owner = principal.FindFirstValue("netratel_principal_id")!;
        var expiry = DateTimeOffset.UtcNow.AddMinutes(30);
        var credential = await services.GetRequiredService<IIntegrationCredentialService>().CreateAsync(owner,
            new("Synthetic metadata", IntegrationCredentialPurpose.Api, expiry,
                [new(tenantId, NetRatelPermissions.SecretBrowse), new(tenantId, NetRatelPermissions.SecretManage)], null), ct);
        await services.GetRequiredService<IMcpOperatorPolicyAdministration>().CreateAsync(new("Synthetic browse",
            McpOperatorEnvironment.Development, McpOperatorPolicyEffect.Allow, 0,
            new(McpOperatorPrincipalSelectorKind.OAuthClientId, credential.CredentialId),
            new(McpOperatorTargetSelectorKind.Tenant, tenantId), null, McpOperatorOperationFamily.AutomationRead,
            null, new(), expiry, null), owner, ct);

        var address = api.Urls.Single();
        var web = new SecretVaultApi(new VaultRequests(address, credential.Secret));
        var page = await web.BrowseAsync(tenantId, connectionId, null, null, null, ct);
        Assert.Equal(entry.Version, Assert.Single(page.Entries).Version);
        var tenant = tenantId.ToString(CultureInfo.InvariantCulture);
        var cli = await RunNativeCliAsync(address, credential.Secret,
            ["secrets", "vault", "browse", "--tenant-id", tenant, "--connection-id", connectionId.ToString("D")], ct);
        Assert.Equal(0, cli.ExitCode);
        await using var mcp = await ConnectStdioApiAsync(api, credential.Secret, ct);
        var result = await OperationAsync(mcp, "netratel_secrets", "browse",
            new { tenantId, connectionId, data = new { limit = 25 } }, ct);
        AssertSuccessful(result);
        foreach (var metadata in new[] { JsonSerializer.Serialize(page), cli.Output, result.GetRawText() })
        {
            Assert.Contains(entry.Locator, metadata);
            Assert.DoesNotContain("synthetic rotation", metadata);
        }

        const string marker = "synthetic cli input";
        var write = await RunNativeCliAsync(address, credential.Secret,
            ["secrets", "vault", "write-entry", "--tenant-id", tenant, "--connection-id", connectionId.ToString("D"), "--stdin"],
            ct, JsonSerializer.Serialize(new { locator = "NETRATEL_TOOL", value = marker }));
        Assert.Equal(0, write.ExitCode);
        Assert.DoesNotContain(marker, write.Output);
        Assert.DoesNotContain(marker, write.Errors);
        var created = JsonSerializer.Deserialize<SecretEntryMetadata>(write.Output, JsonSerializerOptions.Web)!;
        Assert.Equal("NETRATEL_TOOL", created.Locator);
        var edited = await web.WriteAsync(tenantId, connectionId, new()
        {
            Locator = created.Locator, ExpectedRevision = created.Revision, ExpectedVersion = created.Version,
            Value = "synthetic web input"
        }, ct);
        Assert.NotEqual(created.Version, edited.Version);
        Assert.DoesNotContain("synthetic web input", JsonSerializer.Serialize(edited));
        var vault = fixture.GetRequiredService<ITenantSecretService>();
        var provider = Assert.Single(await vault.ListConnectionsAsync(tenantId, true, ct), item => item.Id == connectionId);
        await vault.DeleteAsync(tenantId, connectionId, provider.Revision,
            new(edited.Locator, edited.Revision!, edited.Version!), ct);
    }

    private sealed class VaultRequests(string address, string credential) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name)
        {
            var client = new HttpClient { BaseAddress = new Uri(address) };
            client.DefaultRequestHeaders.Authorization = new("Bearer", credential);
            return client;
        }
    }
}
