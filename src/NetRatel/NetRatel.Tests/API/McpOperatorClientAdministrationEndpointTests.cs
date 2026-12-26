using AwesomeAssertions;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Claims;
using System.Text.Encodings.Web;
using System.Text.Json;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using NetRatel.AgentGateway.Contracts.V1;
using NetRatel.API.Endpoints.Client;
using NetRatel.API.Gateway;
using NetRatel.API.Middleware;
using NetRatel.Application.Agents;
using NetRatel.Application.Operations;
using NetRatel.Application.Presence;
using NetRatel.Infrastructure.Services;
using NetRatel.Infrastructure.Persistence;
using NetRatel.Shared.Operations;
using Xunit;

namespace NetRatel.Tests.API;

public sealed class McpOperatorClientAdministrationEndpointTests
{
    [Fact]
    public async Task CapabilitiesUsesSharedReadinessForEachOwnerWithoutLeakingShellsOrFallingBack()
    {
        var ct = TestContext.Current.CancellationToken;
        var clientKey = new ClientKey(7, Guid.NewGuid());
        var connection = Guid.NewGuid();
        var owner = new OwnerKey(clientKey, connection, 17);
        var terminal = new GatewayCapabilityReadiness(
            new(owner, GatewayCapability.Terminal, Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), 1),
            new(DateTimeOffset.UtcNow, ["private-shell-marker"], true));
        var file = new GatewayCapabilityReadiness(
            new(owner, GatewayCapability.File, Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), 2),
            new(DateTimeOffset.UtcNow, ["file-read-range-v1"]));
        var readiness = new Readiness([terminal, file]);
        var localFiles = new LocalFiles(connection);
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = Environments.Production });
        builder.WebHost.UseTestServer();
        builder.Services.AddAuthentication("Test").AddScheme<AuthenticationSchemeOptions, TestAuth>("Test", _ => { });
        builder.Services.AddAuthorization(options => options.AddPolicy("M2MOnly", policy => policy.RequireAuthenticatedUser()));
        builder.Services.AddSingleton<McpOperatorLocalAgentOptions>();
        builder.Services.AddSingleton<IMcpOperatorRouteAdmission, Admission>();
        builder.Services.AddSingleton<IClientPresenceRouter>(new Presence(clientKey, connection));
        builder.Services.AddSingleton<IClientPresenceReadModel>(_ => throw new NotSupportedException());
        builder.Services.AddSingleton<IAgentManagementService>(_ => throw new NotSupportedException());
        builder.Services.AddSingleton<IPrimaryClientAgentBindingService>(_ => throw new NotSupportedException());
        builder.Services.AddSingleton<IAgentFileGatewaySessionRegistry>(localFiles);
        builder.Services.AddSingleton<IGatewayCapabilityReadinessReader>(readiness);
        await using var app = builder.Build();
        app.UseRouting();
        app.UseAuthentication();
        app.Use(async (http, next) =>
        {
            http.Items[McpOperatorDelegationMiddleware.HttpContextItemKey] = new McpOperatorDelegation(
                new McpOperatorDelegationIdentity("operator", "operator-client", null, [], ["Operator"], ["netratel.mcp.observe"]),
                "mcp-service", "netratel_clients", "capabilities", "request-1", DateTimeOffset.UtcNow.AddMinutes(1),
                "https://mcp.example/mcp", "prod", clientKey.TenantId, clientKey.AgentId, "correlation-1");
            await next();
        });
        app.UseAuthorization();
        app.MapMcpOperatorClientAdministrationEndpoints();
        await app.StartAsync(ct);
        using var http = app.GetTestClient();
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Test");
        var path = $"/api/v2/mcp/operator/agents/7/{clientKey.AgentId:D}/clients/capabilities";
        using var response = await http.GetAsync(path, ct);
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var json = await response.Content.ReadAsStringAsync(ct);
        json.Should().NotContain("private-shell-marker");
        using var body = JsonDocument.Parse(json);
        body.RootElement.GetProperty("terminal").GetProperty("supported").GetBoolean().Should().BeTrue();
        body.RootElement.GetProperty("terminal").GetProperty("transportReady").GetBoolean().Should().BeTrue();
        body.RootElement.GetProperty("file").GetProperty("sessionActive").GetBoolean().Should().BeTrue();
        body.RootElement.GetProperty("file").GetProperty("fenceMatchesPresence").GetBoolean().Should().BeTrue();
        body.RootElement.GetProperty("file").GetProperty("negotiatedCapabilities")[0].GetString().Should().Be("file-read-range-v1");
        localFiles.Lookups.Should().Be(0);

        readiness.Items = [terminal];
        using var absent = await http.GetAsync(path, ct);
        using var absentBody = JsonDocument.Parse(await absent.Content.ReadAsStringAsync(ct));
        absentBody.RootElement.GetProperty("file").GetProperty("sessionActive").GetBoolean().Should().BeFalse();
        absentBody.RootElement.GetProperty("file").GetProperty("readinessReason").GetString().Should().Be("file_gateway_not_admitted");
        localFiles.Lookups.Should().Be(0);
        readiness.Items = [file];
        using var noTerminal = await http.GetAsync(path, ct);
        using var noTerminalBody = JsonDocument.Parse(await noTerminal.Content.ReadAsStringAsync(ct));
        noTerminalBody.RootElement.GetProperty("terminal").GetProperty("transportReady").GetBoolean().Should().BeFalse();
        noTerminalBody.RootElement.GetProperty("terminal").GetProperty("readinessReason").GetString().Should().Be("terminal_transport_not_admitted");
        using var wrongTenant = await http.GetAsync(path.Replace("/agents/7/", "/agents/8/"), ct);
        wrongTenant.StatusCode.Should().NotBe(HttpStatusCode.OK);
        readiness.Reads.Should().Be(3);
    }
    [Fact]
    public void Production_client_routes_use_only_exact_m2m_operator_routes()
    {
        var builder = WebApplication.CreateBuilder();
        builder.Services.AddSingleton<McpOperatorLocalAgentOptions>();
        builder.Services.AddSingleton<IMcpOperatorRouteAdmission>(_ => throw new NotSupportedException());
        builder.Services.AddSingleton<IAgentManagementService>(_ => throw new NotSupportedException());
        builder.Services.AddSingleton<IClientPresenceReadModel>(_ => throw new NotSupportedException());
        builder.Services.AddSingleton<IPrimaryClientAgentBindingService>(_ => throw new NotSupportedException());
        var app = builder.Build();

        app.MapMcpOperatorClientAdministrationEndpoints();

        var routes = ((IEndpointRouteBuilder)app).DataSources.SelectMany(source => source.Endpoints)
            .OfType<RouteEndpoint>()
            .Where(endpoint => endpoint.RoutePattern.RawText?.StartsWith("/api/v2/mcp/operator/agents/{tenantId:int}/{agentId:guid}/clients", StringComparison.Ordinal) is true)
            .ToArray();

        routes.Select(route => route.RoutePattern.RawText).Should().BeEquivalentTo(
            "/api/v2/mcp/operator/agents/{tenantId:int}/{agentId:guid}/clients/",
            "/api/v2/mcp/operator/agents/{tenantId:int}/{agentId:guid}/clients/presence",
            "/api/v2/mcp/operator/agents/{tenantId:int}/{agentId:guid}/clients/capabilities",
            "/api/v2/mcp/operator/agents/{tenantId:int}/{agentId:guid}/clients/binding",
            "/api/v2/mcp/operator/agents/{tenantId:int}/{agentId:guid}/clients/telemetry",
            "/api/v2/mcp/operator/agents/{tenantId:int}/{agentId:guid}/clients/update-attempts",
            "/api/v2/mcp/operator/agents/{tenantId:int}/{agentId:guid}/clients/update-metadata",
            "/api/v2/mcp/operator/agents/{tenantId:int}/{agentId:guid}/clients/ping/preview",
            "/api/v2/mcp/operator/agents/{tenantId:int}/{agentId:guid}/clients/ping/confirm",
            "/api/v2/mcp/operator/agents/{tenantId:int}/{agentId:guid}/clients/software-update/preview",
            "/api/v2/mcp/operator/agents/{tenantId:int}/{agentId:guid}/clients/software-update/confirm",
            "/api/v2/mcp/operator/agents/{tenantId:int}/{agentId:guid}/clients/disable/preview",
            "/api/v2/mcp/operator/agents/{tenantId:int}/{agentId:guid}/clients/disable/confirm",
            "/api/v2/mcp/operator/agents/{tenantId:int}/{agentId:guid}/clients/enable/preview",
            "/api/v2/mcp/operator/agents/{tenantId:int}/{agentId:guid}/clients/enable/confirm",
            "/api/v2/mcp/operator/agents/{tenantId:int}/{agentId:guid}/clients/delete/preview",
            "/api/v2/mcp/operator/agents/{tenantId:int}/{agentId:guid}/clients/delete/confirm");
        routes.Should().OnlyContain(route => route.Metadata.GetOrderedMetadata<IAuthorizeData>()
            .Any(metadata => metadata.Policy == "M2MOnly"));
    }
    private sealed class Readiness(IReadOnlyList<GatewayCapabilityReadiness> items) : IGatewayCapabilityReadinessReader
    {
        public IReadOnlyList<GatewayCapabilityReadiness> Items { get; set; } = items;
        public int Reads { get; private set; }
        public Task<IReadOnlyList<GatewayCapabilityReadiness>> ReadAsync(IReadOnlyCollection<ClientKey> clients, CancellationToken ct)
        { Reads++; return Task.FromResult<IReadOnlyList<GatewayCapabilityReadiness>>(Items.Where(item => clients.Contains(item.Lease.Owner.Client)).ToArray()); }
    }

    private sealed class Presence(ClientKey client, Guid connection) : IClientPresenceRouter
    {
        public Task<ClientPresenceSnapshot> GetSnapshotAsync(ClientKey value, CancellationToken ct) => Task.FromResult(new ClientPresenceSnapshot(
            value, value == client ? ClientPresenceStatus.Online : ClientPresenceStatus.Offline, 17, connection, 1,
            DateTimeOffset.UtcNow, "1.0", ["file-gateway", "terminal-gateway"], null, "postgres-committed-presence", true));
        public Task<GatewayPresenceSessionStarted> StartSessionAsync(StartGatewayPresenceSession message, CancellationToken ct) => throw new NotSupportedException();
        public Task<PresenceMessageResult> RecordHeartbeatAsync(RecordGatewayHeartbeat message, CancellationToken ct) => throw new NotSupportedException();
        public Task<PresenceMessageResult> EndSessionAsync(EndGatewayPresenceSession message, CancellationToken ct) => throw new NotSupportedException();
        public Task<ClientPresenceRouteStatus> ProbeAsync(CancellationToken ct) => throw new NotSupportedException();
    }

    private sealed class LocalFiles(Guid connection) : IAgentFileGatewaySessionRegistry
    {
        public int Lookups { get; private set; }
        public GatewayFileGatewayAvailability? GetAvailability(ClientKey client)
        { Lookups++; return new(connection, 17, ["stale-local"], DateTimeOffset.UtcNow); }
        public AgentFileGatewayRegistration Register(ClientKey client, Guid connectionId, ulong connectionEpoch) => throw new NotSupportedException();
        public Task<IReadOnlyList<GatewayFileEntry>> ListAsync(ClientKey client, string path, int pageSize, CancellationToken ct) => throw new NotSupportedException();
        public Task<GatewayFileReadOperation> ReadAsync(ClientKey client, string path, CancellationToken ct) => throw new NotSupportedException();
        public Task WriteAsync(ClientKey client, string path, Stream source, CancellationToken ct) => throw new NotSupportedException();
        public bool TryAccept(ClientKey client, FileRequestAccepted accepted) => false;
        public bool TryAddPage(ClientKey client, FileListPage page) => false;
        public Task<bool> TryAddReadChunkAsync(ClientKey client, FileTransferChunk chunk, CancellationToken ct) => Task.FromResult(false);
        public bool TryComplete(ClientKey client, FileRequestCompleted completed) => false;
        public bool TryFail(ClientKey client, FileRequestFailed failed) => false;
    }

    private sealed class TestAuth(IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder)
        : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
    {
        protected override Task<AuthenticateResult> HandleAuthenticateAsync() => Task.FromResult(AuthenticateResult.Success(
            new AuthenticationTicket(new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, "mcp-service")], Scheme.Name)), Scheme.Name)));
    }

    private sealed class Admission : IMcpOperatorRouteAdmission
    {
        public Task<McpOperatorRouteAdmission> EvaluateAsync(McpOperatorRouteAccessRequest request, CancellationToken ct)
        {
            var access = new McpOperatorAccessRequest(request.Environment, request.Principal, request.TenantId, request.AgentId, null,
                McpOperatorOperationFamily.Observability, $"{request.Tool}/{request.Operation}", request.RequiredScopes,
                McpOperatorConfirmationClass.None, request.CorrelationId, request.RequestId,
                McpResource: request.McpResource, McpInstance: request.McpInstance, Tool: request.Tool,
                TargetOnline: request.TargetOnline, CapabilityAvailable: request.CapabilityAvailable);
            return Task.FromResult(new McpOperatorRouteAdmission(new McpOperatorDecision(true, null, null, [], new McpOperatorConstraints(), null, access),
                McpOperatorOperationCatalog.Find(request.Tool, request.Operation)));
        }
        public Task<McpOperatorAcceptedAudit> RecordAcceptedAsync(McpOperatorRouteAccessRequest request, CancellationToken ct) => Task.FromResult(new McpOperatorAcceptedAudit(
            Guid.NewGuid(), Guid.NewGuid(), request.Environment, request.ServicePrincipal, request.Principal.Subject,
            request.Principal.ClientId, request.Principal.AuthorizedParty, [], [], request.Principal.Scopes.ToArray(),
            request.McpResource, request.McpInstance, request.Tool, request.TenantId, request.AgentId,
            McpOperatorOperationFamily.Observability, $"{request.Tool}/{request.Operation}", request.CorrelationId, request.RequestId, DateTimeOffset.UtcNow));
    }
}
