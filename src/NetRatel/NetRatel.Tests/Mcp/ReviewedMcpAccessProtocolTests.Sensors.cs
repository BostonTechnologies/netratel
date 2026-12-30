using System.Diagnostics;
using System.Globalization;
using System.Net.Http.Json;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Claims;
using System.Text.Json;
using System.Text.Json.Serialization;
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
using NetRatel.Shared.Contracts.Monitoring;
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
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [Trait("category", "manual-integration")]
    public async Task Native_sensors_keep_polling_after_disconnect_and_expose_revocation(bool groupPolicy, bool directStdio)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromMinutes(10));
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
        }, directStdio);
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
        string AccessToken(DateTimeOffset issued, DateTime expiresAt) =>
            NetRatelMcpHttpTests.CreateExpiringTestToken(expiresAt, new("sub", subject),
            new("client_id", client), new("scope", string.Join(" ", scopes)), new("roles", "Operator"),
            new("roles", "AutomationOperator"), new("iat", issued.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture), ClaimValueTypes.Integer64));
        string bearer;
        string selector;
        if (groupPolicy)
        {
            (await identity.ApplicationPrincipals.SingleAsync(row => row.Id == owner, ct)).ExternalIssuer = issuer;
            await identity.SaveChangesAsync(ct);
            bearer = AccessToken(now.AddMinutes(-1), DateTime.UtcNow.AddMinutes(5));
            selector = group;
        }
        else
        {
            string[] permissions = [NetRatelPermissions.SensorRead, NetRatelPermissions.SensorManage,
                NetRatelPermissions.SensorRun, NetRatelPermissions.SensorTargetPolicyManage,
                NetRatelPermissions.FlowRead, NetRatelPermissions.FlowExecute];
            var credential = await credentials.CreateAsync(owner, new("Synthetic monitor",
                directStdio ? IntegrationCredentialPurpose.Api : IntegrationCredentialPurpose.HttpMcp,
                now.AddHours(1), permissions.Select(permission => new IntegrationCredentialGrantRequest(tenant, permission)).ToArray(),
                directStdio ? null : resource), ct);
            bearer = credential.Secret;
            selector = credential.CredentialId;
        }

        var policies = services.GetRequiredService<IMcpOperatorPolicyAdministration>();
        McpOperatorPolicyDraft Policy(McpOperatorOperationFamily family) => new($"Synthetic monitor {family}",
            directStdio ? McpOperatorEnvironment.Development : McpOperatorEnvironment.Production,
            McpOperatorPolicyEffect.Allow, 0,
            new(groupPolicy ? McpOperatorPrincipalSelectorKind.OidcGroup : McpOperatorPrincipalSelectorKind.OAuthClientId, selector),
            new(McpOperatorTargetSelectorKind.Tenant, tenant), null, family, null, new(), now.AddHours(1), null);
        await policies.CreateAsync(Policy(McpOperatorOperationFamily.AutomationRead), owner, ct);
        var draftPolicy = Policy(McpOperatorOperationFamily.AutomationWrite);
        var schedulePolicy = await policies.CreateAsync(draftPolicy, owner, ct);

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
                SensorAddressPolicy.IsPrivateAddress(ip) && privateScope.AllowsAddress(ip));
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
        using var successor = ActivatorUtilities.CreateInstance<SensorWorker>(api.Services);
        await worker.StartAsync(ct);
        try
        {
            await using var gateway = directStdio ? null : await NetRatelMcpHttpTests.CreateApplicationAsync(localCredentialMode: !groupPolicy,
                localCredentialApiHandler: api.GetTestServer().CreateHandler(), operatorSurfaceEnabled: true,
                configureServices: collection => collection.AddSingleton<INetRatelMcpApiClient>(provider =>
                    new ApiForwarder(api.GetTestClient(), provider.GetRequiredService<IMcpOperatorDelegationContext>())), production: true);
            var store = services.GetRequiredService<SensorStore>();
            SensorDefinition definition;
            using (var http = gateway is null ? null : CredentialTransport(gateway.Application, bearer, out _))
            await using (var mcp = http is null ? await ConnectStdioApiAsync(api, bearer, ct) : await ConnectAsync(http, ct))
            {
                var rights = await SensorCallAsync<SensorPermissions>(mcp, "permissions", new { tenantId = tenant }, ct);
                Assert.True(rights.CanRun && rights.CanApproveTargets);
                Assert.Empty(await SensorCallAsync<SensorClientOption[]>(mcp, "clients", new { tenantId = tenant }, ct));
                var flows = await SensorCallAsync<MonitoringPublishedFlowDto[]>(mcp, "published_flows", new { tenantId = tenant }, ct);
                Assert.Contains(flows, flow => flow.PublishedFlowVersionId == initial);
                Assert.Contains(flows, flow => flow.PublishedFlowVersionId == replacement);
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
            await worker.StopAsync(ct);
            await policies.ReplaceAsync(schedulePolicy.PolicyId, schedulePolicy.Version, draftPolicy with
                { Name = "Reviewed synthetic monitoring" }, owner, ct);
            using (var http = gateway is null ? null : CredentialTransport(gateway.Application, bearer, out _))
            await using (var mcp = http is null ? await ConnectStdioApiAsync(api, bearer, ct) : await ConnectAsync(http, ct))
                await ExerciseStoredSensorAsync(mcp, definition, now.AddMinutes(-1), ct);

            var renewalExpiry = DateTime.UtcNow.AddSeconds(25);
            if (groupPolicy) bearer = AccessToken(DateTimeOffset.UtcNow, renewalExpiry);
            using (var http = gateway is null ? null : CredentialTransport(gateway.Application, bearer, out _))
            await using (var mcp = http is null ? await ConnectStdioApiAsync(api, bearer, ct) : await ConnectAsync(http, ct))
            {
                var change = new SensorWrite(definition.Revision, definition.Settings with
                    { Conditions = [definition.Settings.Conditions.Single() with { PublishedFlowVersionId = replacement }] });
                definition = await SensorCallAsync<SensorDefinition>(mcp, "update",
                    new { tenantId = tenant, sensorId = definition.SensorId, data = change }, ct);
            }
            if (directStdio)
                await VerifySensorReadbackAsync(api, bearer, definition, ct);
            await successor.StartAsync(ct);
            Assert.Equal(replacement, Assert.Single(definition.Settings.Conditions).PublishedFlowVersionId);
            Assert.Equal(original.Execution, (await store.GetBindingsAsync(tenant, definition.SensorId, ct)).Execution);
            Assert.All(await WaitForAsync(definition.Revision, 3), item => Assert.Equal(SensorOutcome.Up, item.Result.Outcome));
            if (groupPolicy)
            {
                Assert.True(DateTime.UtcNow > renewalExpiry);
                grant.Groups[0] = "former-members";
            }
            else Assert.True(await credentials.RevokeAsync(owner, selector, owner, ct));
            var blocked = (await WaitForAsync(definition.Revision, 4))[0];
            Assert.Equal(SensorOutcome.Unknown, blocked.Result.Outcome);
            Assert.Equal(groupPolicy ? SensorFailure.DelegatedPolicyDenied : SensorFailure.ExecutionCredentialUnavailable, blocked.Result.Failure);
            var list = Assert.Single((await store.ListAsync(tenant, new(), ct)).Items, item => item.SensorId == definition.SensorId);
            Assert.Equal(blocked.Result.Failure, list.MonitoringFault);
            Assert.Equal(100d, list.Availability24Hours);
            Assert.True(list.Coverage24Hours is > 0 and < 100);
        }
        finally
        {
            await successor.StopAsync(CancellationToken.None);
            await worker.StopAsync(CancellationToken.None);
        }
    }

    private static async Task ExerciseStoredSensorAsync(McpClient mcp, SensorDefinition original, DateTimeOffset from,
        CancellationToken ct)
    {
        var tenantId = original.TenantId;
        var sensorId = original.SensorId;
        var saved = await SensorCallAsync<SensorDefinition>(mcp, "get", new { tenantId, sensorId }, ct);
        Assert.Equal(original.Revision, saved.Revision);
        var range = new { tenantId, sensorId, data = new SensorRangeQuery(from, DateTimeOffset.UtcNow) };
        var history = await SensorCallAsync<SensorHistoryPage>(mcp, "history", range, ct);
        Assert.True(history.Items.Count >= 3);
        Assert.All(history.Items, sample => Assert.Equal(SensorTrigger.Scheduled, sample.Trigger));
        var availability = await SensorCallAsync<SensorAvailabilityPoint[]>(mcp, "availability", range, ct);
        Assert.True(availability.Sum(point => point.Up) >= 3);

        // Exercise the paused draft separately while the worker is stopped. The
        // original's poll history and owner must survive these confirmed actions.
        object Revision(SensorDefinition sensor) => new { tenantId, sensorId = sensor.SensorId, data = new SensorRevision(sensor.Revision) };
        var draft = await SensorCallAsync<SensorDefinition>(mcp, "clone", Revision(saved), ct);
        Assert.False(draft.Settings.Enabled);
        Assert.Null(Assert.Single(draft.Settings.Conditions).PublishedFlowVersionId);
        var rebound = await SensorCallAsync<SensorDefinition>(mcp, "rebind_authority",
            new { tenantId, sensorId = draft.SensorId, data = new SensorRebindRequest(draft.Revision) }, ct);
        var resumed = await SensorCallAsync<SensorDefinition>(mcp, "resume", Revision(rebound), ct);
        Assert.True(resumed.Settings.Enabled);
        Assert.True(await SensorCallAsync<bool>(mcp, "run", Revision(resumed), ct));
        var paused = await SensorCallAsync<SensorDefinition>(mcp, "pause", Revision(resumed), ct);
        Assert.False(paused.Settings.Enabled);
    }

    // Use the exact revision returned by the native stdio write. Each process opens
    // a new connection so cached discovery or an earlier page cannot satisfy this check.
    private static async Task VerifySensorReadbackAsync(WebApplication api, string credential, SensorDefinition expected, CancellationToken ct)
    {
        var address = api.Urls.Single();
        var request = new { tenantId = expected.TenantId, sensorId = expected.SensorId };
        using var http = new HttpClient { BaseAddress = new Uri(address) };
        http.DefaultRequestHeaders.Authorization = new("Bearer", credential);
        using var response = await http.PostAsJsonAsync("/api/v2/mcp/operator/application/netratel_sensors/get",
            new { request, confirm = false }, ct);
        response.EnsureSuccessStatusCode();
        var rest = await response.Content.ReadFromJsonAsync<SensorDefinition>(ManagedOperationCatalog.JsonOptions, ct);
        Assert.NotNull(rest);

        var start = new ProcessStartInfo("dotnet")
        {
            UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true,
            ArgumentList =
            {
                typeof(NetRatelCli).Assembly.Location, "--api-base-url", address,
                "sensors", "get", "--tenant-id", expected.TenantId.ToString(CultureInfo.InvariantCulture),
                "--sensor-id", expected.SensorId.ToString("D")
            }
        };
        start.Environment.Clear();
        foreach (var pair in StdioClientTransportOptions.GetDefaultEnvironmentVariables())
            start.Environment[pair.Key] = pair.Value;
        start.Environment[CliConfig.IntegrationCredentialEnvironmentVariable] = credential;
        using var cli = Process.Start(start) ?? throw new InvalidOperationException("CLI did not start.");
        var output = cli.StandardOutput.ReadToEndAsync(ct);
        var errors = cli.StandardError.ReadToEndAsync(ct);
        try { await cli.WaitForExitAsync(ct); }
        finally { if (!cli.HasExited) cli.Kill(entireProcessTree: true); }
        await errors;
        Assert.Equal(0, cli.ExitCode);
        var actual = JsonSerializer.Deserialize<SensorDefinition>(await output, ManagedOperationCatalog.JsonOptions);
        Assert.NotNull(actual);

        await using var reconnected = await ConnectStdioApiAsync(api, credential, ct);
        var stored = await SensorCallAsync<SensorDefinition>(reconnected, "get", request, ct);
        foreach (var item in new[] { rest, actual, stored })
        {
            Assert.Equal(expected.TenantId, item.TenantId);
            Assert.Equal(expected.SensorId, item.SensorId);
            Assert.Equal(expected.Revision, item.Revision);
            Assert.Equal(JsonSerializer.Serialize(expected.Settings, SensorRequestJson),
                JsonSerializer.Serialize(item.Settings, SensorRequestJson));
        }
    }

    private static Task<McpClient> ConnectStdioApiAsync(WebApplication api, string credential, CancellationToken ct)
    {
        var environment = StdioClientTransportOptions.GetDefaultEnvironmentVariables();
        environment["NETRATEL_MCP_OUTBOUND_API_BASE_URL"] = api.Urls.Single();
        environment["NETRATEL_MCP_OUTBOUND_INTEGRATION_TOKEN"] = credential;
        environment["NETRATEL_MCP_INSTANCE"] = "dev";
        return McpClient.CreateAsync(new StdioClientTransport(new StdioClientTransportOptions
        {
            Command = "dotnet", Arguments = [McpCoreIsolationTests.FindStdioHostAssembly()],
            InheritEnvironmentVariables = false, EnvironmentVariables = environment
        }), cancellationToken: ct);
    }

    private static async Task<T> SensorCallAsync<T>(McpClient client, string operation, object request, CancellationToken ct)
    {
        var arguments = new Dictionary<string, object?>
        {
            ["operation"] = operation, ["request"] = JsonSerializer.SerializeToElement(request, SensorRequestJson)
        };
        if (ManagedOperationCatalog.Find("netratel_sensors", operation)!.Mutation) arguments["confirm"] = true;
        var result = await client.CallToolAsync("netratel_sensors", arguments, cancellationToken: ct);
        var payload = result.StructuredContent ?? throw new InvalidOperationException($"Missing result for {operation}");
        if (!payload.GetProperty("success").GetBoolean() && payload.TryGetProperty("data", out var details) &&
            details.ValueKind == JsonValueKind.Object && details.TryGetProperty("fieldPaths", out var paths))
            Assert.Fail($"Unexpected {operation} input fields {paths}");
        AssertSuccessful(payload);
        return Assert.IsType<T>(payload.GetProperty("data").Deserialize<T>(ManagedOperationCatalog.JsonOptions));
    }

    private static readonly JsonSerializerOptions SensorRequestJson = new(ManagedOperationCatalog.JsonOptions)
        { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };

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
