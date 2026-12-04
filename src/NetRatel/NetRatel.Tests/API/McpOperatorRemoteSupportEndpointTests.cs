using System.Net;
using System.Net.Http.Headers;
using System.Security.Claims;
using System.Text;
using System.Text.Encodings.Web;
using AwesomeAssertions;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using NetRatel.API.Endpoints.Client;
using NetRatel.API.Middleware;
using NetRatel.API.Services;
using NetRatel.Application.Operations;
using NetRatel.Application.Presence;
using NetRatel.Shared.Operations;
using Xunit;

namespace NetRatel.Tests.API;

public sealed class McpOperatorRemoteSupportEndpointTests
{
    private static readonly Guid Agent = Guid.Parse("18d31616-e870-4e22-b35d-1b228b1cc85f");
    private static string Root => $"/api/v2/mcp/operator/agents/42/{Agent:D}/remote-support";

    [Theory]
    [InlineData("presence")]
    [InlineData("capabilities")]
    [InlineData("inventory")]
    public async Task Reads_require_exact_delegation_and_audit_the_operator_subject(string operation)
    {
        var admission = new RecordingAdmission();
        using var app = await BuildAsync(admission);
        var client = app.GetTestClient();
        (await client.GetAsync(Root + "/" + operation)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("M2M");
        (await client.GetAsync(Root + "/" + operation)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        Delegate(app, client, operation, Guid.NewGuid());
        (await client.GetAsync(Root + "/" + operation)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        admission.Recorded.Should().BeEmpty();
        Delegate(app, client, operation, Agent);
        using var response = await client.GetAsync(Root + "/" + operation);
        if (operation == "presence")
        {
            response.StatusCode.Should().Be(HttpStatusCode.OK);
            admission.Recorded.Should().ContainSingle().Which.Subject.Should().Be("operator@example.test");
        }
        else
        {
            response.StatusCode.Should().Be(HttpStatusCode.Gone);
            (await response.Content.ReadAsStringAsync()).Should().Contain("remote_support_upgrade_required");
            admission.Recorded.Should().BeEmpty();
        }
        admission.Evaluated.Should().ContainSingle().Which.RequiredScopes.Should().Contain("netratel.mcp.observe");
    }

    [Fact]
    public async Task Policy_revocation_before_read_returns_actionable_403()
    {
        using var app = await BuildAsync(new RecordingAdmission("target_policy_missing"));
        using var client = app.GetTestClient();
        Delegate(app, client, "presence", Agent);
        using var response = await client.GetAsync(Root + "/presence");
        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        var json = await response.Content.ReadAsStringAsync();
        json.Should().Contain("target_policy_missing").And.Contain("netratel.mcp.observe");
    }

    [Theory]
    [InlineData("preview")]
    [InlineData("confirm")]
    public async Task Retired_inventory_refresh_cannot_plan_or_dispatch(string step)
    {
        var admission = new RecordingAdmission();
        using var app = await BuildAsync(admission);
        using var client = app.GetTestClient();
        Delegate(app, client, "refresh_inventory", Agent);
        using var response = await client.PostAsync(Root + "/refresh-inventory/" + step, null);
        response.StatusCode.Should().Be(HttpStatusCode.Gone);
        (await response.Content.ReadAsStringAsync()).Should().Contain("remote_support_upgrade_required");
        admission.Recorded.Should().BeEmpty();
    }

    private static void Delegate(IHost app, HttpClient client, string operation, Guid target)
    {
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("M2M");
        client.DefaultRequestHeaders.Remove(McpOperatorDelegationOptions.HeaderName);
        client.DefaultRequestHeaders.Add(McpOperatorDelegationOptions.HeaderName,
            app.Services.GetRequiredService<McpOperatorDelegationTokenService>().Create(
                new McpOperatorDelegationIdentity("operator@example.test", "operator-client", "operator-client", [], ["Operator"], ["netratel.mcp.observe", "netratel.mcp.execute"]),
                new McpOperatorDelegationRequest("netratel_remote_support_v2", operation, "remote-support-test",
                    "https://mcp.dev.example/mcp", "dev", 42, target, "remote-support-test-correlation")));
    }

    private static async Task<IHost> BuildAsync(RecordingAdmission admission)
    {
        return await Host.CreateDefaultBuilder().ConfigureWebHost(web =>
        {
            web.UseEnvironment(Environments.Development).UseTestServer();
            web.ConfigureServices(services =>
            {
                services.AddRouting();
                services.AddAuthentication("M2M").AddScheme<AuthenticationSchemeOptions, TestM2mAuthenticationHandler>("M2M", _ => { });
                services.AddAuthorization(options => options.AddPolicy("M2MOnly", policy => policy.RequireAuthenticatedUser()));
                services.AddSingleton(new McpOperatorDelegationOptions { Enabled = true, Issuer = "netratel-mcp-dev",
                    Audience = "netratel-api-dev", ServicePrincipal = "netratel-mcp-http-dev", KeyId = "test-key",
                    SharedKeyBase64 = Convert.ToBase64String(Encoding.UTF8.GetBytes("delegation-test-key-must-be-at-least-32-bytes")), LifetimeSeconds = 90 });
                services.AddSingleton<McpOperatorDelegationTokenService>();
                services.AddSingleton<IMcpOperatorRouteAdmission>(admission);
                services.AddSingleton<IClientPresenceRouter>(new TestPresence(new ClientKey(42, Agent)));
                services.AddSingleton(TimeProvider.System);
            });
            web.Configure(app =>
            {
                app.UseRouting(); app.UseAuthentication(); app.UseMiddleware<McpOperatorDelegationMiddleware>(); app.UseAuthorization();
                app.UseEndpoints(endpoints => endpoints.MapMcpOperatorRemoteSupportEndpoints());
            });
        }).StartAsync();
    }

    private sealed class RecordingAdmission(string? recordFailureCode = null) : IMcpOperatorRouteAdmission
    {
        private static readonly Guid PolicyId = Guid.Parse("9252da81-08cf-4f62-a546-241428329d2b");
        public List<McpOperatorRouteAccessRequest> Evaluated { get; } = [];
        public List<McpOperatorAcceptedAudit> Recorded { get; } = [];

        public Task<McpOperatorRouteAdmission> EvaluateAsync(McpOperatorRouteAccessRequest request, CancellationToken cancellationToken)
        {
            Evaluated.Add(request);
            var operation = McpOperatorOperationCatalog.Find(request.Tool, request.Operation)!;
            var access = new McpOperatorAccessRequest(
                request.Environment,
                request.Principal,
                request.TenantId,
                request.AgentId,
                McpOperatorTargetClassification.DevelopmentSafe,
                operation.OperationFamily,
                $"{request.Tool}/{request.Operation}",
                request.RequiredScopes,
                operation.ConfirmationClass,
                request.CorrelationId,
                request.RequestId,
                "test-target-digest",
                new HashSet<string>(["qa"], StringComparer.Ordinal),
                request.McpResource,
                request.McpInstance,
                request.Tool,
                TargetOnline: request.TargetOnline,
                CapabilityAvailable: request.CapabilityAvailable);
            var decision = !request.TargetOnline
                ? McpOperatorDecision.Denied(access, "target_offline", McpOperatorAuthorizationLayer.Target, [PolicyId])
                : !request.CapabilityAvailable
                    ? McpOperatorDecision.Denied(access, "capability_unavailable", McpOperatorAuthorizationLayer.Capability, [PolicyId])
                    : new McpOperatorDecision(true, null, null, [PolicyId], new McpOperatorConstraints(), "test-target-digest", access, 1);
            return Task.FromResult(new McpOperatorRouteAdmission(decision, operation));
        }

        public Task<McpOperatorAcceptedAudit> RecordAcceptedAsync(McpOperatorRouteAccessRequest request, CancellationToken cancellationToken)
        {
            if (recordFailureCode is not null)
                throw new McpOperatorAdmissionRejectedException(recordFailureCode);

            var operation = McpOperatorOperationCatalog.Find(request.Tool, request.Operation)!;
            var audit = new McpOperatorAcceptedAudit(
                Guid.NewGuid(),
                PolicyId,
                request.Environment,
                request.ServicePrincipal,
                request.Principal.Subject,
                request.Principal.ClientId,
                request.Principal.AuthorizedParty,
                request.Principal.Groups.Order(StringComparer.Ordinal).ToArray(),
                request.Principal.Roles.Order(StringComparer.Ordinal).ToArray(),
                request.Principal.Scopes.Order(StringComparer.Ordinal).ToArray(),
                request.McpResource,
                request.McpInstance,
                request.Tool,
                request.TenantId,
                request.AgentId,
                operation.OperationFamily,
                $"{request.Tool}/{request.Operation}",
                request.CorrelationId,
                request.RequestId,
                DateTimeOffset.UtcNow);
            Recorded.Add(audit);
            return Task.FromResult(audit);
        }
    }

    private sealed class TestPresence(ClientKey client) : IClientPresenceRouter
    {
        public Task<GatewayPresenceSessionStarted> StartSessionAsync(StartGatewayPresenceSession message, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<PresenceMessageResult> RecordHeartbeatAsync(RecordGatewayHeartbeat message, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<PresenceMessageResult> EndSessionAsync(EndGatewayPresenceSession message, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<ClientPresenceRouteStatus> ProbeAsync(CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<ClientPresenceSnapshot> GetSnapshotAsync(ClientKey value, CancellationToken cancellationToken) => Task.FromResult(new ClientPresenceSnapshot(
            value,
            value == client ? ClientPresenceStatus.Online : ClientPresenceStatus.Offline,
            1,
            Guid.NewGuid(),
            1,
            DateTimeOffset.UtcNow,
            "1.0",
            ["terminal"],
            null,
            "test",
            true));
    }

    private sealed class TestM2mAuthenticationHandler(
        IOptionsMonitor<AuthenticationSchemeOptions> options,
        ILoggerFactory logger,
        UrlEncoder encoder)
        : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
    {
        protected override Task<AuthenticateResult> HandleAuthenticateAsync() =>
            Request.Headers.Authorization == "M2M"
                ? Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(
                    new ClaimsPrincipal(new ClaimsIdentity([new Claim("sub", "netratel-mcp-http-dev")], Scheme.Name)),
                    Scheme.Name)))
                : Task.FromResult(AuthenticateResult.Fail("Missing M2M authentication."));
    }
}
