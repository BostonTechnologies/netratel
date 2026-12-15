using AwesomeAssertions;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Tokens;
using NetRatel.AgentClient;
using NetRatel.API.Middleware;
using NetRatel.API.Endpoints.Auth;
using NetRatel.API.Security.Integration;
using NetRatel.Infrastructure.Identity;
using NetRatel.Infrastructure.Identity.Authorization;
using NetRatel.Mcp.Core;
using NetRatel.Mcp.Http;
using NetRatel.Shared.Operations;
using NetRatel.Tests.Infrastructure;
using System.Net;
using System.Net.Http.Headers;
using System.IdentityModel.Tokens.Jwt;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using Xunit;

namespace NetRatel.Tests.Mcp;

[Collection(PostgreSqlPersistenceCollection.Name)]
public sealed partial class NetRatelMcpHttpTests(PostgreSqlPersistenceFixture postgres)
{
    private static readonly SymmetricSecurityKey TestSigningKey = new(Encoding.UTF8.GetBytes("netratel-mcp-test-signing-key-for-http-protocol-discovery"));

    [Fact]
    public void Delegation_assertion_preserves_bounded_caller_identity_without_an_oauth_bearer()
    {
        var options = new McpOperatorDelegationOptions
        {
            Enabled = true,
            Issuer = "netratel-mcp-dev",
            Audience = "netratel-api-dev",
            ServicePrincipal = "netratel-mcp-http-dev",
            KeyId = "dev-2026-08",
            SharedKeyBase64 = Convert.ToBase64String(Encoding.UTF8.GetBytes("delegation-test-key-must-be-at-least-32-bytes")),
            LifetimeSeconds = 90
        };
        var tokens = new McpOperatorDelegationTokenService(options);
        var agentId = Guid.Parse("f3beb72c-615c-457f-8047-11d4749fa845");
        var assertion = tokens.Create(
            new McpOperatorDelegationIdentity(
                "operator-123",
                "oauth-client",
                "oauth-client",
                ["netratel-operators"],
                ["McpOperator"],
                ["mcp:read", "mcp:operate"]),
            new McpOperatorDelegationRequest(
                "netratel_files",
                "collect",
                "request-123",
                "https://mcp.dev.example/mcp",
                "dev",
                42,
                agentId,
                "trace-123"));

        assertion.Should().NotContain("Bearer");
        tokens.TryValidate(assertion, out var delegation).Should().BeTrue();
        delegation!.Identity.Subject.Should().Be("operator-123");
        delegation.Identity.Scopes.Should().BeEquivalentTo("mcp:operate", "mcp:read");
        delegation.ServicePrincipal.Should().Be("netratel-mcp-http-dev");
        delegation.Tool.Should().Be("netratel_files");
        delegation.Operation.Should().Be("collect");
        delegation.RequestId.Should().Be("request-123");
        delegation.Resource.Should().Be("https://mcp.dev.example/mcp");
        delegation.Instance.Should().Be("dev");
        delegation.TenantId.Should().Be(42);
        delegation.AgentId.Should().Be(agentId);
        delegation.CorrelationId.Should().Be("trace-123");
    }

    [Fact]
    public void Delegation_propagation_binds_policy_disable_to_the_explicit_verified_target_selector()
    {
        var options = new McpOperatorDelegationOptions
        {
            Enabled = true,
            Issuer = "netratel-mcp-dev",
            Audience = "netratel-api-dev",
            ServicePrincipal = "netratel-mcp-http-dev",
            KeyId = "dev-2026-08",
            SharedKeyBase64 = Convert.ToBase64String(Encoding.UTF8.GetBytes("delegation-test-key-must-be-at-least-32-bytes"))
        };
        var tokens = new McpOperatorDelegationTokenService(options);
        var context = new McpOperatorDelegationContext();
        var propagation = new McpOperatorDelegationPropagation(options, tokens, context, HostContext("dev"), ValidOptions());
        var caller = new ClaimsPrincipal(new ClaimsIdentity(
        [
            new Claim("sub", "policy.admin@example.test"),
            new Claim("scope", NetRatelMcpHttpOptions.DefaultAdminScope),
            new Claim("roles", "PolicyAdministrator")
        ], "test"));
        var arguments = new Dictionary<string, JsonElement>(StringComparer.Ordinal)
        {
            ["operation"] = JsonSerializer.SerializeToElement("preview_disable"),
            ["request"] = JsonSerializer.SerializeToElement(new
            {
                policyId = "68310e19-5f49-4e63-a73d-342e98940c26",
                expectedVersion = 1,
                target = new { kind = 2, tenantId = 42 }
            })
        };

        using (propagation.Begin(caller, "netratel_policy", arguments))
        {
            context.CurrentAssertion.Should().NotBeNullOrWhiteSpace();
            tokens.TryValidate(context.CurrentAssertion!, out var delegation).Should().BeTrue();
            delegation!.Tool.Should().Be("netratel_policy");
            delegation.Operation.Should().Be("preview_disable");
            delegation.TenantId.Should().Be(42);
            delegation.AgentId.Should().BeNull();
        }
    }

    [Fact]
    public void Delegation_propagation_keeps_production_tenant_administration_on_the_control_plane()
    {
        var options = new McpOperatorDelegationOptions
        {
            Enabled = true,
            Issuer = "netratel-mcp-dev",
            Audience = "netratel-api-dev",
            ServicePrincipal = "netratel-mcp-http-dev",
            KeyId = "dev-2026-08",
            SharedKeyBase64 = Convert.ToBase64String(Encoding.UTF8.GetBytes("delegation-test-key-must-be-at-least-32-bytes"))
        };
        var tokens = new McpOperatorDelegationTokenService(options);
        var context = new McpOperatorDelegationContext();
        var propagation = new McpOperatorDelegationPropagation(options, tokens, context, HostContext("prod"), ValidOptions());
        var caller = new ClaimsPrincipal(new ClaimsIdentity(
        [
            new Claim("sub", "tenant.admin@example.test"),
            new Claim("tenant_id", "42"),
            new Claim("scope", NetRatelMcpHttpOptions.DefaultAdminScope),
            new Claim("roles", "Administrator")
        ], "test"));
        var arguments = new Dictionary<string, JsonElement>(StringComparer.Ordinal)
        {
            ["operation"] = JsonSerializer.SerializeToElement("update"),
            ["request"] = JsonSerializer.SerializeToElement(new { tenantId = 42, expectedVersion = 3 })
        };

        using (propagation.Begin(caller, "netratel_tenants", arguments))
        {
            tokens.TryValidate(context.CurrentAssertion!, out var delegation).Should().BeTrue();
            delegation!.Tool.Should().Be("netratel_tenants");
            delegation.Operation.Should().Be("update");
            delegation.TenantId.Should().BeNull();
            delegation.AgentId.Should().BeNull();
            delegation.Identity.ActiveTenantId.Should().Be(42);
        }
    }

    [Fact]
    public void Delegation_propagation_carries_only_the_closed_schema_object_reference_for_authoritative_resolution()
    {
        var options = DelegationOptions();
        var tokens = new McpOperatorDelegationTokenService(options);
        var context = new McpOperatorDelegationContext();
        var propagation = new McpOperatorDelegationPropagation(options, tokens, context, HostContext("prod"), ValidOptions());
        var caller = new ClaimsPrincipal(new ClaimsIdentity([new Claim("sub", "operator@example.test")], "test"));
        var agentId = Guid.NewGuid();
        var arguments = new Dictionary<string, JsonElement>(StringComparer.Ordinal)
        {
            ["operation"] = JsonSerializer.SerializeToElement("get"),
            ["request"] = JsonSerializer.SerializeToElement(new { tenantId = 42, agentId, jobId = "123" })
        };

        using (propagation.Begin(caller, "netratel_jobs", arguments))
        {
            tokens.TryValidate(context.CurrentAssertion!, out var delegation).Should().BeTrue();
            delegation!.TenantId.Should().Be(42);
            delegation.AgentId.Should().Be(agentId);
            delegation.ObjectReference.Should().Be("123");
            delegation.ObjectTargetResolutionEnabled.Should().BeTrue();
        }
    }

    [Fact]
    public void Delegation_assertion_rejects_tampering_and_is_removed_when_its_context_scope_ends()
    {
        var options = new McpOperatorDelegationOptions
        {
            Enabled = true,
            Issuer = "netratel-mcp-dev",
            Audience = "netratel-api-dev",
            ServicePrincipal = "netratel-mcp-http-dev",
            KeyId = "dev-2026-08",
            SharedKeyBase64 = Convert.ToBase64String(Encoding.UTF8.GetBytes("delegation-test-key-must-be-at-least-32-bytes"))
        };
        var tokens = new McpOperatorDelegationTokenService(options);
        var assertion = tokens.Create(new McpOperatorDelegationIdentity("operator-123", null, null, [], [], ["mcp:read"]), "netratel_health", "get", "request-123");
        var context = new McpOperatorDelegationContext();

        using (context.Begin(assertion))
        {
            context.CurrentAssertion.Should().Be(assertion);
            tokens.TryValidate(assertion + "x", out _).Should().BeFalse();
        }

        context.CurrentAssertion.Should().BeNull();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Prepared_delegation_reaches_outbound_requests_across_awaits_without_crossing_callers(bool localCredentialMode)
    {
        var options = DelegationOptions();
        var tokens = new McpOperatorDelegationTokenService(options);
        var context = new McpOperatorDelegationContext();
        var httpOptions = ValidOptions();
        httpOptions.LocalCredentialMode = localCredentialMode;
        var host = HostContext("dev");
        var callers = new System.Collections.Concurrent.ConcurrentBag<string>();
        using var clients = new DelegationHttpClientFactory(async (request, cancellationToken) =>
        {
            // Both the local exchange and service-token mint must really yield.
            await Task.Yield();
            cancellationToken.ThrowIfCancellationRequested();
            if (request.RequestUri!.AbsolutePath == McpLocalDelegationEndpoints.ExchangePath)
            {
                var subject = request.Headers.Authorization!.Parameter!["nrt_ic_".Length..];
                tokens.TryValidate(request.Headers.GetValues(McpLocalDelegationEndpoints.PairingHeaderName).Single(), out var pairing)
                    .Should().BeTrue();
                pairing!.Tool.Should().Be("netratel_auth");
                pairing.Operation.Should().Be("status");
                var assertion = tokens.Create(new McpOperatorDelegationIdentity(subject, null, null, [], [], ["mcp:read"]),
                    "netratel_auth", "status", Guid.NewGuid().ToString("N"));
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(new { assertion }) };
            }
            if (request.RequestUri.AbsolutePath == "/token")
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(new { access_token = "gateway-service-token", expires_in = 300 }) };

            request.Headers.Authorization!.Parameter.Should().Be("gateway-service-token");
            tokens.TryValidate(request.Headers.GetValues(McpOperatorDelegationOptions.HeaderName).Single(), out var delegation)
                .Should().BeTrue();
            delegation!.Identity.Subject.Should().Be(request.RequestUri.Segments.Last());
            callers.Add(delegation.Identity.Subject);
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(new { ok = true }) };
        });

        async Task InvokeAsync(string subject)
        {
            var http = new DefaultHttpContext();
            http.Request.Headers.Authorization = $"Bearer nrt_ic_{subject}";
            var propagation = new McpOperatorDelegationPropagation(options, tokens, context, host, httpOptions,
                new HttpContextAccessor { HttpContext = http }, clients, new McpLocalCredentialPairingService(tokens, host, httpOptions));
            var caller = new ClaimsPrincipal(new ClaimsIdentity([new Claim("sub", subject)], "test"));
            var assertion = await propagation.CreateAssertionAsync(caller, "netratel_auth", Arguments("status"), CancellationToken.None);
            context.CurrentAssertion.Should().BeNull();
            using (propagation.Begin(assertion))
            {
                await Task.Yield();
                var outbound = DelegatedOutboundClient(clients, host, context);
                await outbound.GetAsync($"/api/probe/{subject}");
                context.CurrentAssertion.Should().Be(assertion);
            }
            context.CurrentAssertion.Should().BeNull();
        }

        await Task.WhenAll(InvokeAsync("operator-one"), InvokeAsync("operator-two"));
        callers.Should().BeEquivalentTo("operator-one", "operator-two");
        context.CurrentAssertion.Should().BeNull();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Delegation_scope_restores_previous_caller_after_awaited_failure_or_cancellation(bool cancel)
    {
        var options = DelegationOptions();
        var tokens = new McpOperatorDelegationTokenService(options);
        var context = new McpOperatorDelegationContext();
        var host = HostContext("dev");
        var propagation = new McpOperatorDelegationPropagation(options, tokens, context, host, ValidOptions());
        using var cancellation = new CancellationTokenSource();
        using var clients = new DelegationHttpClientFactory(async (request, cancellationToken) =>
        {
            await Task.Yield();
            if (request.RequestUri!.AbsolutePath == "/token")
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(new { access_token = "gateway-service-token", expires_in = 300 }) };
            request.Headers.Contains(McpOperatorDelegationOptions.HeaderName).Should().BeTrue();
            if (cancel)
            {
                cancellation.Cancel();
                cancellationToken.ThrowIfCancellationRequested();
            }
            throw new InvalidOperationException("Synthetic downstream failure.");
        });

        using (context.Begin("outer-caller"))
        {
            async Task InvokeAsync()
            {
                var caller = new ClaimsPrincipal(new ClaimsIdentity([new Claim("sub", "inner-caller")], "test"));
                var assertion = await propagation.CreateAssertionAsync(caller, "netratel_auth", Arguments("status"), cancellation.Token);
                try
                {
                    using (propagation.Begin(assertion))
                        await DelegatedOutboundClient(clients, host, context).GetAsync("/api/probe", cancellation.Token);
                }
                finally
                {
                    context.CurrentAssertion.Should().Be("outer-caller");
                }
            }

            if (cancel)
                await Assert.ThrowsAnyAsync<OperationCanceledException>(InvokeAsync);
            else
                await Assert.ThrowsAsync<InvalidOperationException>(InvokeAsync);
            context.CurrentAssertion.Should().Be("outer-caller");
        }
        context.CurrentAssertion.Should().BeNull();
    }

    [Fact]
    public async Task Api_delegation_middleware_exposes_only_a_valid_signed_assertion()
    {
        var options = new McpOperatorDelegationOptions
        {
            Enabled = true,
            Issuer = "netratel-mcp-dev",
            Audience = "netratel-api-dev",
            ServicePrincipal = "netratel-mcp-http-dev",
            KeyId = "dev-2026-08",
            SharedKeyBase64 = Convert.ToBase64String(Encoding.UTF8.GetBytes("delegation-test-key-must-be-at-least-32-bytes"))
        };
        var tokens = new McpOperatorDelegationTokenService(options);
        var assertion = tokens.Create(new McpOperatorDelegationIdentity("operator-123", null, null, [], [], ["mcp:read"]), "netratel_health", "get", "request-123");
        var downstreamCalled = false;
        var middleware = new McpOperatorDelegationMiddleware(
            _ =>
            {
                downstreamCalled = true;
                return Task.CompletedTask;
            },
            options,
            tokens);
        var valid = new DefaultHttpContext();
        valid.Request.Headers[McpOperatorDelegationOptions.HeaderName] = assertion;

        await middleware.InvokeAsync(valid);

        downstreamCalled.Should().BeTrue();
        valid.TryGetMcpOperatorDelegation(out var delegation).Should().BeTrue();
        delegation!.Identity.Subject.Should().Be("operator-123");

        downstreamCalled = false;
        var tampered = new DefaultHttpContext();
        tampered.Request.Headers[McpOperatorDelegationOptions.HeaderName] = assertion + "x";

        await middleware.InvokeAsync(tampered);

        downstreamCalled.Should().BeFalse();
        tampered.Response.StatusCode.Should().Be(StatusCodes.Status401Unauthorized);
        tampered.TryGetMcpOperatorDelegation(out _).Should().BeFalse();
    }

    [Fact]
    public async Task Health_and_protected_resource_metadata_are_anonymous()
    {
        await using var host = await CreateApplicationAsync();
        var client = host.Application.GetTestClient();

        var health = await client.GetAsync("/health/live");
        var metadata = await client.GetAsync("/.well-known/oauth-protected-resource/mcp");

        health.StatusCode.Should().Be(HttpStatusCode.OK);
        metadata.StatusCode.Should().Be(HttpStatusCode.OK);
        var payload = await metadata.Content.ReadAsStringAsync();
        payload.Should().Contain("https://mcp.dev.example/mcp");
        payload.Should().Contain(NetRatelMcpHttpOptions.DefaultReadScope)
            .And.Contain(NetRatelMcpHttpOptions.DefaultObserveScope)
            .And.Contain(NetRatelMcpHttpOptions.DefaultFilesScope)
            .And.Contain(NetRatelMcpHttpOptions.DefaultDevelopmentWriteScope)
            .And.Contain(NetRatelMcpHttpOptions.DefaultExecuteScope)
            .And.Contain(NetRatelMcpHttpOptions.DefaultDevelopmentOnboardingScope)
            .And.Contain(NetRatelMcpHttpOptions.DefaultAdminScope)
            .And.Contain(NetRatelMcpHttpOptions.OfflineAccessScope)
            .And.Contain("\"openid\"")
            .And.Contain("\"profile\"");
    }

    [Fact]
    public async Task Local_credential_mode_starts_without_oidc_configuration_and_does_not_publish_oauth_metadata()
    {
        await using var host = await CreateApplicationAsync(localCredentialMode: true);
        var client = host.Application.GetTestClient();

        (await client.GetAsync("/health/live")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await client.GetAsync("/.well-known/oauth-protected-resource/mcp")).StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized, HttpStatusCode.Unauthorized, "local_credential_invalid")]
    [InlineData(HttpStatusCode.Forbidden, HttpStatusCode.Forbidden, "local_credential_forbidden")]
    [InlineData(HttpStatusCode.TooManyRequests, HttpStatusCode.TooManyRequests, "local_credential_throttled")]
    [InlineData(HttpStatusCode.InternalServerError, HttpStatusCode.ServiceUnavailable, "local_credential_exchange_unavailable")]
    [InlineData(HttpStatusCode.BadRequest, HttpStatusCode.BadGateway, "local_credential_exchange_protocol_error")]
    public async Task Local_credential_authentication_preserves_safe_upstream_failure_classification(
        HttpStatusCode upstreamStatus,
        HttpStatusCode expectedStatus,
        string? expectedCode)
    {
        using var response = new HttpResponseMessage(upstreamStatus);
        if (upstreamStatus == HttpStatusCode.TooManyRequests)
            response.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromSeconds(17));
        await using var app = await CreateLocalCredentialFailureApplicationAsync(new StaticHttpMessageHandler(response));

        using var result = await SendLocalCredentialRequestAsync(app);

        var payload = await result.Content.ReadAsStringAsync();
        result.StatusCode.Should().Be(expectedStatus, payload);
        if (expectedCode is null)
            payload.Should().BeEmpty();
        else
            JsonSerializer.Deserialize<LocalCredentialFailureResponse>(payload, new JsonSerializerOptions(JsonSerializerDefaults.Web))
                .Should().Be(new LocalCredentialFailureResponse(expectedCode));
        if (expectedStatus == HttpStatusCode.TooManyRequests)
            result.Headers.RetryAfter!.Delta.Should().Be(TimeSpan.FromSeconds(17));
    }

    [Theory]
    [InlineData(false, HttpStatusCode.ServiceUnavailable, "local_credential_exchange_unavailable")]
    [InlineData(true, HttpStatusCode.GatewayTimeout, "local_credential_exchange_timed_out")]
    public async Task Local_credential_authentication_classifies_transport_failures_without_transport_detail(
        bool timedOut,
        HttpStatusCode expectedStatus,
        string expectedCode)
    {
        Exception exception = timedOut
            ? new TaskCanceledException("upstream timeout detail must not be returned")
            : new HttpRequestException("upstream address detail must not be returned");
        await using var app = await CreateLocalCredentialFailureApplicationAsync(new ThrowingHttpMessageHandler(exception));

        using var result = await SendLocalCredentialRequestAsync(app);

        result.StatusCode.Should().Be(expectedStatus);
        (await result.Content.ReadFromJsonAsync<LocalCredentialFailureResponse>()).Should().Be(new LocalCredentialFailureResponse(expectedCode));
        (await result.Content.ReadAsStringAsync()).Should().NotContain("detail");
    }

    [Fact]
    public async Task Local_credential_authentication_treats_malformed_success_payload_as_a_safe_gateway_failure()
    {
        using var response = new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = JsonContent.Create(new { ownerPrincipalId = "owner-only" })
        };
        await using var app = await CreateLocalCredentialFailureApplicationAsync(new StaticHttpMessageHandler(response));

        using var result = await SendLocalCredentialRequestAsync(app);

        result.StatusCode.Should().Be(HttpStatusCode.BadGateway);
        (await result.Content.ReadFromJsonAsync<LocalCredentialFailureResponse>()).Should()
            .Be(new LocalCredentialFailureResponse("local_credential_exchange_protocol_error"));
    }

    [Fact]
    public async Task Local_credential_authentication_rejects_an_oversized_success_payload_without_reading_a_gateway_error()
    {
        using var response = new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(new string('x', 17 * 1024), Encoding.UTF8, "application/json")
        };
        await using var app = await CreateLocalCredentialFailureApplicationAsync(new StaticHttpMessageHandler(response));

        using var result = await SendLocalCredentialRequestAsync(app);

        result.StatusCode.Should().Be(HttpStatusCode.BadGateway);
        (await result.Content.ReadFromJsonAsync<LocalCredentialFailureResponse>()).Should()
            .Be(new LocalCredentialFailureResponse("local_credential_exchange_protocol_error"));
    }

    [Fact]
    public void Local_execution_assertion_keeps_only_non_secret_credential_identity_and_permission()
    {
        var options = new McpOperatorDelegationOptions
        {
            Enabled = true,
            Issuer = "netratel-mcp-dev",
            Audience = "netratel-api-dev",
            ServicePrincipal = "netratel-mcp-http-dev",
            KeyId = "dev-2026-08",
            SharedKeyBase64 = Convert.ToBase64String(Encoding.UTF8.GetBytes("delegation-test-key-must-be-at-least-32-bytes"))
        };
        var tokens = new McpOperatorDelegationTokenService(options);
        var assertion = tokens.Create(
            new McpOperatorDelegationIdentity("local-owner", "credential-public-id", "netratel-local-http-mcp", [], ["Operator"], ["netratel.mcp.observe"]),
            new McpOperatorDelegationRequest("netratel_clients", "presence", "request-123", "https://mcp.dev.example/mcp", "dev", 42, Guid.NewGuid())
            {
                IngressCredentialId = "credential-internal-id",
                IngressPermission = "telemetry.read"
            });

        assertion.Should().NotContain("nrt_ic_");
        tokens.TryValidate(assertion, out var delegation).Should().BeTrue();
        delegation!.IngressCredentialId.Should().Be("credential-internal-id");
        delegation.IngressPermission.Should().Be("telemetry.read");
    }

    [Fact]
    public async Task Local_exchange_requires_a_paired_resource_and_returns_only_a_short_lived_execution_assertion()
    {
        var options = DelegationOptions();
        var tokens = new McpOperatorDelegationTokenService(options);
        var agentId = Guid.NewGuid();
        var pairing = tokens.Create(
            new McpOperatorDelegationIdentity("netratel-local-gateway", "netratel-local-gateway", null, [], [], []),
            new McpOperatorDelegationRequest("netratel_clients", "presence", "pairing-request", "https://mcp.dev.example/mcp", "dev", 42, agentId));
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = Environments.Development });
        builder.WebHost.UseTestServer();
        builder.Services.AddAuthentication(IntegrationCredentialAuthenticationHandler.SchemeName)
            .AddScheme<AuthenticationSchemeOptions, LocalExchangeAuthenticationHandler>(IntegrationCredentialAuthenticationHandler.SchemeName, _ => { });
        builder.Services.AddAuthorization(options => options.AddPolicy("McpLocalDelegationExchange", policy =>
        {
            policy.AddAuthenticationSchemes(IntegrationCredentialAuthenticationHandler.SchemeName);
            policy.RequireAuthenticatedUser();
            policy.RequireAssertion(context => context.User.HasClaim("integration_credential_purpose", "http_mcp"));
        }));
        builder.Services.AddSingleton(tokens);
        builder.Services.AddSingleton<IEffectiveAccessService, AllowingEffectiveAccessService>();
        var app = builder.Build();
        app.UseAuthentication();
        app.UseAuthorization();
        app.MapMcpLocalDelegationEndpoints();
        await app.StartAsync();
        try
        {
            var client = app.GetTestClient();
            using var request = new HttpRequestMessage(HttpMethod.Post, McpLocalDelegationEndpoints.ExchangePath);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", "nrt_ic_not-forwarded-to-business-api");
            request.Headers.Add(McpLocalDelegationEndpoints.PairingHeaderName, pairing);

            using var response = await client.SendAsync(request);

            response.StatusCode.Should().Be(HttpStatusCode.OK);
            using var payload = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            var assertion = payload.RootElement.GetProperty("assertion").GetString();
            assertion.Should().NotContain("nrt_ic_");
            tokens.TryValidate(assertion, out var execution).Should().BeTrue();
            execution!.Identity.Subject.Should().Be("local-owner");
            execution.IngressCredentialId.Should().Be("credential-id");
            execution.IngressPermission.Should().Be(NetRatelPermissions.TelemetryRead);
            execution.Resource.Should().Be("https://mcp.dev.example/mcp");
        }
        finally
        {
            await app.DisposeAsync();
        }
    }

    [Fact]
    public async Task Local_credential_mcp_journey_uses_persisted_authority_and_revokes_an_already_minted_execution()
    {
        var tokens = new McpOperatorDelegationTokenService(LocalCredentialDelegationOptions());
        await using var api = await CreatePersistedLocalCredentialApiAsync(tokens);
        await using var mcp = await CreateApplicationAsync(
            localCredentialMode: true,
            localCredentialApiHandler: api.Application.GetTestServer().CreateHandler());
        var mcpClient = mcp.Application.GetTestClient();

        using var mcpRequest = McpRequest(8, "tools/call", new
        {
            name = "netratel_capabilities",
            arguments = new { operation = "get" }
        });
        mcpRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", api.Credential.Secret);

        using var mcpResponse = await mcpClient.SendAsync(mcpRequest);

        mcpResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        using var mcpPayload = await ReadMcpPayloadAsync(mcpResponse);
        var mcpResult = mcpPayload.RootElement.GetProperty("result");
        (!mcpResult.TryGetProperty("isError", out var isError) || !isError.GetBoolean()).Should().BeTrue();

        var pairing = tokens.Create(
            new McpOperatorDelegationIdentity("netratel-local-gateway", "netratel-local-gateway", null, [], [], []),
            new McpOperatorDelegationRequest("netratel_capabilities", "get", "persisted-journey", "https://mcp.dev.example/mcp", "dev"));
        var apiClient = api.Application.GetTestClient();
        using var exchange = new HttpRequestMessage(HttpMethod.Post, McpLocalDelegationEndpoints.ExchangePath);
        exchange.Headers.Authorization = new AuthenticationHeaderValue("Bearer", api.Credential.Secret);
        exchange.Headers.Add(McpLocalDelegationEndpoints.PairingHeaderName, pairing);
        using var exchangeResponse = await apiClient.SendAsync(exchange);

        exchangeResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        using var exchangePayload = JsonDocument.Parse(await exchangeResponse.Content.ReadAsStringAsync());
        var assertion = exchangePayload.RootElement.GetProperty("assertion").GetString();
        assertion.Should().NotBeNullOrWhiteSpace();
        assertion.Should().NotContain("nrt_ic_");

        using var acceptedExecution = new HttpRequestMessage(HttpMethod.Get, "/api/test/delegated-execution");
        acceptedExecution.Headers.Add(McpOperatorDelegationOptions.HeaderName, assertion);
        (await apiClient.SendAsync(acceptedExecution)).StatusCode.Should().Be(HttpStatusCode.OK);

        await api.RevokeCredentialAsync();

        using var revokedExecution = new HttpRequestMessage(HttpMethod.Get, "/api/test/delegated-execution");
        revokedExecution.Headers.Add(McpOperatorDelegationOptions.HeaderName, assertion);
        using var revokedResponse = await apiClient.SendAsync(revokedExecution);

        revokedResponse.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await revokedResponse.Content.ReadFromJsonAsync<LocalCredentialFailureResponse>()).Should()
            .Be(new LocalCredentialFailureResponse("delegated_identity_revoked"));
    }

    [Fact]
    public async Task Local_credential_postgres_exchange_isolates_concurrent_callers_and_rechecks_revocation()
    {
        var connectionString = await postgres.CreateDatabaseAsync();
        var tokens = new McpOperatorDelegationTokenService(LocalCredentialDelegationOptions());
        await using var api = await CreatePersistedLocalCredentialApiAsync(
            tokens,
            options => options.UseNpgsql(connectionString));
        var unauthorizedCredential = await api.CreateCredentialAsync(
            "local-owner-without-discovery",
            NetRatelPermissions.TelemetryRead);
        var pairing = tokens.Create(
            new McpOperatorDelegationIdentity("netratel-local-gateway", "netratel-local-gateway", null, [], [], []),
            new McpOperatorDelegationRequest("netratel_capabilities", "get", "postgres-concurrent-journey", "https://mcp.dev.example/mcp", "dev"));

        var responses = await Task.WhenAll(
            api.ExchangeAsync(api.Credential.Secret, pairing),
            api.ExchangeAsync(unauthorizedCredential.Secret, pairing));
        using var authorizedExchange = responses[0];
        using var unauthorizedExchange = responses[1];

        authorizedExchange.StatusCode.Should().Be(HttpStatusCode.OK);
        unauthorizedExchange.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        using var exchangePayload = JsonDocument.Parse(await authorizedExchange.Content.ReadAsStringAsync());
        var assertion = exchangePayload.RootElement.GetProperty("assertion").GetString();
        assertion.Should().NotBeNullOrWhiteSpace();

        using var acceptedExecution = new HttpRequestMessage(HttpMethod.Get, "/api/test/delegated-execution");
        acceptedExecution.Headers.Add(McpOperatorDelegationOptions.HeaderName, assertion);
        (await api.Application.GetTestClient().SendAsync(acceptedExecution)).StatusCode.Should().Be(HttpStatusCode.OK);

        await api.RevokeCredentialAsync();

        using var revokedExecution = new HttpRequestMessage(HttpMethod.Get, "/api/test/delegated-execution");
        revokedExecution.Headers.Add(McpOperatorDelegationOptions.HeaderName, assertion);
        (await api.Application.GetTestClient().SendAsync(revokedExecution)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Theory]
    [InlineData("netratel_capabilities", "get", null, NetRatelPermissions.McpDiscoveryRead)]
    [InlineData("netratel_tenants", "list", null, NetRatelPermissions.TenantAdministration)]
    [InlineData("netratel_onboarding", "collateral", 42, NetRatelPermissions.TenantAdministration)]
    public async Task Local_exchange_uses_the_catalogued_no_target_or_tenant_scope_without_an_invented_agent(
        string tool,
        string operation,
        int? tenantId,
        string expectedPermission)
    {
        var options = DelegationOptions();
        var tokens = new McpOperatorDelegationTokenService(options);
        var pairing = tokens.Create(
            new McpOperatorDelegationIdentity("netratel-local-gateway", "netratel-local-gateway", null, [], [], []),
            new McpOperatorDelegationRequest(tool, operation, "pairing-request", "https://mcp.dev.example/mcp", "dev", tenantId, null));
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = Environments.Development });
        builder.WebHost.UseTestServer();
        builder.Services.AddAuthentication(IntegrationCredentialAuthenticationHandler.SchemeName)
            .AddScheme<AuthenticationSchemeOptions, LocalExchangeAuthenticationHandler>(IntegrationCredentialAuthenticationHandler.SchemeName, _ => { });
        builder.Services.AddAuthorization(options => options.AddPolicy("McpLocalDelegationExchange", policy =>
        {
            policy.AddAuthenticationSchemes(IntegrationCredentialAuthenticationHandler.SchemeName);
            policy.RequireAuthenticatedUser();
            policy.RequireAssertion(context => context.User.HasClaim("integration_credential_purpose", "http_mcp"));
        }));
        builder.Services.AddSingleton(tokens);
        builder.Services.AddSingleton<IEffectiveAccessService, AllowingEffectiveAccessService>();
        var app = builder.Build();
        app.UseAuthentication();
        app.UseAuthorization();
        app.MapMcpLocalDelegationEndpoints();
        await app.StartAsync();
        try
        {
            var client = app.GetTestClient();
            using var request = new HttpRequestMessage(HttpMethod.Post, McpLocalDelegationEndpoints.ExchangePath);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", "nrt_ic_not-forwarded-to-business-api");
            request.Headers.Add(McpLocalDelegationEndpoints.PairingHeaderName, pairing);

            using var response = await client.SendAsync(request);

            response.StatusCode.Should().Be(HttpStatusCode.OK);
            var assertion = (await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync())).RootElement.GetProperty("assertion").GetString();
            tokens.TryValidate(assertion, out var execution).Should().BeTrue();
            execution!.TenantId.Should().Be(tenantId);
            execution.AgentId.Should().BeNull();
            execution.IngressPermission.Should().Be(expectedPermission);
        }
        finally
        {
            await app.DisposeAsync();
        }
    }

    [Fact]
    public async Task Local_exchange_rejects_a_tenant_pair_for_a_no_business_target_operation()
    {
        var options = DelegationOptions();
        var tokens = new McpOperatorDelegationTokenService(options);
        var pairing = tokens.Create(
            new McpOperatorDelegationIdentity("netratel-local-gateway", "netratel-local-gateway", null, [], [], []),
            new McpOperatorDelegationRequest("netratel_tenants", "list", "pairing-request", "https://mcp.dev.example/mcp", "dev", 42, null));
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = Environments.Development });
        builder.WebHost.UseTestServer();
        builder.Services.AddAuthentication(IntegrationCredentialAuthenticationHandler.SchemeName)
            .AddScheme<AuthenticationSchemeOptions, LocalExchangeAuthenticationHandler>(IntegrationCredentialAuthenticationHandler.SchemeName, _ => { });
        builder.Services.AddAuthorization(options => options.AddPolicy("McpLocalDelegationExchange", policy =>
        {
            policy.AddAuthenticationSchemes(IntegrationCredentialAuthenticationHandler.SchemeName);
            policy.RequireAuthenticatedUser();
            policy.RequireAssertion(context => context.User.HasClaim("integration_credential_purpose", "http_mcp"));
        }));
        builder.Services.AddSingleton(tokens);
        builder.Services.AddSingleton<IEffectiveAccessService, AllowingEffectiveAccessService>();
        var app = builder.Build();
        app.UseAuthentication();
        app.UseAuthorization();
        app.MapMcpLocalDelegationEndpoints();
        await app.StartAsync();
        try
        {
            var client = app.GetTestClient();
            using var request = new HttpRequestMessage(HttpMethod.Post, McpLocalDelegationEndpoints.ExchangePath);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", "nrt_ic_not-forwarded-to-business-api");
            request.Headers.Add(McpLocalDelegationEndpoints.PairingHeaderName, pairing);

            (await client.SendAsync(request)).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        }
        finally
        {
            await app.DisposeAsync();
        }
    }

    [Fact]
    public async Task Local_exchange_rejects_an_object_reference_when_its_persisted_owner_does_not_match_the_pairing_target()
    {
        var options = DelegationOptions();
        var tokens = new McpOperatorDelegationTokenService(options);
        var agentId = Guid.NewGuid();
        var pairing = tokens.Create(
            new McpOperatorDelegationIdentity("netratel-local-gateway", "netratel-local-gateway", null, [], [], []),
            new McpOperatorDelegationRequest("netratel_jobs", "get", "pairing-request", "https://mcp.dev.example/mcp", "dev", 42, agentId)
            {
                ObjectReference = "1001",
                ObjectTargetResolutionEnabled = true
            });
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = Environments.Development });
        builder.WebHost.UseTestServer();
        builder.Services.AddAuthentication(IntegrationCredentialAuthenticationHandler.SchemeName)
            .AddScheme<AuthenticationSchemeOptions, LocalExchangeAuthenticationHandler>(IntegrationCredentialAuthenticationHandler.SchemeName, _ => { });
        builder.Services.AddAuthorization(options => options.AddPolicy("McpLocalDelegationExchange", policy =>
        {
            policy.AddAuthenticationSchemes(IntegrationCredentialAuthenticationHandler.SchemeName);
            policy.RequireAuthenticatedUser();
            policy.RequireAssertion(context => context.User.HasClaim("integration_credential_purpose", "http_mcp"));
        }));
        builder.Services.AddSingleton(tokens);
        builder.Services.AddSingleton<IEffectiveAccessService, AllowingEffectiveAccessService>();
        builder.Services.AddSingleton<IMcpOperationObjectTargetResolver>(new RejectingObjectTargetResolver());
        var app = builder.Build();
        app.UseAuthentication();
        app.UseAuthorization();
        app.MapMcpLocalDelegationEndpoints();
        await app.StartAsync();
        try
        {
            var client = app.GetTestClient();
            using var request = new HttpRequestMessage(HttpMethod.Post, McpLocalDelegationEndpoints.ExchangePath);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", "nrt_ic_not-forwarded-to-business-api");
            request.Headers.Add(McpLocalDelegationEndpoints.PairingHeaderName, pairing);

            (await client.SendAsync(request)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        }
        finally
        {
            await app.DisposeAsync();
        }
    }

    [Fact]
    public async Task Mcp_route_rejects_an_unauthenticated_request_with_resource_metadata()
    {
        await using var host = await CreateApplicationAsync();
        var client = host.Application.GetTestClient();
        using var request = new HttpRequestMessage(HttpMethod.Post, "/mcp")
        {
            Content = JsonContent.Create(new { jsonrpc = "2.0", id = 1, method = "tools/list" })
        };

        var response = await client.SendAsync(request);

        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        response.Headers.GetValues("WWW-Authenticate").Should().ContainSingle(value => value.Contains("resource_metadata=", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Authenticated_http_protocol_publishes_the_shared_closed_catalog_resources_and_prompts()
    {
        await using var host = await CreateApplicationAsync();
        var client = host.Application.GetTestClient();

        using var initialize = await client.SendAsync(McpRequest(1, "initialize", new
        {
            protocolVersion = "2025-11-25",
            capabilities = new { },
            clientInfo = new { name = "netratel-http-test", version = "1.0" }
        }));
        initialize.StatusCode.Should().Be(HttpStatusCode.OK);

        using var tools = await client.SendAsync(McpRequest(2, "tools/list", new { }));
        tools.StatusCode.Should().Be(HttpStatusCode.OK);
        using var toolsPayload = await ReadMcpPayloadAsync(tools);
        var publishedTools = toolsPayload.RootElement.GetProperty("result").GetProperty("tools").EnumerateArray().ToArray();
        var expectedTools = NetRatelMcpToolDefinitions.CreateForHttp()
            .ToDictionary(tool => tool.ProtocolTool.Name, StringComparer.Ordinal);
        publishedTools.Select(tool => tool.GetProperty("name").GetString()).Should().BeEquivalentTo(expectedTools.Keys);
        foreach (var published in publishedTools)
        {
            var expected = expectedTools[published.GetProperty("name").GetString()!].ProtocolTool;
            published.GetProperty("title").GetString().Should().NotBeNullOrWhiteSpace();
            published.GetProperty("description").GetString().Should().NotBeNullOrWhiteSpace();
            published.GetProperty("annotations").ValueKind.Should().Be(JsonValueKind.Object);
            published.GetProperty("inputSchema").GetRawText().Should().Be(expected.InputSchema.GetRawText());
            published.GetProperty("outputSchema").GetRawText().Should().Be(expected.OutputSchema!.Value.GetRawText());
        }

        using var resources = await client.SendAsync(McpRequest(3, "resources/list", new { }));
        resources.StatusCode.Should().Be(HttpStatusCode.OK);
        using var resourcesPayload = await ReadMcpPayloadAsync(resources);
        var publishedResources = resourcesPayload.RootElement.GetProperty("result").GetProperty("resources").EnumerateArray().ToArray();
        publishedResources.Select(resource => resource.GetProperty("uri").GetString())
            .Should().BeEquivalentTo(NetRatelMcpCatalog.Resources);
        foreach (var resource in publishedResources)
        {
            using var read = await client.SendAsync(McpRequest(4, "resources/read", new { uri = resource.GetProperty("uri").GetString() }));
            read.StatusCode.Should().Be(HttpStatusCode.OK);
            using var readPayload = await ReadMcpPayloadAsync(read);
            readPayload.RootElement.GetProperty("result").GetProperty("contents").EnumerateArray().Should().NotBeEmpty();
        }

        using var prompts = await client.SendAsync(McpRequest(5, "prompts/list", new { }));
        prompts.StatusCode.Should().Be(HttpStatusCode.OK);
        using var promptsPayload = await ReadMcpPayloadAsync(prompts);
        promptsPayload.RootElement.GetProperty("result").GetProperty("prompts").EnumerateArray()
            .Select(prompt => prompt.GetProperty("name").GetString())
            .Should().BeEquivalentTo(NetRatelMcpCatalog.Prompts);
        using var prompt = await client.SendAsync(McpRequest(6, "prompts/get", new { name = "controlled_remote_execution", arguments = new { } }));
        prompt.StatusCode.Should().Be(HttpStatusCode.OK);
        using var promptPayload = await ReadMcpPayloadAsync(prompt);
        promptPayload.RootElement.GetProperty("result").GetProperty("messages").EnumerateArray().Should().NotBeEmpty();
    }

    [Theory]
    [InlineData("inspect_client", "client", null)]
    [InlineData("inspect_client", "client", "")]
    [InlineData("inspect_client", "client", "  ")]
    [InlineData("inspect_client", "client", "bad\u0001name")]
    [InlineData("diagnose_job_run", "jobRunId", null)]
    [InlineData("diagnose_job_run", "jobRunId", "")]
    [InlineData("diagnose_job_run", "jobRunId", "  ")]
    [InlineData("diagnose_job_run", "jobRunId", "1e3")]
    [InlineData("diagnose_job_run", "jobRunId", "-1")]
    [InlineData("diagnose_job_run", "jobRunId", "0")]
    [InlineData("diagnose_job_run", "jobRunId", "9223372036854775808")]
    public async Task Prompt_invalid_arguments_return_actionable_invalid_params_and_preserve_request_id(string name, string argument, string? value)
    {
        await using var host = await CreateApplicationAsync();
        using var client = host.Application.GetTestClient();
        var arguments = new Dictionary<string, string>();
        if (value is not null) arguments[argument] = value;
        using var response = await client.SendAsync(McpRequest(81, "prompts/get", new { name, arguments }));
        using var payload = await ReadMcpPayloadAsync(response);
        payload.RootElement.GetProperty("id").GetInt32().Should().Be(81);
        var error = payload.RootElement.GetProperty("error");
        error.GetProperty("code").GetInt32().Should().Be(-32602);
        error.GetProperty("message").GetString().Should().Contain(argument).And.Contain("string");
        error.GetRawText().Should().NotContain("bad\u0001name").And.NotContain("StackTrace");
        using var valid = await client.SendAsync(McpRequest(82, "prompts/get", new
        {
            name,
            arguments = new Dictionary<string, string> { [argument] = argument == "client" ? "Καλημέρα-客户端" : "9007199254740993" }
        }));
        using var validPayload = await ReadMcpPayloadAsync(valid);
        validPayload.RootElement.GetProperty("result").GetProperty("messages").GetArrayLength().Should().BeGreaterThan(0);
    }

    [Fact]
    public async Task All_prompts_retrieve_valid_arguments_and_preserve_unicode_and_large_identity()
    {
        await using var host = await CreateApplicationAsync();
        using var client = host.Application.GetTestClient();
        foreach (var name in NetRatelMcpCatalog.Prompts)
        {
            var arguments = name switch
            {
                "inspect_client" => new Dictionary<string, string> { ["client"] = "Καλημέρα-客户端", ["futureArgument"] = "ignored" },
                "diagnose_job_run" => new Dictionary<string, string> { ["jobRunId"] = "9007199254740993" },
                _ => new Dictionary<string, string>()
            };
            using var response = await client.SendAsync(McpRequest(83, "prompts/get", new { name, arguments }));
            using var payload = await ReadMcpPayloadAsync(response);
            var text = payload.RootElement.GetProperty("result").GetProperty("messages")[0].GetProperty("content").GetProperty("text").GetString();
            if (name == "inspect_client") text.Should().Contain("Καλημέρα-客户端").And.Contain("netratel_search/tenants").And.Contain("netratel_search/clients");
            if (name == "diagnose_job_run") text.Should().Contain("9007199254740993");
        }
    }

    [Fact]
    public async Task Authenticated_read_tool_remains_available_without_the_development_operation_scope()
    {
        await using var host = await CreateApplicationAsync();
        var client = host.Application.GetTestClient();

        using var response = await client.SendAsync(McpRequest(7, "tools/call", new
        {
            name = "netratel_capabilities",
            arguments = new { operation = "get" }
        }));

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        using var payload = await ReadMcpPayloadAsync(response);
        var result = payload.RootElement.GetProperty("result");
        (!result.TryGetProperty("isError", out var isError) || !isError.GetBoolean()).Should().BeTrue();
    }

    [Fact]
    public async Task Closed_tool_envelopes_reject_invalid_input_before_local_execution_exchange_or_business_dispatch()
    {
        var exchange = new ContractLocalExchange();
        var business = new ContractBusinessApi();
        await using var host = await CreateApplicationAsync(localCredentialMode: true,
            localCredentialApiHandler: exchange, businessApi: business, operatorSurfaceEnabled: true);
        var client = host.Application.GetTestClient();
        var cases = new (string Tool, object Arguments, string Field)[]
        {
            ("netratel_auth", new { operation = "status", unexpected = "synthetic-secret-never-echo" }, "unexpected"),
            ("netratel_access", new { operation = "target", request = new { tenantId = 17, agentId = ContractAgentId, unexpected = true } }, "request"),
            ("netratel_commands", new { operation = "preview_execute", request = new { tenantId = 17, agentId = ContractAgentId, shell = "bash", command = "true", workingDirectory = "/tmp", unexpected = true } }, "request"),
            ("netratel_auth", new { operation = "status", confirm = false }, "confirm"),
            ("netratel_auth", new { operation = "unknown" }, "operation"),
            ("netratel_auth", new { }, "operation")
        };
        foreach (var entry in cases)
        {
            using var request = ContractCall(entry.Tool, entry.Arguments);
            using var response = await client.SendAsync(request);
            using var payload = await ReadMcpPayloadAsync(response);
            var result = payload.RootElement.GetProperty("result");
            (result.TryGetProperty("isError", out var inputError) && inputError.GetBoolean()).Should().BeTrue("closed tool envelopes reject invalid arguments before delegation");
            var structured = result.GetProperty("structuredContent");
            structured.GetProperty("error").GetProperty("code").GetString().Should().Be("validation_error");
            structured.GetProperty("failure").GetProperty("layer").GetString().Should().Be("input");
            structured.GetProperty("data").GetProperty("fieldPaths").GetRawText().Should().Contain(entry.Field);
            structured.GetRawText().Should().NotContain("synthetic-secret-never-echo");
        }
        exchange.Executions.Should().BeEmpty("invalid contracts must not request operation authorization");
        business.Calls.Should().BeEmpty("invalid contracts must not dispatch a backend read or mutation");

        using var control = await client.SendAsync(ContractCall("netratel_auth", new { operation = "status" }));
        using var controlPayload = await ReadMcpPayloadAsync(control);
        controlPayload.RootElement.GetProperty("result").GetProperty("structuredContent").GetProperty("success").GetBoolean().Should().BeTrue();
        exchange.Executions.Should().ContainSingle();
        business.Calls.Should().ContainSingle();
    }

    [Fact]
    public async Task Local_http_identifier_alternatives_preserve_target_and_exact_long_references()
    {
        var grants = new AdmissionGrants(NetRatelPermissions.ClientManagement, NetRatelPermissions.JobManagement);
        await using var api = await AdmissionApiAsync(grants);
        var exchange = new ContractLocalExchange(api.GetTestServer().CreateHandler());
        var business = new ContractBusinessApi { DenyAccess = true };
        await using var host = await CreateApplicationAsync(localCredentialMode: true,
            localCredentialApiHandler: exchange, businessApi: business, operatorSurfaceEnabled: true);
        var client = host.Application.GetTestClient();
        foreach (object tenantId in new object[] { 17, "17" })
        {
            using var response = await client.SendAsync(ContractCall("netratel_access", new { operation = "target", request = new { tenantId, agentId = ContractAgentId } }));
            using var payload = await ReadMcpPayloadAsync(response);
            payload.RootElement.GetProperty("result").TryGetProperty("structuredContent", out var admission).Should().BeTrue("both published tenant-ID representations must reach a structured admission result");
            admission.GetProperty("failure").GetProperty("code").GetString().Should().Be("tenant_not_authorized");
        }
        exchange.Executions.Should().HaveCount(2).And.OnlyContain(proof => proof.TenantId == 17 && proof.AgentId == ContractAgentId);
        business.Calls.Select(call => call.Path).Distinct().Should().ContainSingle("both representations address exactly the same target");

        foreach (object invalid in new object[] { "2147483648", 2147483648L, 0, -1, 1.5, JsonSerializer.Deserialize<JsonElement>("1.0000000000000000001"), JsonSerializer.Deserialize<JsonElement>("1.0000000000000000000000000000000000000001"), true, "17x", " 17", "17\n", new { value = 17 } })
        {
            using var response = await client.SendAsync(ContractCall("netratel_access", new { operation = "target", request = new { tenantId = invalid, agentId = ContractAgentId } }));
            using var payload = await ReadMcpPayloadAsync(response);
            payload.RootElement.GetProperty("result").GetProperty("structuredContent").GetProperty("error").GetProperty("code").GetString().Should().Be("validation_error");
        }
        exchange.Executions.Should().HaveCount(2);
        business.Calls.Should().HaveCount(2);

        business.DenyAccess = false;
        using var exact = await client.SendAsync(ContractCall("netratel_job_runs", new { operation = "get", request = new { tenantId = 17, agentId = ContractAgentId, jobRunId = "9007199254740993" } }));
        using var exactPayload = await ReadMcpPayloadAsync(exact);
        exactPayload.RootElement.GetProperty("result").GetProperty("structuredContent").GetProperty("data").GetProperty("id").GetString().Should().Be("9007199254740993");
        exchange.Executions.Last().ObjectReference.Should().Be("9007199254740993");
        business.Calls.Last().Path.Should().EndWith("/9007199254740993");
        foreach (object invalidId in new object[] { "9223372036854775808", "999999999999999999999999999999", JsonSerializer.Deserialize<JsonElement>("99999999999999999999999999999999999999999999999999"), 1.5 })
        {
            using var invalidLong = await client.SendAsync(ContractCall("netratel_job_runs", new { operation = "get", request = new { tenantId = 17, agentId = ContractAgentId, jobRunId = invalidId } }));
            using var invalidPayload = await ReadMcpPayloadAsync(invalidLong);
            invalidPayload.RootElement.GetProperty("result").GetProperty("structuredContent").GetProperty("error").GetProperty("code").GetString().Should().Be("validation_error");
        }
        exchange.Executions.Should().HaveCount(3);
        business.Calls.Should().HaveCount(3);
    }

    [Fact]
    public async Task Local_http_search_empty_values_match_omission_and_valid_maps_false_and_zero_survive()
    {
        var exchange = new ContractLocalExchange();
        var business = new ContractBusinessApi();
        await using var host = await CreateApplicationAsync(localCredentialMode: true,
            localCredentialApiHandler: exchange, businessApi: business, operatorSurfaceEnabled: true);
        var client = host.Application.GetTestClient();
        foreach (var q in new[] { null, "", " \t " })
        {
            var search = new JsonObject { ["limit"] = 10, ["offset"] = 0 };
            if (q is not null) search["q"] = q;
            using var response = await client.SendAsync(ContractCall("netratel_search", new { operation = "tenants", request = search }));
            using var payload = await ReadMcpPayloadAsync(response);
            payload.RootElement.GetProperty("result").GetProperty("structuredContent").GetProperty("success").GetBoolean().Should().BeTrue();
        }
        business.Calls.Should().HaveCount(3).And.OnlyContain(call => call.Path == "/api/v2/mcp/operator/search/tenants?offset=0&limit=10");
        using var unicode = await client.SendAsync(ContractCall("netratel_search", new { operation = "tenants", request = new { q = "東京 café", offset = 0, limit = 10 } }));
        using var unicodePayload = await ReadMcpPayloadAsync(unicode);
        unicodePayload.RootElement.GetProperty("result").GetProperty("structuredContent").GetProperty("success").GetBoolean().Should().BeTrue();
        business.Calls.Last().Path.Should().Contain("q=%E6%9D%B1%E4%BA%AC%20caf%C3%A9").And.Contain("offset=0");

        foreach (object invalidSearch in new object[] { new { offset = -1 }, new { limit = 101 }, new { q = true } })
        {
            using var rejected = await client.SendAsync(ContractCall("netratel_search", new { operation = "tenants", request = invalidSearch }));
            using var rejectedPayload = await ReadMcpPayloadAsync(rejected);
            rejectedPayload.RootElement.GetProperty("result").GetProperty("structuredContent").GetProperty("error").GetProperty("code").GetString().Should().Be("validation_error");
        }
        exchange.Executions.Should().HaveCount(4);
        business.Calls.Should().HaveCount(4);

        using var preview = await client.SendAsync(ContractCall("netratel_scripts", new { operation = "run", confirm = false,
            request = new { tenantId = 17, agentId = ContractAgentId, scriptId = "9007199254740993", version = "1", contentHash = new string('A', 64), parameters = new Dictionary<string, string> { ["custom_input"] = "東京 café", ["empty_input"] = "" } } }));
        using var previewPayload = await ReadMcpPayloadAsync(preview);
        previewPayload.RootElement.GetProperty("result").GetProperty("structuredContent").GetProperty("success").GetBoolean().Should().BeTrue();
        business.Calls.Last().Path.Should().EndWith("/scripts/9007199254740993/runs/preview");
        business.Calls.Last().Body!["parameters"]!["custom_input"]!.GetValue<string>().Should().Be("東京 café");
        business.Calls.Last().Body!["parameters"]!["empty_input"]!.GetValue<string>().Should().BeEmpty();
        using var falseValue = await client.SendAsync(ContractCall("netratel_tenants", new { operation = "delete", confirm = false,
            request = new { tenantId = 17, expectedVersion = "1", cascade = false } }));
        using var falsePayload = await ReadMcpPayloadAsync(falseValue);
        falsePayload.RootElement.GetProperty("result").GetProperty("structuredContent").GetProperty("success").GetBoolean().Should().BeTrue();
        business.Calls.Last().Path.Should().EndWith("/preview/delete");
        business.Calls.Last().Body!["cascade"]!.GetValue<bool>().Should().BeFalse();
        foreach (object cursor in new object[] { 0, "0" })
        {
            using var cursorResponse = await client.SendAsync(ContractCall("netratel_scripts", new { operation = "list",
                request = new { tenantId = 17, agentId = ContractAgentId, afterId = cursor, limit = 1 } }));
            using var cursorPayload = await ReadMcpPayloadAsync(cursorResponse);
            cursorPayload.RootElement.GetProperty("result").GetProperty("structuredContent").GetProperty("success").GetBoolean().Should().BeTrue();
            business.Calls.Last().Path.Should().Be($"/api/v2/mcp/operator/agents/17/{ContractAgentId:D}/scripts?afterId=0&limit=1");
            exchange.Executions.Last().TenantId.Should().Be(17);
            exchange.Executions.Last().AgentId.Should().Be(ContractAgentId);
        }
        exchange.Executions.Should().HaveCount(8);
        business.Calls.Should().HaveCount(8);
    }

    private static readonly Guid ContractAgentId = Guid.Parse("11111111-1111-4111-8111-111111111111");

    private static HttpRequestMessage ContractCall(string tool, object arguments)
    {
        var request = McpRequest(33, "tools/call", new { name = tool, arguments });
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", "nrt_ic_synthetic-contract-fixture");
        return request;
    }

    private sealed class ContractLocalExchange(HttpMessageHandler? upstream = null) : HttpMessageHandler
    {
        private readonly McpOperatorDelegationTokenService tokens = new(LocalCredentialDelegationOptions());
        private readonly HttpMessageInvoker? forward = upstream is null ? null : new HttpMessageInvoker(upstream, disposeHandler: false);
        public List<McpOperatorDelegation> Executions { get; } = [];
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("/authenticate", StringComparison.Ordinal))
                return forward is not null ? forward.SendAsync(request, cancellationToken) : Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(new { ownerPrincipalId = "fixture-owner", credentialId = "fixture-credential" }) });
            tokens.TryValidate(request.Headers.GetValues("X-NetRatel-Mcp-Pairing").Single(), out var proof).Should().BeTrue();
            Executions.Add(proof!);
            if (forward is not null) return forward.SendAsync(request, cancellationToken);
            var assertion = tokens.Create(new McpOperatorDelegationIdentity("fixture-owner", null, null, [], ["Operator"], ["netratel.mcp.read"]),
                new McpOperatorDelegationRequest(proof!.Tool, proof.Operation, proof.RequestId, proof.Resource, proof.Instance, proof.TenantId, proof.AgentId));
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(new { assertion }) });
        }
    }

    private sealed class ContractBusinessApi : INetRatelMcpApiClient
    {
        public bool DenyAccess { get; set; }
        public List<(string Path, JsonNode? Body)> Calls { get; } = [];
        public Task<JsonNode?> GetAsync(string path, CancellationToken cancellationToken = default) => SendAsync(HttpMethod.Get, path, null, cancellationToken);
        public Task<JsonNode?> SendAsync(HttpMethod method, string path, JsonNode? body = null, CancellationToken cancellationToken = default)
        {
            Calls.Add((path, body?.DeepClone()));
            if (DenyAccess) throw new NetRatelMcpApiException("upstream_forbidden", "Synthetic tenant denial", 403, false, "tenant_not_authorized");
            return Task.FromResult<JsonNode?>(new JsonObject { ["id"] = path.Split('/').Last() });
        }
    }

    [Fact]
    public async Task Http_mcp_outbound_client_uses_its_explicit_budget_without_the_default_resilience_handler()
    {
        await using var host = await CreateApplicationAsync();
        var factory = host.Application.Services.GetRequiredService<IHttpClientFactory>();
        var handlers = HandlerTypeNames(host.Application.Services.GetRequiredService<IHttpMessageHandlerFactory>()
            .CreateHandler(NetRatelMcpOutboundClient.ApiHttpClientName));

        factory.CreateClient(NetRatelMcpOutboundClient.ApiHttpClientName).Timeout.Should().Be(TimeSpan.FromSeconds(60));
        handlers.Should().NotContain(name => name.Contains("ResilienceHandler", StringComparison.Ordinal));
    }

    private static IReadOnlyList<string> HandlerTypeNames(HttpMessageHandler root)
    {
        var names = new List<string>();
        for (var current = root; current is not null; current = (current as DelegatingHandler)?.InnerHandler)
        {
            names.Add(current.GetType().Name);
        }

        return names;
    }

    [Fact]
    public async Task Mcp_route_rejects_an_unapproved_browser_origin_before_authentication()
    {
        await using var host = await CreateApplicationAsync();
        var client = host.Application.GetTestClient();
        using var request = new HttpRequestMessage(HttpMethod.Post, "/mcp");
        request.Headers.Add("Origin", "https://unapproved.example");

        var response = await client.SendAsync(request);

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public void Configuration_rejects_an_audience_other_than_the_public_mcp_resource()
    {
        var options = ValidOptions(audience: "https://different.dev.example/mcp");

        var action = () => NetRatelMcpHttpOptionsValidator.ThrowIfInvalid(options);

        action.Should().Throw<OptionsValidationException>()
            .WithMessage("*Audience must equal PublicResourceUri*");
    }

    [Fact]
    public void Configuration_allows_an_http_authority_only_for_an_explicit_disposable_metadata_override()
    {
        var options = ValidOptions();
        options.Authority = "http://oidc.compose.test/default";
        options.RequireHttpsMetadata = false;

        var action = () => NetRatelMcpHttpOptionsValidator.ThrowIfInvalid(options);

        action.Should().NotThrow();
    }

    [Fact]
    public void Production_host_rejects_the_disposable_http_metadata_override()
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = Environments.Production });
        builder.WebHost.UseTestServer();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["NetRatel:Mcp:Http:Instance"] = "dev",
            ["NetRatel:Mcp:Http:DevApiBaseUrl"] = "https://api.dev.example",
            ["NetRatel:Mcp:Http:PublicResourceUri"] = "https://mcp.dev.example/mcp",
            ["NetRatel:Mcp:Http:Authority"] = "http://oidc.compose.test/default",
            ["NetRatel:Mcp:Http:RequireHttpsMetadata"] = "false",
            ["NetRatel:Mcp:Http:Audience"] = "https://mcp.dev.example/mcp",
            ["NetRatel:Mcp:Http:RequiredScopes:0"] = "mcp:read",
            ["NetRatel:Mcp:Http:RequiredGroups:0"] = "netratel-operators"
        });

        var action = () => NetRatelMcpHttpApplication.ConfigureServices(builder);

        action.Should().Throw<InvalidOperationException>()
            .WithMessage("*RequireHttpsMetadata=false is allowed only in the Development environment*");
    }

    [Fact]
    public void Configuration_rejects_a_request_body_limit_above_the_safe_ceiling()
    {
        var options = ValidOptions(1_048_577);

        var action = () => NetRatelMcpHttpOptionsValidator.ThrowIfInvalid(options);

        action.Should().Throw<OptionsValidationException>()
            .WithMessage("*MaxRequestBodyBytes must be between 1024 and 1048576 bytes*");
    }

    [Fact]
    public void Configuration_rejects_an_invalid_development_write_scope()
    {
        var options = ValidOptions();
        options.DevelopmentWriteScope = "not a scope";

        var action = () => NetRatelMcpHttpOptionsValidator.ThrowIfInvalid(options);

        action.Should().Throw<OptionsValidationException>()
            .WithMessage("*DevelopmentWriteScope must be a non-empty OAuth scope token*");
    }

    [Fact]
    public void Configuration_rejects_an_invalid_catalogued_observe_scope()
    {
        var options = ValidOptions();
        options.ObserveScope = "not a scope";

        var action = () => NetRatelMcpHttpOptionsValidator.ThrowIfInvalid(options);

        action.Should().Throw<OptionsValidationException>()
            .WithMessage("*ObserveScope must be a non-empty OAuth scope token*");
    }

    [Fact]
    public void Configuration_binds_the_explicit_deployment_environment_variables_over_the_section_values()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["NetRatel:Mcp:Http:Instance"] = "prod",
                ["NetRatel:Mcp:Http:ConfigurationPath"] = "/section/agent.json",
                ["NetRatel:Mcp:Http:DevApiBaseUrl"] = "https://section-dev.example",
                ["NetRatel:Mcp:Http:ProdApiBaseUrl"] = "https://section-prod.example",
                ["NetRatel:Mcp:Http:PublicResourceUri"] = "https://mcp.dev.example/mcp",
                ["NetRatel:Mcp:Http:Authority"] = "https://auth.dev.example",
                ["NetRatel:Mcp:Http:Audience"] = "https://mcp.dev.example/mcp",
                ["NetRatel:Mcp:Http:RequiredScopes:0"] = "mcp:read",
                ["NetRatel:Mcp:Http:RequiredGroups:0"] = "netratel-operators"
            })
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                [NetRatelMcpHttpOptions.InstanceEnvironmentVariable] = "dev",
                [NetRatelMcpHttpOptions.ConfigurationPathEnvironmentVariable] = "/run/netratel-mcp/agent.json",
                [NetRatelMcpHttpOptions.DevApiBaseUrlEnvironmentVariable] = "https://netratel-dev-api.example",
                [NetRatelMcpHttpOptions.ProdApiBaseUrlEnvironmentVariable] = "https://netratel-prod-api.example"
            })
            .Build();

        var options = NetRatelMcpHttpOptions.FromConfiguration(configuration);

        options.Instance.Should().Be("dev");
        options.ConfigurationPath.Should().Be("/run/netratel-mcp/agent.json");
        options.DevApiBaseUrl.Should().Be("https://netratel-dev-api.example");
        options.ProdApiBaseUrl.Should().Be("https://netratel-prod-api.example");
        options.PublicResourceUri.Should().Be("https://mcp.dev.example/mcp");
        options.RequiredScopes.Should().ContainSingle().Which.Should().Be("mcp:read");
        options.RequiredGroups.Should().ContainSingle().Which.Should().Be("netratel-operators");
    }

    [Fact]
    public void Configuration_prefers_canonical_section_keys_to_aliases_in_the_same_provider()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["NetRatel:Mcp:Http:Instance"] = "prod",
                ["NetRatel:Mcp:Http:ConfigurationPath"] = "/canonical/agent.json",
                ["NetRatel:Mcp:Http:DevApiBaseUrl"] = "https://canonical-dev.example",
                ["NetRatel:Mcp:Http:ProdApiBaseUrl"] = "https://canonical-prod.example",
                [NetRatelMcpHttpOptions.InstanceEnvironmentVariable] = "dev",
                [NetRatelMcpHttpOptions.ConfigurationPathEnvironmentVariable] = "/alias/agent.json",
                [NetRatelMcpHttpOptions.DevApiBaseUrlEnvironmentVariable] = "https://alias-dev.example",
                [NetRatelMcpHttpOptions.ProdApiBaseUrlEnvironmentVariable] = "https://alias-prod.example"
            }).Build();

        var options = NetRatelMcpHttpOptions.FromConfiguration(configuration);

        options.Instance.Should().Be("prod");
        options.ConfigurationPath.Should().Be("/canonical/agent.json");
        options.DevApiBaseUrl.Should().Be("https://canonical-dev.example");
        options.ProdApiBaseUrl.Should().Be("https://canonical-prod.example");
    }

    [Fact]
    public void Configuration_requires_only_the_selected_environment_allowlist_entry()
    {
        var options = ValidOptions();
        options.ProdApiBaseUrl = string.Empty;

        var action = () => NetRatelMcpHttpOptionsValidator.ThrowIfInvalid(options);

        action.Should().NotThrow();
    }

    [Fact]
    public void Production_host_rejects_disabled_delegation_before_it_registers_operator_routes()
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = Environments.Production });
        builder.WebHost.UseTestServer();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["NetRatel:Mcp:Http:Instance"] = "prod",
            ["NetRatel:Mcp:Http:ProdApiBaseUrl"] = "https://api.prod.example",
            ["NetRatel:Mcp:Http:PublicResourceUri"] = "https://mcp.prod.example/mcp",
            ["NetRatel:Mcp:Http:Authority"] = "https://auth.prod.example",
            ["NetRatel:Mcp:Http:Audience"] = "https://mcp.prod.example/mcp",
            ["NetRatel:Mcp:Http:RequiredScopes:0"] = "mcp:read",
            ["NetRatel:Mcp:Http:RequiredGroups:0"] = "netratel-operators"
        });

        var action = () => NetRatelMcpHttpApplication.ConfigureServices(builder);

        action.Should().Throw<InvalidOperationException>()
            .WithMessage("*Production MCP host requires NetRatel:Mcp:Delegation:Enabled=true*");
    }

    [Fact]
    public void Development_host_rejects_operator_surface_without_signed_delegation()
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = Environments.Development });
        builder.WebHost.UseTestServer();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["NetRatel:Mcp:Http:Instance"] = "dev",
            ["NetRatel:Mcp:Http:OperatorSurfaceEnabled"] = "true",
            ["NetRatel:Mcp:Http:DevApiBaseUrl"] = "https://api.dev.example",
            ["NetRatel:Mcp:Http:PublicResourceUri"] = "https://mcp.dev.example/mcp",
            ["NetRatel:Mcp:Http:Authority"] = "https://auth.dev.example",
            ["NetRatel:Mcp:Http:Audience"] = "https://mcp.dev.example/mcp",
            ["NetRatel:Mcp:Http:RequiredScopes:0"] = "mcp:read",
            ["NetRatel:Mcp:Http:RequiredGroups:0"] = "netratel-operators"
        });

        var action = () => NetRatelMcpHttpApplication.ConfigureServices(builder);

        action.Should().Throw<InvalidOperationException>()
            .WithMessage("*publishes V2 operator routes requires the same setting*");
    }

    [Fact]
    public async Task Host_starts_when_only_the_selected_environment_allowlist_entry_is_configured()
    {
        await using var host = await CreateApplicationAsync(includeProdApiBaseUrl: false);

        var health = await host.Application.GetTestClient().GetAsync("/health/live");

        health.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task Host_starts_when_the_flat_deployment_variables_select_the_dev_target()
    {
        await using var host = await CreateApplicationAsync(includeProdApiBaseUrl: false, useDeploymentVariables: true);

        var health = await host.Application.GetTestClient().GetAsync("/health/live");

        health.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task Authorization_requires_every_configured_scope_and_group()
    {
        var requirement = new RequiredMcpClaimsRequirement(
            new HashSet<string>(["mcp:read", "mcp:operate"], StringComparer.Ordinal),
            new HashSet<string>(["netratel-operators"], StringComparer.Ordinal));
        var allowed = new ClaimsPrincipal(new ClaimsIdentity(
        [
            new Claim("scope", "mcp:read mcp:operate"),
            new Claim("groups", "netratel-operators")
        ], "test"));
        var denied = new ClaimsPrincipal(new ClaimsIdentity(
        [
            new Claim("scope", "mcp:read"),
            new Claim("groups", "netratel-operators")
        ], "test"));

        var allowedContext = new AuthorizationHandlerContext([requirement], allowed, null);
        var deniedContext = new AuthorizationHandlerContext([requirement], denied, null);
        var handler = new RequiredMcpClaimsHandler();

        await handler.HandleAsync(allowedContext);
        await handler.HandleAsync(deniedContext);

        allowedContext.HasSucceeded.Should().BeTrue();
        deniedContext.HasSucceeded.Should().BeFalse();
    }

    [Fact]
    public void Development_operation_scope_authorization_leaves_reads_unchanged_and_fails_closed_for_mutations()
    {
        var developmentAuthorization = new McpOperationScopeAuthorization(
            HostContext("dev"),
            ValidOptions());
        var readCaller = Principal("mcp:read");
        var operatorCaller = Principal($"mcp:read {NetRatelMcpHttpOptions.DefaultDevelopmentWriteScope}");

        developmentAuthorization.Evaluate(readCaller, "netratel_health", Arguments("get")).Allowed.Should().BeTrue();
        developmentAuthorization.Evaluate(readCaller, "netratel_scripts", Arguments("create_marker"))
            .Should().Be(new McpOperationScopeDecision(false, "missing_development_write_scope"));
        developmentAuthorization.Evaluate(operatorCaller, "netratel_scripts", Arguments("create_marker")).Allowed.Should().BeTrue();
        developmentAuthorization.Evaluate(operatorCaller, "netratel_scripts", Arguments("run")).Allowed.Should().BeTrue();
        developmentAuthorization.Evaluate(readCaller, "netratel_marker_jobs", Arguments("run"))
            .Should().Be(new McpOperationScopeDecision(false, "missing_development_write_scope"));
        developmentAuthorization.Evaluate(operatorCaller, "netratel_marker_jobs", Arguments("run")).Allowed.Should().BeTrue();
        developmentAuthorization.Evaluate(readCaller, "netratel_onboarding", Arguments("collateral"))
            .Should().Be(new McpOperationScopeDecision(false, "missing_development_onboarding_scope"));
        developmentAuthorization.Evaluate(operatorCaller, "netratel_onboarding", Arguments("create_enrollment"))
            .Should().Be(new McpOperationScopeDecision(false, "missing_development_onboarding_scope"));
        developmentAuthorization.Evaluate(Principal($"mcp:read {NetRatelMcpHttpOptions.DefaultDevelopmentOnboardingScope}"), "netratel_onboarding", Arguments("create_enrollment")).Allowed.Should().BeTrue();
        developmentAuthorization.Evaluate(operatorCaller, "netratel_notifications", Arguments("mark_read"))
            .Should().Be(new McpOperationScopeDecision(false, "operation_not_available_over_http"));
        developmentAuthorization.Evaluate(readCaller, "netratel_policy", Arguments("preview_create"))
            .Should().Be(new McpOperationScopeDecision(false, "missing_operation_scope"));
        developmentAuthorization.Evaluate(Principal(NetRatelMcpHttpOptions.DefaultAdminScope), "netratel_policy", Arguments("preview_create"))
            .Should().Be(McpOperationScopeDecision.Permit);
        developmentAuthorization.Evaluate(Principal(NetRatelMcpHttpOptions.DefaultAdminScope), "netratel_policy", Arguments("confirm_disable"))
            .Should().Be(McpOperationScopeDecision.Permit);
    }

    [Fact]
    public void Development_operation_scope_authorization_denies_non_read_operations_outside_development()
    {
        var productionAuthorization = new McpOperationScopeAuthorization(
            HostContext("prod"),
            ValidOptions(instance: "prod"));
        var operatorCaller = Principal($"mcp:read {NetRatelMcpHttpOptions.DefaultDevelopmentWriteScope}");

        productionAuthorization.Evaluate(operatorCaller, "netratel_scripts", Arguments("create_marker"))
            .Should().Be(new McpOperationScopeDecision(false, "non_read_operations_are_development_only"));
    }

    [Fact]
    public void Production_operation_scope_authorization_requires_the_catalogued_exact_scope()
    {
        var options = ValidOptions(instance: "prod");
        options.ObserveScope = "mcp:custom-observe";
        var authorization = new McpOperationScopeAuthorization(HostContext("prod"), options);

        authorization.Evaluate(Principal("mcp:read"), "netratel_clients", Arguments("presence"))
            .Should().Be(new McpOperationScopeDecision(false, "missing_operation_scope"));
        authorization.Evaluate(Principal(NetRatelMcpHttpOptions.DefaultObserveScope), "netratel_clients", Arguments("presence"))
            .Should().Be(new McpOperationScopeDecision(false, "missing_operation_scope"));
        authorization.Evaluate(Principal("mcp:custom-observe"), "netratel_clients", Arguments("presence"))
            .Should().Be(McpOperationScopeDecision.Permit);
        authorization.Evaluate(Principal("mcp:custom-observe"), "netratel_terminal", Arguments("availability"))
            .Should().Be(McpOperationScopeDecision.Permit);
        authorization.Evaluate(Principal(NetRatelMcpHttpOptions.DefaultAdminScope), "netratel_clients", Arguments("preview_disable"))
            .Should().Be(McpOperationScopeDecision.Permit);
        authorization.Evaluate(Principal(NetRatelMcpHttpOptions.DefaultAdminScope), "netratel_clients", Arguments("enable"))
            .Should().Be(McpOperationScopeDecision.Permit);
        authorization.Evaluate(Principal(NetRatelMcpHttpOptions.DefaultExecuteScope), "netratel_clients", Arguments("software_update"))
            .Should().Be(McpOperationScopeDecision.Permit);
    }

    [Fact]
    public void Development_operator_surface_exposes_v2_operations_and_requires_exact_catalogued_scopes()
    {
        var options = ValidOptions();
        options.OperatorSurfaceEnabled = true;
        var authorization = new McpOperationScopeAuthorization(HostContext("dev", operatorSurfaceEnabled: true), options);

        authorization.Evaluate(Principal(NetRatelMcpHttpOptions.DefaultObserveScope), "netratel_commands", Arguments("availability"))
            .Should().Be(McpOperationScopeDecision.Permit);
        authorization.Evaluate(Principal(NetRatelMcpHttpOptions.DefaultDevelopmentWriteScope), "netratel_commands", Arguments("availability"))
            .Should().Be(new McpOperationScopeDecision(false, "missing_operation_scope"));
        authorization.Evaluate(Principal(NetRatelMcpHttpOptions.DefaultExecuteScope), "netratel_commands", Arguments("execute"))
            .Should().Be(McpOperationScopeDecision.Permit);
        authorization.Evaluate(Principal(NetRatelMcpHttpOptions.DefaultObserveScope), "netratel_events", Arguments("list"))
            .Should().Be(McpOperationScopeDecision.Permit);
        authorization.Evaluate(Principal(NetRatelMcpHttpOptions.DefaultAdminScope), "netratel_events", Arguments("disable"))
            .Should().Be(McpOperationScopeDecision.Permit);

        new McpOperationScopeAuthorization(HostContext("dev"), ValidOptions())
            .Evaluate(Principal(NetRatelMcpHttpOptions.DefaultObserveScope), "netratel_commands", Arguments("availability"))
            .Should().Be(new McpOperationScopeDecision(false, "operation_not_available_in_environment"));
    }

    [Theory]
    [InlineData("netratel_files", "collect")]
    [InlineData("netratel_files", "status")]
    [InlineData("netratel_marker_jobs", "create")]
    [InlineData("netratel_terminal", "fixture")]
    [InlineData("netratel_scripts", "create_marker")]
    [InlineData("netratel_client_logs", "resync")]
    public void Development_v2_http_rejects_compatibility_operations_even_when_called_directly(string tool, string operation)
    {
        var options = ValidOptions();
        options.OperatorSurfaceEnabled = true;
        var authorization = new McpOperationScopeAuthorization(HostContext("dev", operatorSurfaceEnabled: true), options);
        authorization.Evaluate(Principal(NetRatelMcpHttpOptions.DefaultAdminScope), tool, Arguments(operation))
            .Should().Be(new McpOperationScopeDecision(false, "operation_not_available_over_http"));
    }

    [Fact]
    public void Production_operation_scope_authorization_admits_policy_file_reads_and_requires_write_scope_for_file_write_workflows()
    {
        var authorization = new McpOperationScopeAuthorization(HostContext("prod"), ValidOptions(instance: "prod"));

        authorization.Evaluate(
                Principal(NetRatelMcpHttpOptions.DefaultFilesScope),
                "netratel_files",
                Arguments("read"))
            .Should().Be(McpOperationScopeDecision.Permit);
        authorization.Evaluate(
                Principal(NetRatelMcpHttpOptions.DefaultFilesScope),
                "netratel_files",
                Arguments("status"))
            .Should().Be(new McpOperationScopeDecision(false, "operation_not_available_in_environment"));
        authorization.Evaluate(
                Principal(NetRatelMcpHttpOptions.DefaultFilesScope),
                "netratel_files",
                Arguments("preview_write_text"))
            .Should().Be(new McpOperationScopeDecision(false, "missing_operation_scope"));
        authorization.Evaluate(
                Principal(NetRatelMcpHttpOptions.DefaultDevelopmentWriteScope),
                "netratel_files",
                Arguments("preview_write_text"))
            .Should().Be(McpOperationScopeDecision.Permit);
        authorization.Evaluate(
                Principal(NetRatelMcpHttpOptions.DefaultDevelopmentWriteScope),
                "netratel_files",
                Arguments("confirm_write_text"))
            .Should().Be(McpOperationScopeDecision.Permit);
        authorization.Evaluate(
                Principal(NetRatelMcpHttpOptions.DefaultFilesScope),
                "netratel_files",
                Arguments("preview_upload"))
            .Should().Be(new McpOperationScopeDecision(false, "missing_operation_scope"));
        authorization.Evaluate(
                Principal(NetRatelMcpHttpOptions.DefaultDevelopmentWriteScope),
                "netratel_files",
                Arguments("confirm_upload"))
            .Should().Be(McpOperationScopeDecision.Permit);
    }

    [Fact]
    public void Production_operation_scope_authorization_requires_catalogued_scopes_for_observability_reads_and_confirmed_resync()
    {
        var authorization = new McpOperationScopeAuthorization(HostContext("prod"), ValidOptions(instance: "prod"));

        authorization.Evaluate(Principal("mcp:read"), "netratel_client_logs", Arguments("history"))
            .Should().Be(new McpOperationScopeDecision(false, "missing_operation_scope"));
        authorization.Evaluate(Principal(NetRatelMcpHttpOptions.DefaultObserveScope), "netratel_client_logs", Arguments("history"))
            .Should().Be(McpOperationScopeDecision.Permit);
        authorization.Evaluate(Principal(NetRatelMcpHttpOptions.DefaultObserveScope), "netratel_client_logs", Arguments("search"))
            .Should().Be(McpOperationScopeDecision.Permit);
        authorization.Evaluate(Principal(NetRatelMcpHttpOptions.DefaultObserveScope), "netratel_client_telemetry", Arguments("snapshot"))
            .Should().Be(McpOperationScopeDecision.Permit);
        authorization.Evaluate(Principal(NetRatelMcpHttpOptions.DefaultObserveScope), "netratel_client_logs", Arguments("preview_resync"))
            .Should().Be(McpOperationScopeDecision.Permit);
        authorization.Evaluate(Principal(NetRatelMcpHttpOptions.DefaultObserveScope), "netratel_client_logs", Arguments("confirm_resync"))
            .Should().Be(new McpOperationScopeDecision(false, "missing_operation_scope"));
        authorization.Evaluate(Principal(NetRatelMcpHttpOptions.DefaultDevelopmentWriteScope), "netratel_client_logs", Arguments("confirm_resync"))
            .Should().Be(McpOperationScopeDecision.Permit);
        authorization.Evaluate(Principal(NetRatelMcpHttpOptions.DefaultDevelopmentWriteScope), "netratel_client_logs", Arguments("resync"))
            .Should().Be(new McpOperationScopeDecision(false, "non_read_operations_are_development_only"));
    }

    [Fact]
    public void Every_http_mutation_available_in_development_follows_its_catalogued_scope()
    {
        var options = ValidOptions();
        var authorization = new McpOperationScopeAuthorization(HostContext("dev"), options);
        var operatorHost = HostContext("dev", operatorSurfaceEnabled: true);
        var operatorAuthorization = new McpOperationScopeAuthorization(operatorHost, options);
        var callerWithoutTheScope = Principal("mcp:read");
        var mutations = NetRatelMcpCatalog.Tools
            .Where(tool => tool.AvailableOverHttp)
            .SelectMany(tool => tool.Operations
                .Where(operation => operation.Safety != NetRatelMcpOperationSafety.Read &&
                    operation.IsAvailableOverHttpIn("dev"))
                .Select(operation => (ToolName: tool.Name, OperationName: operation.Name)))
            .ToArray();

        mutations.Should().NotBeEmpty();
        McpOperationAccessCatalog.ElevatedOperations
            .Select(entry => (entry.ToolName, entry.OperationName))
            .Should().OnlyHaveUniqueItems();
        foreach (var mutation in mutations)
        {
            var access = McpOperationAccessCatalog.Find(mutation.ToolName, mutation.OperationName);
            access.Should().NotBeNull();
            var expected = access!.RequiredScope == McpOperationAccessScope.Admin
                ? McpOperationScopeDecision.Denied("missing_operation_scope")
                : access.DevelopmentCompatibilityScope switch
            {
                McpDevelopmentCompatibilityScope.HostRequirement => McpOperationScopeDecision.Permit,
                McpDevelopmentCompatibilityScope.DevelopmentOnboarding => McpOperationScopeDecision.Denied("missing_development_onboarding_scope"),
                McpDevelopmentCompatibilityScope.DevelopmentWrite => McpOperationScopeDecision.Denied("missing_development_write_scope"),
                _ => throw new InvalidOperationException("Unclassified development scope.")
            };
            authorization.Evaluate(callerWithoutTheScope, mutation.ToolName, Arguments(mutation.OperationName))
                .Should().Be(expected, $"{mutation.ToolName}/{mutation.OperationName} retains its catalogued development compatibility scope");
            var descriptor = NetRatelMcpCatalog.FindOperation(mutation.ToolName, mutation.OperationName)!;
            if (NetRatelMcpCatalog.IsAvailableOverHttpIn(descriptor, operatorHost))
            {
                operatorAuthorization.Evaluate(Principal("unrelated:scope"), mutation.ToolName, Arguments(mutation.OperationName))
                    .Should().Be(McpOperationScopeDecision.Denied("missing_operation_scope"));
                operatorAuthorization.Evaluate(Principal(options.RequiredScopeFor(access.RequiredScope)), mutation.ToolName, Arguments(mutation.OperationName))
                    .Should().Be(McpOperationScopeDecision.Permit);
            }
            else
            {
                operatorAuthorization.Evaluate(Principal(options.RequiredScopeFor(access.RequiredScope)), mutation.ToolName, Arguments(mutation.OperationName))
                    .Should().Be(McpOperationScopeDecision.Denied("operation_not_available_over_http"),
                        "a matching scope must not reopen a legacy-only mutation on the operator surface");
            }
        }
    }

    [Fact]
    public void Every_catalogued_operation_has_exactly_one_scope_and_minimum_role_classification()
    {
        var cataloguedOperations = NetRatelMcpCatalog.Tools
            .SelectMany(tool => tool.Operations.Select(operation => (ToolName: tool.Name, OperationName: operation.Name)))
            .OrderBy(entry => entry.ToolName, StringComparer.Ordinal)
            .ThenBy(entry => entry.OperationName, StringComparer.Ordinal)
            .ToArray();

        McpOperationAccessCatalog.Operations
            .Select(entry => (entry.ToolName, entry.OperationName))
            .Should().OnlyHaveUniqueItems();
        foreach (var operation in cataloguedOperations)
        {
            var access = McpOperationAccessCatalog.Find(operation.ToolName, operation.OperationName);
            access.Should().NotBeNull($"{operation.ToolName}/{operation.OperationName} is published by the MCP catalog");
            access!.MinimumRole.Should().BeOneOf(McpOperationMinimumRole.Operator, McpOperationMinimumRole.Administrator);
        }

        McpOperationAccessCatalog.Find("netratel_clients", "presence")!.DevelopmentCompatibilityScope
            .Should().Be(McpDevelopmentCompatibilityScope.HostRequirement);
        McpOperationAccessCatalog.Find("netratel_scripts", "run")!.DevelopmentCompatibilityScope
            .Should().Be(McpDevelopmentCompatibilityScope.DevelopmentWrite);
        McpOperationAccessCatalog.Find("netratel_onboarding", "create_enrollment")!.DevelopmentCompatibilityScope
            .Should().Be(McpDevelopmentCompatibilityScope.DevelopmentOnboarding);
    }

    [Fact]
    public void Every_catalogued_operation_has_one_explicit_target_model()
    {
        McpOperationTargetCatalog.Operations
            .Select(entry => (entry.ToolName, entry.OperationName))
            .Should().OnlyHaveUniqueItems();

        foreach (var access in McpOperationAccessCatalog.Operations)
        {
            McpOperationTargetCatalog.Find(access.ToolName, access.OperationName)
                .Should().NotBeNull($"{access.ToolName}/{access.OperationName} is published by the MCP catalog");
        }

        McpOperationTargetCatalog.Find("netratel_tenants", "list")!.Model
            .Should().Be(McpOperationTargetModel.NoBusinessTarget);
        McpOperationTargetCatalog.Find("netratel_onboarding", "create_enrollment")!.Model
            .Should().Be(McpOperationTargetModel.Tenant);
        McpOperationTargetCatalog.Find("netratel_job_runs", "get")!.Model
            .Should().Be(McpOperationTargetModel.ObjectDerived);
        var jobRun = McpOperationTargetCatalog.Find("netratel_job_runs", "get")!;
        jobRun.ObjectReferencePropertyName.Should().Be("jobRunId");
        jobRun.ObjectReferenceKind.Should().Be(McpOperationObjectReferenceKind.JobRun);
        jobRun.RequiresObjectReference.Should().BeTrue();
        McpOperationTargetCatalog.Find("netratel_job_runs", "list")!.RequiresObjectReference.Should().BeFalse();
        McpOperationTargetCatalog.Find("netratel_policy", "confirm_disable")!.Model
            .Should().Be(McpOperationTargetModel.PolicySelector);
        McpOperationTargetCatalog.Find("netratel_policy", "confirm_disable")!.ObjectReferenceKind.Should().BeNull();
        McpOperationTargetCatalog.Find("netratel_clients", "get")!.Model
            .Should().Be(McpOperationTargetModel.Agent);
    }

    [Fact]
    public void Capabilities_publish_the_closed_target_model_for_every_advertised_operation()
    {
        var payload = JsonSerializer.SerializeToElement(NetRatelMcpCatalogTools.CatalogSchema(HostContext("prod")));
        var advertised = payload.GetProperty("tools").EnumerateArray()
            .SelectMany(tool => tool.GetProperty("operations").EnumerateArray().Select(operation => new
            {
                Tool = tool.GetProperty("Name").GetString(),
                Operation = operation.GetProperty("Name").GetString(),
                TargetModel = operation.GetProperty("targetModel").GetString()
            }))
            .ToArray();

        advertised.Should().NotBeEmpty();
        foreach (var entry in advertised)
        {
            entry.Tool.Should().NotBeNullOrWhiteSpace();
            entry.Operation.Should().NotBeNullOrWhiteSpace();
            McpOperationTargetCatalog.Find(entry.Tool!, entry.Operation!)!.Model.ToString()
                .Should().Be(entry.TargetModel);
        }
    }

    [Fact]
    public async Task Target_binding_fails_closed_when_the_isolated_file_does_not_match_the_selected_environment_allowlist()
    {
        var configurationPath = await WriteIsolatedConfigurationAsync("https://wrong-api.example");
        try
        {
            var action = () => NetRatelMcpHttpTargetBinding.Resolve(ValidOptions(configurationPath: configurationPath));

            action.Should().Throw<AgentClientValidationException>()
                .WithMessage("*must match the dev API allowlist entry*");
        }
        finally
        {
            File.Delete(configurationPath);
        }
    }

    [Theory]
    [InlineData("dev", "https://api.dev.example")]
    [InlineData("prod", "https://api.prod.example")]
    public async Task Target_binding_selects_only_the_allowlist_entry_for_its_instance(string instance, string apiBaseUrl)
    {
        var configurationPath = await WriteIsolatedConfigurationAsync(apiBaseUrl);
        try
        {
            var binding = NetRatelMcpHttpTargetBinding.Resolve(ValidOptions(configurationPath: configurationPath, instance: instance));

            binding.Target.Instance.Should().Be(instance);
            binding.Target.ApiBaseUri.Should().Be(new Uri($"{apiBaseUrl}/"));
        }
        finally
        {
            File.Delete(configurationPath);
        }
    }

    internal static async Task<TestApplication> CreateApplicationAsync(
        bool includeProdApiBaseUrl = true,
        bool useDeploymentVariables = false,
        bool localCredentialMode = false,
        HttpMessageHandler? localCredentialApiHandler = null,
        INetRatelMcpApiClient? businessApi = null,
        bool operatorSurfaceEnabled = false,
        string? publicResourceUri = null,
        Action<IServiceCollection>? configureServices = null,
        bool production = false)
    {
        var configurationPath = await WriteIsolatedConfigurationAsync(production ? "https://api.prod.example" : "https://api.dev.example");
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            EnvironmentName = production ? Environments.Production : Environments.Development
        });
        builder.WebHost.UseTestServer();
        var values = new Dictionary<string, string?>
        {
            ["NetRatel:Mcp:Http:PublicResourceUri"] = publicResourceUri ?? "https://mcp.dev.example/mcp",
            ["NetRatel:Mcp:Http:AllowedOrigins:0"] = "https://operator.example"
        };
        if (localCredentialMode || production)
        {
            values["NetRatel:Mcp:Delegation:Enabled"] = "true";
            values["NetRatel:Mcp:Delegation:Issuer"] = "netratel-mcp-dev";
            values["NetRatel:Mcp:Delegation:Audience"] = "netratel-api-dev";
            values["NetRatel:Mcp:Delegation:ServicePrincipal"] = "netratel-mcp-http-dev";
            values["NetRatel:Mcp:Delegation:KeyId"] = "test-2026-09";
            values["NetRatel:Mcp:Delegation:SharedKeyBase64"] = Convert.ToBase64String(Encoding.UTF8.GetBytes("delegation-test-key-must-be-at-least-32-bytes"));
        }
        if (localCredentialMode)
            values["NetRatel:Mcp:Http:LocalCredentialMode"] = "true";
        else
        {
            values["NetRatel:Mcp:Http:Authority"] = "https://auth.dev.example";
            values["NetRatel:Mcp:Http:Audience"] = "https://mcp.dev.example/mcp";
            values["NetRatel:Mcp:Http:RequiredScopes:0"] = "mcp:read";
            values["NetRatel:Mcp:Http:RequiredGroups:0"] = "netratel-operators";
        }
        if (useDeploymentVariables)
        {
            values[NetRatelMcpHttpOptions.InstanceEnvironmentVariable] = "dev";
            values[NetRatelMcpHttpOptions.ConfigurationPathEnvironmentVariable] = configurationPath;
            values[NetRatelMcpHttpOptions.DevApiBaseUrlEnvironmentVariable] = "https://api.dev.example";
            if (includeProdApiBaseUrl)
                values[NetRatelMcpHttpOptions.ProdApiBaseUrlEnvironmentVariable] = "https://api.prod.example";
        }
        else
        {
            values["NetRatel:Mcp:Http:Instance"] = production ? "prod" : "dev";
            values["NetRatel:Mcp:Http:ConfigurationPath"] = configurationPath;
            values["NetRatel:Mcp:Http:DevApiBaseUrl"] = "https://api.dev.example";
            if (includeProdApiBaseUrl)
                values["NetRatel:Mcp:Http:ProdApiBaseUrl"] = "https://api.prod.example";
        }

        if (!production || operatorSurfaceEnabled)
            values["NetRatel:Mcp:Http:OperatorSurfaceEnabled"] = operatorSurfaceEnabled.ToString();
        builder.Configuration.AddInMemoryCollection(values);
        try
        {
            NetRatelMcpHttpApplication.ConfigureServices(builder);
            if (businessApi is not null)
                builder.Services.AddSingleton(businessApi);
            if (localCredentialApiHandler is not null)
            {
                builder.Services.AddHttpClient(McpLocalCredentialAuthenticationHandler.ApiHttpClientName)
                    .ConfigurePrimaryHttpMessageHandler(() => localCredentialApiHandler);
            }
            builder.Services.PostConfigure<JwtBearerOptions>(NetRatelMcpHttpApplication.JwtScheme, options =>
            {
                options.ConfigurationManager = null;
                options.TokenValidationParameters.IssuerSigningKey = TestSigningKey;
                options.TokenValidationParameters.ValidateIssuerSigningKey = true;
            });
            configureServices?.Invoke(builder.Services);
            var app = builder.Build();
            NetRatelMcpHttpApplication.ConfigurePipeline(app);
            await app.StartAsync();
            return new TestApplication(app, configurationPath);
        }
        catch
        {
            File.Delete(configurationPath);
            throw;
        }

    }

    private static NetRatelMcpHttpOptions ValidOptions(long maxRequestBodyBytes = 1_048_576, string configurationPath = "", string audience = "https://mcp.dev.example/mcp", string instance = "dev") => new()
    {
        Instance = instance,
        ConfigurationPath = configurationPath,
        DevApiBaseUrl = "https://api.dev.example",
        ProdApiBaseUrl = "https://api.prod.example",
        PublicResourceUri = "https://mcp.dev.example/mcp",
        Authority = "https://auth.dev.example",
        Audience = audience,
        RequiredScopes = ["mcp:read"],
        RequiredGroups = ["netratel-operators"],
        MaxRequestBodyBytes = maxRequestBodyBytes
    };

    private static NetRatelMcpHostContext HostContext(string instance, bool? operatorSurfaceEnabled = null)
        => new(
            new NetRatelMcpTarget(
                instance,
                new Uri("https://api.dev.example/"),
                new Uri("https://mcp.dev.example/mcp"),
                NetRatelMcpCatalog.Revision),
            NetRatelMcpTransport.StreamableHttp,
            "NetRatel.Mcp.Http.Tests",
            operatorSurfaceEnabled);

    private static ClaimsPrincipal Principal(string scopes)
        => new(new ClaimsIdentity([new Claim("scope", scopes)], "test"));

    private static IDictionary<string, JsonElement> Arguments(string operation)
        => new Dictionary<string, JsonElement>(StringComparer.Ordinal)
        {
            ["operation"] = JsonSerializer.SerializeToElement(operation)
        };

    private static async Task<string> WriteIsolatedConfigurationAsync(string apiBaseUrl)
    {
        var path = Path.Combine(Path.GetTempPath(), $"netratel-mcp-http-{Guid.NewGuid():N}.json");
        var configuration = new AgentClientConfiguration(
            apiBaseUrl,
            "https://auth.dev.example/connect/token",
            "test-client",
            "test-agent",
            "test-password-not-for-output",
            "mcp:read");
        await File.WriteAllTextAsync(path, JsonSerializer.Serialize(configuration, AgentClientConfiguration.JsonOptions));
        return path;
    }

    private static async Task<WebApplication> CreateLocalCredentialFailureApplicationAsync(HttpMessageHandler credentialHandler)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = Environments.Development });
        builder.WebHost.UseTestServer();
        var options = ValidOptions();
        var tokens = new McpOperatorDelegationTokenService(DelegationOptions());
        builder.Services.AddSingleton(tokens);
        builder.Services.AddSingleton(HostContext("dev"));
        builder.Services.AddSingleton(options);
        builder.Services.AddSingleton<McpLocalCredentialPairingService>();
        builder.Services.AddHttpClient(McpLocalCredentialAuthenticationHandler.ApiHttpClientName, client => client.BaseAddress = new Uri("https://api.test/"))
            .ConfigurePrimaryHttpMessageHandler(() => credentialHandler);
        builder.Services.AddAuthentication(McpLocalCredentialAuthenticationHandler.SchemeName)
            .AddScheme<AuthenticationSchemeOptions, McpLocalCredentialAuthenticationHandler>(McpLocalCredentialAuthenticationHandler.SchemeName, _ => { });
        builder.Services.AddAuthorization(options => options.AddPolicy("local-credential", policy =>
        {
            policy.AddAuthenticationSchemes(McpLocalCredentialAuthenticationHandler.SchemeName);
            policy.RequireAuthenticatedUser();
        }));
        var app = builder.Build();
        app.Use((context, next) => McpLocalCredentialExchangeFailureResponses.InvokeAsync(context, next));
        app.UseAuthentication();
        app.UseAuthorization();
        app.MapGet("/protected", () => Results.Ok()).RequireAuthorization("local-credential");
        await app.StartAsync();
        return app;
    }

    private async Task<PersistedLocalCredentialApiApplication> CreatePersistedLocalCredentialApiAsync(
        McpOperatorDelegationTokenService tokens,
        TimeProvider? clock = null)
    {
        var connectionString = await postgres.CreateDatabaseAsync();
        return await CreatePersistedLocalCredentialApiAsync(tokens, options => options.UseNpgsql(connectionString), clock: clock);
    }

    private static async Task<PersistedLocalCredentialApiApplication> CreatePersistedLocalCredentialApiAsync(
        McpOperatorDelegationTokenService tokens,
        Action<DbContextOptionsBuilder> configureDatabase,
        IAsyncDisposable? databaseResource = null,
        TimeProvider? clock = null)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = Environments.Development });
        builder.WebHost.UseTestServer();
        builder.Services.AddDbContext<NetRatelIdentityDbContext>(configureDatabase);
        builder.Services.AddSingleton(clock ?? TimeProvider.System);
        builder.Services.AddScoped<IntegrationCredentialService>();
        builder.Services.AddScoped<IIntegrationCredentialService>(services => services.GetRequiredService<IntegrationCredentialService>());
        builder.Services.AddScoped<IIntegrationCredentialCurrentVerifier>(services => services.GetRequiredService<IntegrationCredentialService>());
        builder.Services.AddScoped<IEffectiveAccessService, EffectiveAccessService>();
        builder.Services.AddSingleton(tokens);
        builder.Services.AddSingleton(LocalCredentialDelegationOptions());
        builder.Services.AddAuthentication(IntegrationCredentialAuthenticationHandler.SchemeName)
            .AddScheme<AuthenticationSchemeOptions, IntegrationCredentialAuthenticationHandler>(
                IntegrationCredentialAuthenticationHandler.SchemeName, _ => { });
        builder.Services.AddAuthorization(options => options.AddPolicy("McpLocalDelegationExchange", policy =>
        {
            policy.AddAuthenticationSchemes(IntegrationCredentialAuthenticationHandler.SchemeName);
            policy.RequireAuthenticatedUser();
            policy.RequireAssertion(context => context.User.HasClaim("integration_credential_purpose", "http_mcp"));
        }));
        var application = builder.Build();
        application.UseAuthentication();
        application.UseMiddleware<McpOperatorDelegationMiddleware>();
        application.UseAuthorization();
        application.MapMcpLocalDelegationEndpoints();
        application.MapGet("/api/test/delegated-execution", (HttpContext context) =>
            context.TryGetMcpOperatorDelegation(out _) ? Results.Ok() : Results.Unauthorized());
        await application.StartAsync();

        try
        {
            await using var scope = application.Services.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<NetRatelIdentityDbContext>();
            await db.Database.EnsureCreatedAsync();
            const string ownerPrincipalId = "local-owner";
            db.Users.Add(new LocalUser
            {
                Id = "persisted-local-owner",
                UserName = ownerPrincipalId,
                NormalizedUserName = ownerPrincipalId.ToUpperInvariant(),
                PrincipalId = ownerPrincipalId,
                IsEnabled = true,
                IsInstanceAdministrator = true
            });
            await db.SaveChangesAsync();
            var credential = await scope.ServiceProvider.GetRequiredService<IIntegrationCredentialService>().CreateAsync(
                ownerPrincipalId,
                new IntegrationCredentialCreateRequest(
                    "persisted-local-mcp",
                    IntegrationCredentialPurpose.HttpMcp,
                    (clock ?? TimeProvider.System).GetUtcNow().AddHours(1),
                    [],
                    "https://mcp.dev.example/mcp",
                    [NetRatelPermissions.McpDiscoveryRead]));
            return new PersistedLocalCredentialApiApplication(application, databaseResource, credential, ownerPrincipalId);
        }
        catch
        {
            await application.DisposeAsync();
            throw;
        }
    }

    private static async Task<HttpResponseMessage> SendLocalCredentialRequestAsync(WebApplication app)
    {
        var client = app.GetTestClient();
        using var request = new HttpRequestMessage(HttpMethod.Get, "/protected");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", "nrt_ic_test_credential");
        return await client.SendAsync(request);
    }

    internal static HttpRequestMessage McpRequest(int id, string method, object parameters)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/mcp")
        {
            Content = JsonContent.Create(new { jsonrpc = "2.0", id, method, @params = parameters })
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", CreateTestToken());
        request.Headers.Accept.ParseAdd("application/json, text/event-stream");
        return request;
    }

    internal static async Task<JsonDocument> ReadMcpPayloadAsync(HttpResponseMessage response)
    {
        var payload = await response.Content.ReadAsStringAsync();
        var data = payload.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .SingleOrDefault(line => line.StartsWith("data: ", StringComparison.Ordinal));
        return JsonDocument.Parse(data is null ? payload : data[6..]);
    }

    internal static string CreateTestToken(params Claim[] extraClaims) =>
        CreateExpiringTestToken(DateTime.UtcNow.AddMinutes(5), extraClaims);

    internal static string CreateExpiringTestToken(DateTime expiresAtUtc, params Claim[] extraClaims)
    {
        var token = new JwtSecurityToken(
            issuer: "https://auth.dev.example",
            audience: "https://mcp.dev.example/mcp",
            claims:
            [
                new Claim("scope", "mcp:read"),
                new Claim("groups", "netratel-operators"),
                .. extraClaims
            ],
            notBefore: DateTime.UtcNow.AddMinutes(-1),
            expires: expiresAtUtc,
            signingCredentials: new SigningCredentials(TestSigningKey, SecurityAlgorithms.HmacSha256));
        return new JwtSecurityTokenHandler().WriteToken(token);
    }

    private static McpOperatorDelegationOptions DelegationOptions() => new()
    {
        Enabled = true,
        Issuer = "netratel-mcp-dev",
        Audience = "netratel-api-dev",
        ServicePrincipal = "netratel-mcp-http-dev",
        KeyId = "dev-2026-08",
        SharedKeyBase64 = Convert.ToBase64String(Encoding.UTF8.GetBytes("delegation-test-key-must-be-at-least-32-bytes"))
    };

    internal static McpOperatorDelegationOptions LocalCredentialDelegationOptions() => new()
    {
        Enabled = true,
        Issuer = "netratel-mcp-dev",
        Audience = "netratel-api-dev",
        ServicePrincipal = "netratel-mcp-http-dev",
        KeyId = "test-2026-09",
        SharedKeyBase64 = Convert.ToBase64String(Encoding.UTF8.GetBytes("delegation-test-key-must-be-at-least-32-bytes"))
    };

    private sealed class LocalExchangeAuthenticationHandler(
        IOptionsMonitor<AuthenticationSchemeOptions> options,
        ILoggerFactory logger,
        UrlEncoder encoder)
        : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
    {
        protected override Task<AuthenticateResult> HandleAuthenticateAsync() => Task.FromResult(AuthenticateResult.Success(
            new AuthenticationTicket(new ClaimsPrincipal(new ClaimsIdentity(
            [
                new Claim("netratel_principal_id", "local-owner"),
                new Claim(IntegrationCredentialAuthenticationHandler.CredentialIdClaimType, "credential-id"),
                new Claim("integration_credential_resource", "https://mcp.dev.example/mcp"),
                new Claim("integration_credential_purpose", "http_mcp")
            ], Scheme.Name)), Scheme.Name)));
    }

    private sealed class AllowingEffectiveAccessService : IEffectiveAccessService
    {
        public Task<bool> AuthorizeAsync(ClaimsPrincipal principal, string permission, int? tenantId, CancellationToken cancellationToken = default) => Task.FromResult(
            principal.HasClaim("netratel_principal_id", "local-owner") &&
            ((permission == NetRatelPermissions.TelemetryRead && tenantId == 42) ||
             (permission == NetRatelPermissions.McpDiscoveryRead && tenantId is null) ||
             (permission == NetRatelPermissions.TenantAdministration && tenantId is null or 42)));

        public Task<EffectiveAccessSnapshot> GetSnapshotAsync(ClaimsPrincipal principal, int? tenantId, CancellationToken cancellationToken = default) =>
            Task.FromResult(new EffectiveAccessSnapshot("local-owner", false, false,
                new HashSet<string>([NetRatelPermissions.TelemetryRead, NetRatelPermissions.McpDiscoveryRead, NetRatelPermissions.TenantAdministration], StringComparer.Ordinal)));

        public Task ReconcileBuiltInRolesAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    private sealed class RejectingObjectTargetResolver : IMcpOperationObjectTargetResolver
    {
        public Task<bool> MatchesDelegationAsync(McpOperatorDelegation delegation, CancellationToken cancellationToken) => Task.FromResult(false);
    }

    private sealed class StaticHttpMessageHandler(HttpResponseMessage response) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(response);
    }

    private static NetRatelMcpOutboundClient DelegatedOutboundClient(
        IHttpClientFactory clients, NetRatelMcpHostContext host, IMcpOperatorDelegationContext context)
        => new(clients, NetRatelMcpOutboundOptions.CreateApiM2M(host.Target, new Uri("https://api.dev.example/token"),
            "gateway-service", "synthetic-service-secret", "mcp:read"), new NetRatelMcpAccessTokenCache(), context);

    private sealed class DelegationHttpClientFactory(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send)
        : HttpMessageHandler, IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(this, disposeHandler: false) { BaseAddress = new Uri("https://api.dev.example/") };

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => send(request, cancellationToken);
    }

    private sealed class ThrowingHttpMessageHandler(Exception exception) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromException<HttpResponseMessage>(exception);
    }

    private sealed record LocalCredentialFailureResponse(string Code);

    private sealed class PersistedLocalCredentialApiApplication(
        WebApplication application,
        IAsyncDisposable? databaseResource,
        IntegrationCredentialSecret credential,
        string ownerPrincipalId) : IAsyncDisposable
    {
        public WebApplication Application { get; } = application;
        public IntegrationCredentialSecret Credential { get; } = credential;

        public async Task RevokeCredentialAsync()
        {
            await using var scope = Application.Services.CreateAsyncScope();
            var revoked = await scope.ServiceProvider.GetRequiredService<IIntegrationCredentialService>().RevokeAsync(
                ownerPrincipalId, Credential.CredentialId, ownerPrincipalId);
            revoked.Should().BeTrue();
        }

        public async Task<IntegrationCredentialSecret> CreateCredentialAsync(string principalId, string permission)
        {
            await using var scope = Application.Services.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<NetRatelIdentityDbContext>();
            db.Users.Add(new LocalUser
            {
                Id = $"persisted-{principalId}",
                UserName = principalId,
                NormalizedUserName = principalId.ToUpperInvariant(),
                PrincipalId = principalId,
                IsEnabled = true,
                IsInstanceAdministrator = true
            });
            await db.SaveChangesAsync();
            return await scope.ServiceProvider.GetRequiredService<IIntegrationCredentialService>().CreateAsync(
                principalId,
                new IntegrationCredentialCreateRequest(
                    $"persisted-{principalId}",
                    IntegrationCredentialPurpose.HttpMcp,
                    Application.Services.GetRequiredService<TimeProvider>().GetUtcNow().AddHours(1),
                    [],
                    "https://mcp.dev.example/mcp",
                    [permission]));
        }

        public async Task<HttpResponseMessage> ExchangeAsync(string secret, string pairing)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, McpLocalDelegationEndpoints.ExchangePath);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", secret);
            request.Headers.Add(McpLocalDelegationEndpoints.PairingHeaderName, pairing);
            return await Application.GetTestClient().SendAsync(request);
        }

        public async ValueTask DisposeAsync()
        {
            await Application.DisposeAsync();
            if (databaseResource is not null)
                await databaseResource.DisposeAsync();
        }
    }

    internal sealed class TestApplication(WebApplication application, string configurationPath) : IAsyncDisposable
    {
        public WebApplication Application { get; } = application;

        public async ValueTask DisposeAsync()
        {
            await Application.DisposeAsync();
            File.Delete(configurationPath);
        }
    }

}
