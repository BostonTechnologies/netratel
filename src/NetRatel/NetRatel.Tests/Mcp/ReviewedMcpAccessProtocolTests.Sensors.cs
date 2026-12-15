using System.Globalization;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using ModelContextProtocol.Client;
using NetRatel.API.Services.Jobs;
using NetRatel.API.Services.Monitoring;
using NetRatel.API.Services.Sensors;
using NetRatel.Application.Flows;
using NetRatel.Application.Monitoring;
using NetRatel.Application.Operations;
using NetRatel.Application.Secrets;
using NetRatel.Infrastructure.Flows;
using NetRatel.Infrastructure.Identity;
using NetRatel.Infrastructure.Identity.Authorization;
using NetRatel.Infrastructure.Persistence;
using NetRatel.Mcp.Core;
using NetRatel.Shared.Contracts.Flows;
using NetRatel.Shared.Contracts.Sensors;
using NetRatel.Shared.Operations;
using NetRatel.Shared.Sensors;
using NetRatel.Tests.Flows;
using NetRatel.Tests.Infrastructure;
using Xunit;

namespace NetRatel.Tests.Mcp;

public sealed partial class ReviewedMcpAccessProtocolTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    [Trait("category", "manual-integration")]
    public async Task Native_sensors_keep_polling_after_disconnect_and_expose_revocation(bool groupPolicy)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromMinutes(5));
        var ct = timeout.Token;
        const int tenant = 733;
        const string resource = "https://mcp.dev.example/mcp";
        const string issuer = "https://auth.dev.example";
        const string subject = "synthetic-native-oidc-owner";
        const string group = "netratel-operators";
        const string client = "sensor-app";
        string[] scopes = ["netratel.mcp.write", "netratel.mcp.execute", "netratel.mcp.observe"];
        var signing = NetRatelMcpHttpTests.LocalCredentialDelegationOptions();
        var now = DateTimeOffset.UtcNow;
        var grant = new SensorOidcEntitlement
        {
            TenantId = tenant, Issuer = issuer, Subject = subject, ClientId = client, Instance = "prod",
            Resource = resource, ServicePrincipal = signing.ServicePrincipal, Groups = [group],
            Roles = ["Operator", "AutomationOperator"], Scopes = scopes, IssuedAtUtc = now, ExpiresAtUtc = now.AddMinutes(30)
        };

        await using var postgres = new PostgreSqlPersistenceFixture();
        await postgres.InitializeAsync();
        var connection = await postgres.CreateDatabaseAsync(ct);
        await using var api = await StartCredentialProtocolApiAsync(connection, resource, signing, ct, services =>
        {
            services.AddSingleton<IOptionsMonitor<SensorRuntimeOptions>>(new SensorDirectory(grant));
            services.AddScoped<SensorStore>();
            services.AddScoped<SensorApiService>();
            services.AddScoped<SensorAdmission>();
            services.AddScoped<SensorClientTestTransport>();
            services.AddScoped<SensorExecutor>();
            services.AddScoped<SensorMcpPolicy>();
            services.AddScoped<McpRecurringOAuthAuthority>();
            services.AddSingleton<SensorTestQueue>();
            services.AddSingleton<SensorProbeRunner>();
            services.AddSingleton(Stub<ITenantSecretService>((name, _) => throw new NotSupportedException(name)));
            services.AddScoped<IMonitoringPublishedFlowProvider, PublishedMonitoringFlowProvider>();
            services.AddScoped<IFlowExecutionAuthorityVerifier, FlowCurrentAuthorityVerifier>();
            services.AddSingleton<IFlowConnectorCatalog>(new SensorConnectorCatalog(tenant));
        });
        await using var scope = api.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var identity = services.GetRequiredService<NetRatelIdentityDbContext>();
        var db = services.GetRequiredService<OrchestratorDbContext>();
        await db.Database.MigrateAsync(ct);
        await identity.Database.MigrateAsync(ct);
        db.Tenants.Add(new Tenant { Id = tenant, Name = "Synthetic monitoring" });
        await db.SaveChangesAsync(ct);
        var (principal, _) = await SeedCredentialOwnerAsync(services, identity, groupPolicy, ct);
        var owner = principal.FindFirstValue("netratel_principal_id")!;
        var credentials = services.GetRequiredService<IIntegrationCredentialService>();
        string bearer;
        string selector;
        if (groupPolicy)
        {
            (await identity.ApplicationPrincipals.SingleAsync(row => row.Id == owner, ct)).ExternalIssuer = issuer;
            await identity.SaveChangesAsync(ct);
            bearer = NetRatelMcpHttpTests.CreateTestToken(new("sub", subject), new("client_id", client),
                new("scope", string.Join(" ", scopes)), new("roles", "Operator"), new("roles", "AutomationOperator"),
                new("iat", now.AddMinutes(-1).ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture), ClaimValueTypes.Integer64));
            selector = group;
        }
        else
        {
            string[] permissions = [NetRatelPermissions.SensorRead, NetRatelPermissions.SensorManage,
                NetRatelPermissions.SensorRun, NetRatelPermissions.SensorTargetPolicyManage,
                NetRatelPermissions.FlowRead, NetRatelPermissions.FlowExecute];
            var credential = await credentials.CreateAsync(owner, new("Synthetic monitor", IntegrationCredentialPurpose.HttpMcp,
                now.AddHours(1), permissions.Select(permission => new IntegrationCredentialGrantRequest(tenant, permission)).ToArray(),
                resource), ct);
            bearer = credential.Secret;
            selector = credential.CredentialId;
        }

        var policies = services.GetRequiredService<IMcpOperatorPolicyAdministration>();
        foreach (var family in new[] { McpOperatorOperationFamily.AutomationRead, McpOperatorOperationFamily.AutomationWrite })
            await policies.CreateAsync(new($"Synthetic monitor {family}", McpOperatorEnvironment.Production, McpOperatorPolicyEffect.Allow, 0,
                new(groupPolicy ? McpOperatorPrincipalSelectorKind.OidcGroup : McpOperatorPrincipalSelectorKind.OAuthClientId, selector),
                new(McpOperatorTargetSelectorKind.Tenant, tenant), null, family, null, new(), now.AddHours(1), null), owner, ct);

        async Task<Guid> PublishAsync(string name)
        {
            var definitions = services.GetRequiredService<IFlowDefinitionService>();
            var flow = (await definitions.CreateAsync(tenant, new(name), owner, ct)).Definition!;
            var draft = (await definitions.SaveDraftAsync(tenant, flow.Id, new(flow.Revision, flow.Name, FlowTestData.Graph()), owner, ct)).Definition!;
            var publication = await definitions.PublishAsync(tenant, flow.Id, new(draft.Revision), new(owner), ct);
            Assert.True(publication.Version is not null, publication.Code);
            return publication.Version.Id;
        }
        var initial = await PublishAsync("Synthetic alert receiver");
        var replacement = await PublishAsync("Replacement alert receiver");
        var privateScope = SensorAddressPolicy.FromConfiguration(["10.0.0.0/8", "172.16.0.0/12", "192.168.0.0/16"], [], []);
        var address = NetworkInterface.GetAllNetworkInterfaces().SelectMany(network => network.GetIPProperties().UnicastAddresses)
            .Select(entry => entry.Address).First(ip => ip.AddressFamily == AddressFamily.InterNetwork &&
                privateScope.AllowsAddress(ip) && !IPAddress.IsLoopback(ip));
        var endpoint = WebApplication.CreateSlimBuilder();
        endpoint.WebHost.ConfigureKestrel(server => server.Listen(address, 0));
        await using var synthetic = endpoint.Build();
        synthetic.MapGet("/health", () => Results.Ok());
        await synthetic.StartAsync(ct);
        var target = new Uri(new Uri(synthetic.Urls.Single()), "/health");
        var source = new SensorSource(SensorSourceKind.Server);
        var settings = new SensorSettings("Synthetic HTTP", source, new HttpSensorTarget(target.AbsoluteUri),
            PollIntervalSeconds: 15, TimeoutSeconds: 9)
            { Conditions = [new(SensorValidation.DefaultConditionId, "Availability", 3, 2, PublishedFlowVersionId: initial)] };
        using var worker = ActivatorUtilities.CreateInstance<SensorWorker>(api.Services);
        await worker.StartAsync(ct);
        try
        {
            await using var gateway = await NetRatelMcpHttpTests.CreateApplicationAsync(localCredentialMode: !groupPolicy,
                localCredentialApiHandler: api.GetTestServer().CreateHandler(), operatorSurfaceEnabled: true,
                configureServices: collection => collection.AddSingleton<INetRatelMcpApiClient>(provider =>
                    new ApiForwarder(api.GetTestClient(), provider.GetRequiredService<IMcpOperatorDelegationContext>())), production: true);
            var store = services.GetRequiredService<SensorStore>();
            SensorDefinition definition;
            using (var http = CredentialTransport(gateway.Application, bearer, out _))
            await using (var mcp = await ConnectAsync(http, ct))
            {
                var rights = await SensorCallAsync<SensorPermissions>(mcp, "permissions", new { tenantId = tenant }, ct);
                Assert.True(rights.CanRun && rights.CanApproveTargets);
                var proposal = new SensorTargetReviewRequest(settings) { PrivateNetworks = [$"{address}/32"] };
                var review = await SensorCallAsync<SensorTargetReview>(mcp, "review_target", new { tenantId = tenant, data = proposal }, ct);
                Assert.NotNull(review.SuggestedApproval);
                await SensorCallAsync<SensorTargetPolicyDefinition>(mcp, "save_target_policy",
                    new { tenantId = tenant, policyId = Guid.NewGuid(), data = new SensorTargetPolicyWrite(0, review.SuggestedApproval) }, ct);
                var observation = await SensorCallAsync<SensorProbeResult>(mcp, "test", new { tenantId = tenant, data = settings }, ct);
                Assert.Equal(SensorOutcome.Up, observation.Outcome);
                definition = await SensorCallAsync<SensorDefinition>(mcp, "create", new { tenantId = tenant, data = settings }, ct);
                var status = await SensorCallAsync<SensorAuthorityStatus>(mcp, "execution_authority",
                    new { tenantId = tenant, definition.SensorId }, ct);
                Assert.True(status.Ready, status.Reason);
                Assert.True(status.Delegated);
            }

            async Task<SensorSample[]> WaitForAsync(long revision, int count)
            {
                using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
                while (await timer.WaitForNextTickAsync(ct))
                {
                    var history = await store.HistoryAsync(tenant, definition.SensorId, now.AddMinutes(-1), DateTimeOffset.UtcNow,
                        null, 25, ct);
                    var scheduled = history.Items.Where(sample => sample.Trigger == SensorTrigger.Scheduled &&
                        sample.DefinitionRevision == revision).ToArray();
                    if (scheduled.Length >= count) return scheduled;
                }
                throw new TimeoutException();
            }
            Assert.All(await WaitForAsync(definition.Revision, 3), item => Assert.Equal(SensorOutcome.Up, item.Result.Outcome));
            var original = await store.GetBindingsAsync(tenant, definition.SensorId, ct);
            using (var http = CredentialTransport(gateway.Application, bearer, out _))
            await using (var mcp = await ConnectAsync(http, ct))
            {
                var change = new SensorWrite(definition.Revision, definition.Settings with
                    { Conditions = [definition.Settings.Conditions.Single() with { PublishedFlowVersionId = replacement }] });
                definition = await SensorCallAsync<SensorDefinition>(mcp, "update",
                    new { tenantId = tenant, sensorId = definition.SensorId, data = change }, ct);
            }
            Assert.Equal(replacement, Assert.Single(definition.Settings.Conditions).PublishedFlowVersionId);
            Assert.Equal(original.Execution, (await store.GetBindingsAsync(tenant, definition.SensorId, ct)).Execution);
            Assert.All(await WaitForAsync(definition.Revision, 3), item => Assert.Equal(SensorOutcome.Up, item.Result.Outcome));
            if (groupPolicy) grant.Groups[0] = "former-members";
            else Assert.True(await credentials.RevokeAsync(owner, selector, owner, ct));
            var blocked = (await WaitForAsync(definition.Revision, 4))[0];
            Assert.Equal(SensorOutcome.Unknown, blocked.Result.Outcome);
            Assert.Equal(groupPolicy ? SensorFailure.DelegatedPolicyDenied : SensorFailure.ExecutionCredentialUnavailable, blocked.Result.Failure);
            var list = Assert.Single((await store.ListAsync(tenant, new(), ct)).Items);
            Assert.Equal(blocked.Result.Failure, list.MonitoringFault);
            Assert.Equal(100d, list.Availability24Hours);
            Assert.True(list.Coverage24Hours is > 0 and < 100);
        }
        finally { await worker.StopAsync(CancellationToken.None); }
    }

    private static async Task<T> SensorCallAsync<T>(McpClient client, string operation, object request, CancellationToken ct)
    {
        var result = await client.CallToolAsync("netratel_sensors", new Dictionary<string, object?>
        {
            ["operation"] = operation, ["request"] = JsonSerializer.SerializeToElement(request, ManagedOperationCatalog.JsonOptions),
            ["confirm"] = ManagedOperationCatalog.Find("netratel_sensors", operation)!.Mutation
        }, cancellationToken: ct);
        var payload = result.StructuredContent ?? throw new InvalidOperationException($"Missing result for {operation}");
        AssertSuccessful(payload);
        return Assert.IsType<T>(payload.GetProperty("data").Deserialize<T>(ManagedOperationCatalog.JsonOptions));
    }

    private sealed class SensorConnectorCatalog(int tenant) : IFlowConnectorCatalog
    {
        public Task<FlowConnectorReferenceDto?> GetAsync(int tenantId, Guid connectorId, FlowExecutionAuthorityDto authority,
            CancellationToken cancellationToken = default) => Task.FromResult<FlowConnectorReferenceDto?>(
            tenantId == tenant && connectorId == FlowTestData.ConnectorId
                ? new(connectorId, tenantId, "Controlled sensor receiver", true, true, Revision: 1) : null);

        public async Task<IReadOnlyList<FlowConnectorReferenceDto>> ListAsync(int tenantId, FlowExecutionAuthorityDto authority,
            CancellationToken cancellationToken = default) =>
            await GetAsync(tenantId, FlowTestData.ConnectorId, authority, cancellationToken) is { } connector ? [connector] : [];
    }

    private sealed class SensorDirectory(SensorOidcEntitlement entitlement) : IOptionsMonitor<SensorRuntimeOptions>
    {
        public SensorRuntimeOptions CurrentValue { get; } = new() { OidcEntitlements = [entitlement] };
        public SensorRuntimeOptions Get(string? name) => CurrentValue;
        public IDisposable? OnChange(Action<SensorRuntimeOptions, string?> listener) => null;
    }
}
