using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using NetRatel.API.Services.ClusterOperations;
using NetRatel.Application.Operations;
using NetRatel.Infrastructure.Identity;
using NetRatel.Infrastructure.Identity.Authorization;
using NetRatel.Infrastructure.Persistence;
using NetRatel.Shared.Contracts;
using NetRatel.Shared.Operations;
using Xunit;

namespace NetRatel.Tests.API;

public sealed partial class ManagedOperationIngressTests
{
    [Fact]
    public async Task Cluster_reads_require_current_instance_grant_and_policy_and_cannot_target_a_tenant()
    {
        await using var scenario = await Scenario.CreateAsync();
        var monitor = scenario.App.Services.GetRequiredService<ClusterMonitor>();
        var at = DateTimeOffset.UtcNow;
        const string node = "api-0123456789";
        var incarnation = Guid.NewGuid().ToString("N");
        var replica = new ReplicaSample(node, incarnation, at, "test", null, null, 60, true, true, 1, 3, 2,
            null, "Disabled", null, 0, 0, 0, null, 2, 800, null, 30, 0, null, null, null, null, null, null, null, null,
            new(null, null, null, 0, 0, 0, 0, 1, 2, 0, 8, 128));
        monitor.Publish(new(1, at, "lab", false, 1, null, node, [], [replica], null, []));
        await using var scope = scenario.App.Services.CreateAsyncScope();
        var identity = scope.ServiceProvider.GetRequiredService<NetRatelIdentityDbContext>();
        var db = scope.ServiceProvider.GetRequiredService<OrchestratorDbContext>();
        var credentials = scope.ServiceProvider.GetRequiredService<IIntegrationCredentialService>();
        const string permission = NetRatelPermissions.McpClusterRead;
        var expires = at.AddHours(1);
        await Assert.ThrowsAsync<ArgumentException>(() => credentials.CreateAsync(scenario.Owner,
            new("Tenant", IntegrationCredentialPurpose.Api, expires, [new(7, permission)])));
        var role = new AccessRole { Name = "Cluster reader" };
        role.Permissions.Add(new AccessRolePermission { Permission = permission });
        identity.PrincipalRoleAssignments.Add(new PrincipalRoleAssignment { PrincipalId = scenario.Owner, Role = role, RoleId = role.Id });
        await identity.SaveChangesAsync();
        var reader = await credentials.CreateAsync(scenario.Owner, new("Reader", IntegrationCredentialPurpose.Api, expires, [], InstancePermissions: [permission]));
        using var missingPolicy = await Read(reader.Secret);
        Assert.Equal(HttpStatusCode.Forbidden, missingPolicy.StatusCode);
        var supported = McpIntegrationPolicyCatalog.Supported(0, [permission]);
        Assert.Empty(McpIntegrationPolicyCatalog.Supported(7, [permission]));
        foreach (var op in supported)
        {
            Assert.Equal(McpOperatorOperationFamily.Observability, op.OperationFamily);
            db.McpOperatorPolicies.Add(new McpOperatorPolicyRecord
            {
                Id = Guid.NewGuid(), Name = op.OperationName, Environment = McpOperatorEnvironment.Production,
                Effect = McpOperatorPolicyEffect.Allow, PrincipalSelectorKind = McpOperatorPrincipalSelectorKind.OAuthSubject,
                PrincipalSelectorValue = scenario.Owner, TargetSelectorKind = McpOperatorTargetSelectorKind.ControlPlane,
                TenantId = 0, OperationFamily = op.OperationFamily, Operation = $"{op.ToolName}/{op.OperationName}",
                ConstraintsJson = "{}", CreatedAtUtc = at, CreatedBy = "policy-admin", Version = 1
            });
        }
        await db.SaveChangesAsync();
        using var tenant = await Read(scenario.ApiCredential.Secret);
        Assert.Equal(HttpStatusCode.Forbidden, tenant.StatusCode);
        using var invalid = await Read(reader.Secret, "nodes", new { data = new { limit = 999 } });
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
        using var overview = await Read(reader.Secret);
        Assert.True(overview.IsSuccessStatusCode, await overview.Content.ReadAsStringAsync());
        var value = await overview.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(1, value.GetProperty("result").GetProperty("healthy").GetInt32());
        Assert.False(value.GetProperty("result").GetProperty("databaseAvailable").GetBoolean());
        foreach (var op in new[] { "nodes", "database", "workloads", "inventory", "akka", "events" })
        {
            using var response = await Read(reader.Secret, op, new { data = new { } });
            response.EnsureSuccessStatusCode();
            Assert.InRange((await response.Content.ReadAsByteArrayAsync()).Length, 1, 12000);
        }
        using var detail = await Read(reader.Secret, "node", new { data = new { nodeId = node } });
        detail.EnsureSuccessStatusCode();
        using var metrics = await Read(reader.Secret, "metrics_query", new { data = new { metrics = new[] { "cpu", "memory" },
            fromUtc = at.AddMinutes(-5), toExclusiveUtc = at.AddMinutes(1) } });
        var bucket = (await metrics.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("result").GetProperty("items")[0].GetProperty("means");
        Assert.Equal(800, bucket.GetProperty("memory").GetProperty("value").GetInt32());
        Assert.Equal(JsonValueKind.Null, bucket.GetProperty("cpu").GetProperty("value").ValueKind);
        using var changed = await Read(reader.Secret, "stream_window", new { data = new { observer = node, incarnation = Guid.NewGuid().ToString("N"), afterSequence = 1 } });
        Assert.True((await changed.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("result").GetProperty("resync").GetBoolean());
        var persisted = await identity.IntegrationCredentials.SingleAsync(c => c.Id == reader.CredentialId);
        persisted.RevokedAtUtc = DateTimeOffset.UtcNow;
        await identity.SaveChangesAsync();
        using var revoked = await Read(reader.Secret);
        Assert.Equal(HttpStatusCode.Unauthorized, revoked.StatusCode);

        async Task<HttpResponseMessage> Read(string token, string operation = "overview", object? request = null)
        {
            using var message = new HttpRequestMessage(HttpMethod.Post, "/api/v2/mcp/operator/application/netratel_cluster/" + operation);
            message.Content = JsonContent.Create(new { request = request ?? new { } });
            message.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            return await scenario.Client.SendAsync(message);
        }
    }
}
