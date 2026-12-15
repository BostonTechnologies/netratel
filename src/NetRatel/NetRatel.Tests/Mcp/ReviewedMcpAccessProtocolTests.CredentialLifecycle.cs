using System.Net;
using System.Net.Http.Headers;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using ModelContextProtocol.Client;
using NetRatel.API.Endpoints.Auth;
using NetRatel.API.Endpoints.Client;
using NetRatel.API.Middleware;
using NetRatel.API.Security.Authorization;
using NetRatel.API.Security.Integration;
using NetRatel.Application.Flows;
using NetRatel.Application.Operations;
using NetRatel.Application.Tenants;
using NetRatel.Infrastructure.Flows;
using NetRatel.Infrastructure.Identity;
using NetRatel.Infrastructure.Identity.Authorization;
using NetRatel.Infrastructure.Identity.Branding;
using NetRatel.Infrastructure.Persistence;
using NetRatel.Infrastructure.Services;
using NetRatel.Mcp.Core;
using NetRatel.Mcp.Http;
using NetRatel.Shared.Connectivity;
using NetRatel.Shared.Operations;
using NetRatel.Tests.Infrastructure;
using Xunit;

namespace NetRatel.Tests.Mcp;

public sealed partial class ReviewedMcpAccessProtocolTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("category", "manual-integration")]
    public async Task Native_setup_bearer_reads_five_tenants_and_rotation_invalidates_the_warmed_transport(bool oidc)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var postgres = new PostgreSqlPersistenceFixture();
        await postgres.InitializeAsync();
        var connection = await postgres.CreateDatabaseAsync(ct);
        const string resource = "https://mcp.example.test/mcp";
        var key = Convert.ToBase64String(Encoding.UTF8.GetBytes("synthetic-native-credential-lifecycle-signing-key"));
        var options = new McpOperatorDelegationOptions { Enabled = true, Issuer = "fixture-mcp", Audience = "fixture-api",
            ServicePrincipal = "fixture-gateway", KeyId = "fixture-only", SharedKeyBase64 = key };
        await using var api = await StartCredentialProtocolApiAsync(connection, resource, options, ct);
        await using var scope = api.Services.CreateAsyncScope();
        var identity = scope.ServiceProvider.GetRequiredService<NetRatelIdentityDbContext>();
        var db = scope.ServiceProvider.GetRequiredService<OrchestratorDbContext>();
        await db.Database.MigrateAsync(ct);
        await identity.Database.MigrateAsync(ct);
        var (principal, assignment) = await SeedCredentialOwnerAsync(scope.ServiceProvider, identity, oidc, ct);
        var owner = principal.FindFirstValue("netratel_principal_id")!;
        var selected = Enumerable.Range(701, 5).ToArray();
        db.Tenants.AddRange(selected.Append(706).Select(tenant => new Tenant { Id = tenant, Name = $"Synthetic tenant {tenant}" }));
        var flowId = Guid.NewGuid();
        db.FlowDefinitions.Add(new() { Id = flowId, TenantId = selected[0], Name = "Synthetic preview subject", Revision = 4,
            Enabled = true, DraftJson = "{\"schemaVersion\":2,\"protectedGraph\":true}" });
        await db.SaveChangesAsync(ct);

        var permissions = IntegrationPermissionCatalog.Delegable.Select(permission => permission.Id).ToArray();
        var expiry = IntegrationCredentialLifetime.Reference(DateTimeOffset.UtcNow.AddDays(7));
        var request = new IntegrationCredentialCreateRequest("Synthetic MCP integration", IntegrationCredentialPurpose.HttpMcp, expiry,
            selected.SelectMany(tenant => permissions.Select(permission => new IntegrationCredentialGrantRequest(tenant, permission))).ToArray(), resource, permissions);
        var setupId = Guid.NewGuid().ToString("N");
        var policies = selected.Prepend(0).Select(tenant => new McpIntegrationPolicy(tenant, $"Synthetic access {tenant}",
            McpOperatorPolicyEffect.Allow, McpIntegrationPolicyCatalog.FamiliesFor(McpIntegrationPolicyCatalog.Supported(tenant, permissions)),
            McpIntegrationPolicyCatalog.AllAccessLimits, expiry)).ToArray();
        var setup = scope.ServiceProvider.GetRequiredService<IntegrationSetupService>();
        var issued = await setup.CreateAsync(principal, setupId, request, policies, McpOperatorEnvironment.Production, ct);
        await setup.AcknowledgeAsync(owner, setupId, ct);

        await using var mcp = await StartCredentialProtocolMcpAsync(api, resource, options, ct);
        using var oldHttp = CredentialTransport(mcp, issued.Secret, out var transport);
        await using var oldClient = await ConnectAsync(oldHttp, ct);
        var catalog = await oldClient.ListToolsAsync(cancellationToken: ct);
        Assert.Contains(catalog, tool => tool.Name == "netratel_flows");
        Assert.Contains(HttpStatusCode.OK, transport.Statuses);
        AssertSuccessful(await OperationAsync(oldClient, "netratel_auth", "status", null, ct));
        var discovery = await OperationAsync(oldClient, "netratel_tenants", "list", null, ct);
        AssertSuccessful(discovery);
        foreach (var tenant in selected)
        {
            Assert.Contains($"Synthetic tenant {tenant}", discovery.GetProperty("data").GetRawText());
            AssertSuccessful(await OperationAsync(oldClient, "netratel_flows", "list", new { tenantId = tenant }, ct));
        }
        Assert.False((await OperationAsync(oldClient, "netratel_flows", "list", new { tenantId = 706 }, ct)).GetProperty("success").GetBoolean());
        var preview = await OperationAsync(oldClient, "netratel_flows", "delete",
            new { tenantId = selected[0], flowId, data = new { expectedRevision = 4 } }, ct);
        Assert.True(preview.GetProperty("requiresConfirmation").GetBoolean());
        Assert.True(preview.GetProperty("data").GetProperty("requiresConfirm").GetBoolean());
        Assert.Null((await db.FlowDefinitions.AsNoTracking().SingleAsync(ct)).DeletedAtUtc);
        if (assignment is not null)
        {
            identity.PrincipalRoleAssignments.Remove(assignment);
            await identity.SaveChangesAsync(ct);
            Assert.Contains(await oldClient.ListToolsAsync(cancellationToken: ct), tool => tool.Name == "netratel_flows");
            var rejected = await OperationAsync(oldClient, "netratel_flows", "list", new { tenantId = selected[0] }, ct);
            Assert.False(rejected.GetProperty("success").GetBoolean());
            identity.PrincipalRoleAssignments.Add(assignment);
            await identity.SaveChangesAsync(ct);
            AssertSuccessful(await OperationAsync(oldClient, "netratel_flows", "list", new { tenantId = selected[0] }, ct));
        }

        await scope.ServiceProvider.GetRequiredService<IMcpOperatorPolicyAdministration>().CreateAsync(new("Synthetic explicit deny",
            McpOperatorEnvironment.Production, McpOperatorPolicyEffect.Deny, 30, new(McpOperatorPrincipalSelectorKind.OAuthClientId, issued.CredentialId),
            new(McpOperatorTargetSelectorKind.Tenant, selected[1]), null, McpOperatorOperationFamily.AutomationRead,
            "netratel_flows/list", new(), expiry, null), owner, ct);
        Assert.False((await OperationAsync(oldClient, "netratel_flows", "list", new { tenantId = selected[1] }, ct)).GetProperty("success").GetBoolean());
        var before = await db.McpOperatorPolicies.AsNoTracking().OrderBy(policy => policy.Id).Select(policy => policy.Id).ToArrayAsync(ct);

        var credentials = scope.ServiceProvider.GetRequiredService<IIntegrationCredentialService>();
        var current = Assert.Single(await credentials.ListAsync(owner, ct));
        Guid rotationId = Guid.NewGuid();
        var lifecycle = scope.ServiceProvider.GetRequiredService<IntegrationCredentialLifecycle>();
        var rotated = await lifecycle.RotateAsync(owner, issued.CredentialId, new(rotationId, current.LifecycleRevision!, IntegrationKeyRotationMode.Planned), ct);
        using var newHttp = CredentialTransport(mcp, rotated.Key.Secret, out _);
        await using var newClient = await ConnectAsync(newHttp, ct);
        AssertSuccessful(await OperationAsync(newClient, "netratel_flows", "list", new { tenantId = selected[0] }, ct));
        await lifecycle.AcknowledgeRotationAsync(owner, issued.CredentialId, rotationId, rotated.ConfirmationRevision, ct);
        var failed = await Record.ExceptionAsync(() => OperationAsync(oldClient, "netratel_flows", "list", new { tenantId = selected[0] }, ct));
        Assert.NotNull(failed);
        Assert.Contains(HttpStatusCode.Unauthorized, transport.Statuses);
        AssertSuccessful(await OperationAsync(newClient, "netratel_flows", "list", new { tenantId = selected[0] }, ct));
        Assert.False((await OperationAsync(newClient, "netratel_flows", "list", new { tenantId = selected[1] }, ct)).GetProperty("success").GetBoolean());
        Assert.Equal(before, await db.McpOperatorPolicies.AsNoTracking().OrderBy(policy => policy.Id).Select(policy => policy.Id).ToArrayAsync(ct));
    }

    private static async Task<(ClaimsPrincipal Principal, PrincipalRoleAssignment? Assignment)> SeedCredentialOwnerAsync(
        IServiceProvider services, NetRatelIdentityDbContext identity, bool oidc, CancellationToken ct)
    {
        const string owner = "synthetic-mcp-owner";
        const string issuer = "https://issuer.example.test/oidc";
        const string subject = "synthetic-native-oidc-owner";
        identity.ApplicationPrincipals.Add(new() { Id = owner, ExternalIssuer = oidc ? issuer : null, ExternalSubject = oidc ? subject : null });
        var claims = new List<Claim> { new("netratel_principal_id", owner) };
        PrincipalRoleAssignment? assignment = null;
        if (oidc)
        {
            claims.AddRange([new("iss", issuer), new("sub", subject)]);
            await services.GetRequiredService<IEffectiveAccessService>().ReconcileBuiltInRolesAsync(ct);
            var role = await identity.AccessRoles.SingleAsync(role => role.IsInstanceAdministratorRole, ct);
            assignment = new() { PrincipalId = owner, RoleId = role.Id };
            identity.PrincipalRoleAssignments.Add(assignment);
        }
        else identity.Users.Add(new() { Id = owner, PrincipalId = owner, UserName = owner, IsInstanceAdministrator = true, IsEnabled = true });
        await identity.SaveChangesAsync(ct);
        return (new(new ClaimsIdentity(claims, oidc ? "Oidc" : "LocalSession")), assignment);
    }

    private static async Task<WebApplication> StartCredentialProtocolApiAsync(string connection, string resource,
        McpOperatorDelegationOptions options, CancellationToken ct, Action<IServiceCollection>? configure = null,
        bool directStdio = false)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
            { EnvironmentName = directStdio ? Environments.Development : Environments.Production });
        if (directStdio) builder.WebHost.ConfigureKestrel(server => server.Listen(IPAddress.Loopback, 0));
        else builder.WebHost.UseTestServer();
        builder.Configuration["Integration:HttpMcp:PublicResourceUri"] = resource;
        builder.Services.AddDbContext<NetRatelIdentityDbContext>(db => db.UseNpgsql(connection));
        builder.Services.AddDbContext<OrchestratorDbContext>(db => db.UseNpgsql(connection));
        builder.Services.AddSingleton(TimeProvider.System);
        builder.Services.AddSingleton<IDataProtectionProvider>(new EphemeralDataProtectionProvider());
        builder.Services.AddSingleton(options);
        builder.Services.AddSingleton(new McpOperatorDelegationTokenService(options));
        builder.Services.AddSingleton(new McpOperatorLocalAgentOptions());
        builder.Services.AddScoped<IntegrationCredentialService>();
        builder.Services.AddScoped<IIntegrationCredentialService>(provider => provider.GetRequiredService<IntegrationCredentialService>());
        builder.Services.AddScoped<IIntegrationCredentialCurrentVerifier>(provider => provider.GetRequiredService<IntegrationCredentialService>());
        builder.Services.AddScoped<IEffectiveAccessService, EffectiveAccessService>();
        builder.Services.AddScoped<IIntegrationCredentialGrantValidator, IntegrationCredentialGrantValidator>();
        builder.Services.AddScoped<IntegrationSetupService>();
        builder.Services.AddScoped<IntegrationCredentialLifecycle>();
        builder.Services.AddScoped<IntegrationPairingService>();
        builder.Services.AddScoped<IMcpOperatorPolicyAdministration, McpOperatorPolicyAdministration>();
        builder.Services.AddScoped<IMcpOperatorAuthorization, McpOperatorAuthorization>();
        builder.Services.AddScoped<IMcpOperatorConfirmationService, McpOperatorConfirmationService>();
        builder.Services.AddScoped<IFlowDefinitionService, FlowPersistenceService>();
        builder.Services.AddSingleton(Stub<ITenantService>((method, _) => throw new NotSupportedException(method)));
        builder.Services.Configure<DeploymentBrandingOptions>(branding => branding.SiteUrl = "https://mcp.example.test");
        builder.Services.AddScoped<IDeploymentBrandingService, DeploymentBrandingService>();
        builder.Services.AddScoped<HttpHostSetupService>();
        builder.Services.AddScoped<IApplicationPrincipalResolver, ApplicationPrincipalResolver>();
        configure?.Invoke(builder.Services);
        builder.Services.AddScoped(services => new ManagedOperationAdmission(services.GetRequiredService<IEffectiveAccessService>(),
            services.GetRequiredService<IApplicationPrincipalResolver>(),
            services.GetRequiredService<IMcpOperatorAuthorization>(), null!, services.GetRequiredService<OrchestratorDbContext>(), null!,
            services.GetRequiredService<IHostEnvironment>()));
        builder.Services.AddAuthentication(directStdio ? IntegrationCredentialAuthenticationHandler.SchemeName : "ReviewedTest")
            .AddScheme<AuthenticationSchemeOptions, GatewayAuthentication>("ReviewedTest", _ => { })
            .AddScheme<AuthenticationSchemeOptions, IntegrationCredentialAuthenticationHandler>(IntegrationCredentialAuthenticationHandler.SchemeName, _ => { });
        builder.Services.AddAuthorization(auth =>
        {
            auth.AddPolicy("M2MOnly", policy => policy.RequireAuthenticatedUser());
            auth.AddPolicy(ManagedOperationAuthorization.PolicyName, policy => policy.RequireAuthenticatedUser());
            auth.AddPolicy("McpLocalDelegationExchange", policy => policy.AddAuthenticationSchemes(IntegrationCredentialAuthenticationHandler.SchemeName).RequireAuthenticatedUser());
        });
        var app = builder.Build();
        app.UseAuthentication(); app.UseMiddleware<McpOperatorDelegationMiddleware>(); app.UseAuthorization();
        app.MapMcpLocalDelegationEndpoints(); app.MapManagedOperationEndpoints();
        app.MapMcpOperatorTenantEndpoints(); app.MapMcpOperatorAuthenticationStatusEndpoints();
        await app.StartAsync(ct);
        return app;
    }

    private static async Task<WebApplication> StartCredentialProtocolMcpAsync(WebApplication api, string resource,
        McpOperatorDelegationOptions options, CancellationToken ct)
    {
        var configPath = Path.Combine(Path.GetTempPath(), $"netratel-mcp-fixture-{Guid.NewGuid():N}.json");
        var configuration = new NetRatel.AgentClient.AgentClientConfiguration("https://api.example.test",
            "https://issuer.example.test/token", "fixture-outbound", "fixture", "synthetic-outbound", "mcp:read");
        await File.WriteAllTextAsync(configPath, JsonSerializer.Serialize(configuration, NetRatel.AgentClient.AgentClientConfiguration.JsonOptions), ct);
        try { return await StartConfiguredMcpAsync(api, resource, options, configPath, ct); }
        finally { File.Delete(configPath); }
    }

    private static async Task<WebApplication> StartConfiguredMcpAsync(WebApplication api, string resource,
        McpOperatorDelegationOptions options, string configurationPath, CancellationToken ct)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = Environments.Production });
        builder.WebHost.UseTestServer();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["NetRatel:Mcp:Http:PublicResourceUri"] = resource, ["NetRatel:Mcp:Http:AllowedOrigins:0"] = "https://operator.example.test",
            ["NetRatel:Mcp:Http:Instance"] = "prod", ["NetRatel:Mcp:Http:OperatorSurfaceEnabled"] = "true",
            ["NetRatel:Mcp:Http:ConfigurationPath"] = configurationPath,
            ["NetRatel:Mcp:Http:DevApiBaseUrl"] = "https://dev-api.example.test", ["NetRatel:Mcp:Http:ProdApiBaseUrl"] = "https://api.example.test",
            ["NetRatel:Mcp:Http:LocalCredentialMode"] = "true", ["NetRatel:Mcp:Delegation:Enabled"] = "true",
            ["NetRatel:Mcp:Delegation:Issuer"] = options.Issuer, ["NetRatel:Mcp:Delegation:Audience"] = options.Audience,
            ["NetRatel:Mcp:Delegation:ServicePrincipal"] = options.ServicePrincipal, ["NetRatel:Mcp:Delegation:KeyId"] = options.KeyId,
            ["NetRatel:Mcp:Delegation:SharedKeyBase64"] = options.SharedKeyBase64
        });
        NetRatelMcpHttpApplication.ConfigureServices(builder);
        builder.Services.AddHttpClient(McpLocalCredentialAuthenticationHandler.ApiHttpClientName).ConfigurePrimaryHttpMessageHandler(() => api.GetTestServer().CreateHandler());
        builder.Services.AddSingleton<INetRatelMcpApiClient>(services => new ApiForwarder(api.GetTestClient(), services.GetRequiredService<IMcpOperatorDelegationContext>()));
        var app = builder.Build();
        NetRatelMcpHttpApplication.ConfigurePipeline(app);
        await app.StartAsync(ct);
        return app;
    }

    private static HttpClient CredentialTransport(WebApplication mcp, string bearer, out TransportEvidence evidence)
    {
        evidence = new(mcp.GetTestServer().CreateHandler());
        var client = new HttpClient(evidence) { BaseAddress = mcp.GetTestServer().BaseAddress };
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
        return client;
    }

    private static Task<McpClient> ConnectAsync(HttpClient client, CancellationToken ct) => McpClient.CreateAsync(
        new HttpClientTransport(new() { Endpoint = new Uri(client.BaseAddress!, "/mcp"), TransportMode = HttpTransportMode.StreamableHttp }, client), cancellationToken: ct);

    private static async Task<JsonElement> OperationAsync(McpClient client, string tool, string operation, object? request, CancellationToken ct)
    {
        var arguments = new Dictionary<string, object?> { ["operation"] = operation };
        if (request is not null)
            arguments["request"] = request;
        var result = await client.CallToolAsync(tool, arguments, cancellationToken: ct);
        return result.StructuredContent ?? throw new InvalidOperationException("The native call returned no structured result.");
    }

    private static void AssertSuccessful(JsonElement result)
    {
        if (result.GetProperty("success").GetBoolean())
            return;

        var failure = result.GetProperty("failure");
        Assert.Fail($"{failure.GetProperty("requiredOperation").GetString()} failed with {failure.GetProperty("code").GetString()} ({failure.GetProperty("layer").GetString()}).");
    }

    private sealed class TransportEvidence(HttpMessageHandler inner) : DelegatingHandler(inner)
    {
        public System.Collections.Concurrent.ConcurrentQueue<HttpStatusCode> Statuses { get; } = new();
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var response = await base.SendAsync(request, ct);
            Statuses.Enqueue(response.StatusCode);
            return response;
        }
    }
}
