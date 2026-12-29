using System.Collections.Concurrent;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Client;
using NetRatel.API.Endpoints.Monitoring;
using NetRatel.API.Security.Authorization;
using NetRatel.API.Security.Integration;
using NetRatel.API.Services.Monitoring;
using NetRatel.Application.Agents;
using NetRatel.Application.Monitoring;
using NetRatel.Application.Operations;
using NetRatel.Application.Services;
using NetRatel.Infrastructure.Identity;
using NetRatel.Infrastructure.Identity.Authorization;
using NetRatel.Infrastructure.Metrics;
using NetRatel.Infrastructure.Persistence;
using NetRatel.Infrastructure.Services;
using NetRatel.Shared.Contracts.Monitoring;
using NetRatel.Shared.Contracts.Services;
using NetRatel.Shared.Operations;
using NetRatel.Tests.Infrastructure;
using Xunit;

namespace NetRatel.Tests.Mcp;

public sealed partial class ReviewedMcpAccessProtocolTests
{
    [Fact]
    [Trait("category", "manual-integration")]
    public async Task Retained_series_match_REST_across_stdio_and_streamable_HTTP()
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        budget.CancelAfter(TimeSpan.FromMinutes(5));
        var ct = budget.Token;
        const int tenant = 733, other = 734;
        const string resource = "https://mcp.example.test/mcp";
        var signing = NetRatelMcpHttpTests.LocalCredentialDelegationOptions();
        await using var postgres = new PostgreSqlPersistenceFixture();
        await postgres.InitializeAsync();
        var connection = await postgres.CreateDatabaseAsync(ct);
        var replies = new ConcurrentQueue<int>();
        void ObserveHistory(WebApplication app)
        {
            app.Use(async (context, next) =>
            {
                await next(context);
                if (context.Request.Path.StartsWithSegments("/api/v2/mcp/operator/application/netratel_monitoring"))
                    replies.Enqueue(context.Response.StatusCode);
            });
            app.MapGroup("/api/v2/tenants/{tenantId:int}/monitoring").MapMetricHistory();
        }
        await using var api = await StartCredentialProtocolApiAsync(connection, resource, signing, ct, ConfigureHistory,
            directStdio: true, mapRoutes: ObserveHistory);
        await using var scope = api.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var db = services.GetRequiredService<OrchestratorDbContext>();
        var identity = services.GetRequiredService<NetRatelIdentityDbContext>();
        await db.Database.MigrateAsync(ct);
        await identity.Database.MigrateAsync(ct);
        var (principal, _) = await SeedCredentialOwnerAsync(services, identity, false, ct);
        var owner = principal.FindFirstValue("netratel_principal_id")!;
        var agentId = Guid.NewGuid();
        var foreign = Guid.NewGuid();
        db.Tenants.AddRange(new Tenant { Id = tenant, Name = "Lab" }, new Tenant { Id = other, Name = "Elsewhere" });
        db.Agents.AddRange(new Agent { Id = agentId, TenantId = tenant, Name = "Meter", Status = AgentStatus.Active },
            new Agent { Id = foreign, TenantId = other, Name = "Unrelated", Status = AgentStatus.Active });
        await db.SaveChangesAsync(ct);
        var now = DateTimeOffset.UtcNow;
        var until = new DateTimeOffset(now.Year, now.Month, now.Day, now.Hour, now.Minute, 0, TimeSpan.Zero);
        var at = until.AddSeconds(-10);
        var store = services.GetRequiredService<MetricHistoryStore>();
        async Task SeedAsync(int tenantId, Guid id)
        {
            var fence = new MonitoringEvidenceFence(new(tenantId, id), Guid.NewGuid(), 1, Guid.NewGuid(), 1);
            var window = new MetricMeasurementWindow(at.AddSeconds(-5), at, 5_000_000, at);
            MetricReading[] readings =
            [
                new(MetricHistoryKind.CpuPercent, "cpu", "CPU", at, 0, 55, window),
                new(MetricHistoryKind.MemoryPercent, "memory", "Memory", at, 0, 50),
                new(MetricHistoryKind.DiskUsedPercent, "disk", "Root", at, 0, 25,
                    DiskTotal: 4096, DiskFree: 3072, Collection: Guid.NewGuid()),
                new(MetricHistoryKind.NetworkRx, "eth0", "Ethernet", at, 0, 200, window, 1000),
                new(MetricHistoryKind.NetworkTx, "eth0", "Ethernet", at, 0, 400, window, 2000),
                new(MetricHistoryKind.ServiceState, "worker", "Worker", at, 0, State: ClientServiceState.Running, WatchRevision: 1)
            ];
            await store.PersistAsync(tenantId, Guid.NewGuid(), [new(fence, 1, at, null, readings, 1024)], ct);
        }
        await SeedAsync(tenant, agentId);
        await SeedAsync(other, foreign);
        var unrelated = (await store.CatalogueAsync(other, foreign, 0, 10, ct)).Series.First().Id;
        var credentials = services.GetRequiredService<IIntegrationCredentialService>();
        var policies = services.GetRequiredService<IMcpOperatorPolicyAdministration>();
        async Task<string> IssueAsync(bool direct)
        {
            var issued = await credentials.CreateAsync(owner, new("Meter " + (direct ? "direct" : "HTTP"),
                direct ? IntegrationCredentialPurpose.Api : IntegrationCredentialPurpose.HttpMcp, now.AddHours(1),
                [new(tenant, NetRatelPermissions.MonitoringRead)], direct ? null : resource), ct);
            var family = McpOperatorOperationCatalog.Find("netratel_monitoring", "metrics_catalog")!.OperationFamily;
            await policies.CreateAsync(new("History " + (direct ? "direct" : "HTTP"),
                direct ? McpOperatorEnvironment.Development : McpOperatorEnvironment.Production,
                McpOperatorPolicyEffect.Allow, 0, new(McpOperatorPrincipalSelectorKind.OAuthClientId, issued.CredentialId),
                new(McpOperatorTargetSelectorKind.Tenant, tenant), null, family, null, new(), now.AddHours(1), null), owner, ct);
            return issued.Secret;
        }

        var direct = await IssueAsync(true);
        using var rest = new HttpClient { BaseAddress = new(api.Urls.Single()) };
        rest.DefaultRequestHeaders.Authorization = new("Bearer", direct);
        var path = $"/api/v2/tenants/{tenant}/monitoring/metrics/agents/{agentId}";
        var catalogue = (await rest.GetFromJsonAsync<MetricCatalogue>(path + "/catalogue", ct))!;
        Assert.Equal(6, catalogue.Series.Count);
        Assert.All(catalogue.Series, series => Assert.False(string.IsNullOrWhiteSpace(series.Unit)));
        var range = new MetricHistoryRange(catalogue.Series.Select(series => series.Id).ToArray(), until.AddMinutes(-1), until);
        using var response = await rest.PostAsJsonAsync(path + "/query", range, ct);
        response.EnsureSuccessStatusCode();
        var expected = (await response.Content.ReadFromJsonAsync<MetricHistoryResponse>(ct))!;
        Assert.Equal(6, expected.Series.Count);
        Assert.Equal("1000", expected.Series.Single(row => row.Series.Kind == MetricHistoryKind.NetworkRx).Summary.TransferredBytes);
        Assert.Equal("2000", expected.Series.Single(row => row.Series.Kind == MetricHistoryKind.NetworkTx).Summary.TransferredBytes);
        Assert.Contains(expected.Series.Single(row => row.Series.Kind == MetricHistoryKind.ServiceState).ServiceDetail,
            item => item.State == ClientServiceState.Running);

        async Task CheckAsync(McpClient client, string transport)
        {
            Task<JsonElement> ReadAsync(string operation, object request) =>
                OperationAsync(client, "netratel_monitoring", operation, JsonSerializer.SerializeToElement(request, ManagedOperationCatalog.JsonOptions), ct);
            var selection = await ReadAsync("metrics_catalog", new { tenantId = tenant, agentId });
            AssertSuccessful(selection);
            var found = selection.GetProperty("data").Deserialize<MetricCatalogue>(ManagedOperationCatalog.JsonOptions)!;
            Assert.Equal(catalogue.Series, found.Series);
            var query = await ReadAsync("metrics_query", new { tenantId = tenant, agentId, data = range with { SeriesIds = found.Series.Select(x => x.Id).ToArray() } });
            AssertSuccessful(query);
            var actual = query.GetProperty("data").Deserialize<MetricHistoryResponse>(ManagedOperationCatalog.JsonOptions)!;
            Assert.Equal(expected.Disposition, actual.Disposition);
            Assert.Equal(expected.ResolutionSeconds, actual.ResolutionSeconds);
            Assert.Equal(expected.FromUtc, actual.FromUtc);
            Assert.Equal(expected.ToExclusiveUtc, actual.ToExclusiveUtc);
            Assert.Equal(JsonSerializer.Serialize(expected.Series), JsonSerializer.Serialize(actual.Series));
            Assert.InRange((actual.EarliestPolicyUtc - expected.EarliestPolicyUtc).Duration(), TimeSpan.Zero, TimeSpan.FromMinutes(1));
            foreach (var result in actual.Series)
                TestContext.Current.TestOutputHelper?.WriteLine(
                    $"{transport} {result.Series.Kind} id={result.Series.Id} unit={result.Series.Unit} count={result.Summary.Count} " +
                    $"coveredMicroseconds={result.Summary.CoveredMicroseconds} transferredBytes={result.Summary.TransferredBytes}");

            async Task RejectAsync(string operation, object request, string scopeName)
            {
                replies.Clear();
                var denied = await ReadAsync(operation, request);
                Assert.False(denied.GetProperty("success").GetBoolean());
                var failure = denied.GetProperty("failure");
                Assert.Equal($"netratel_monitoring/{operation}", failure.GetProperty("requiredOperation").GetString());
                Assert.DoesNotContain("unrelated", denied.GetRawText(), StringComparison.OrdinalIgnoreCase);
                var code = failure.GetProperty("code").GetString();
                Assert.False(string.IsNullOrWhiteSpace(code));
                // A gateway can reject an out-of-scope tenant before forwarding. A generic
                // transport failure alone cannot prove that the API rejected a Client or series.
                if (replies.IsEmpty)
                {
                    Assert.Equal("tenant", scopeName);
                    Assert.Contains(code, new[] { "permission_denied", "local_credential_permission_denied" });
                }
                else Assert.Contains(Assert.Single(replies), new[] { StatusCodes.Status403Forbidden, StatusCodes.Status404NotFound });
                TestContext.Current.TestOutputHelper?.WriteLine($"{transport} foreign {scopeName} denied with {code}, API {string.Join(",", replies)}");
            }
            await RejectAsync("metrics_catalog", new { tenantId = other, agentId = foreign }, "tenant");
            await RejectAsync("metrics_catalog", new { tenantId = tenant, agentId = foreign }, "client");
            await RejectAsync("metrics_query", new { tenantId = tenant, agentId, data = range with { SeriesIds = [unrelated] } }, "series");
        }
        await using (var stdio = await ConnectStdioApiAsync(api, direct, ct)) await CheckAsync(stdio, "stdio");
        await using var production = await StartCredentialProtocolApiAsync(connection, resource, signing, ct, ConfigureHistory, mapRoutes: ObserveHistory);
        await using var gateway = await StartCredentialProtocolMcpAsync(production, resource, signing, ct);
        using var http = CredentialTransport(gateway, await IssueAsync(false), out _);
        await using var streamable = await ConnectAsync(http, ct);
        await CheckAsync(streamable, "streamable-http");
    }

    private static void ConfigureHistory(IServiceCollection services)
    {
        services.AddAuthentication().AddPolicyScheme("Bearer", null, options =>
            options.ForwardDefault = IntegrationCredentialAuthenticationHandler.SchemeName);
        services.AddAuthorization(MonitoringAuthorization.AddPolicies);
        services.AddScoped<MetricHistoryStore>();
        services.AddSingleton<MetricHistoryWorker>();
        services.AddScoped<IAgentManagementService, AgentManagementService>();
        services.AddScoped<IMonitoringResourceAuthorizer, MonitoringResourceAuthorizer>();
        services.AddSingleton(Stub<IMonitoringClientDirectory>((method, _) => throw new NotSupportedException(method)));
        services.AddSingleton(Stub<IMonitoringConfigurationStore>((method, _) => throw new NotSupportedException(method)));
        services.AddSingleton(Stub<IClientServicesRouter>((method, _) => throw new NotSupportedException(method)));
        services.AddScoped<MetricHistoryApiService>();
    }
}
