using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Json;
using AwesomeAssertions;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using NetRatel.AgentClient;
using NetRatel.Mcp.Http;
using NetRatel.Shared.Operations;
using Xunit;

namespace NetRatel.Tests.Mcp;

public sealed partial class NetRatelMcpHttpTests
{
    [Fact]
    public async Task Production_tools_call_forwards_an_exact_confirmed_job_start_with_signed_external_authority()
    {
        const long jobId = 9007199254740993;
        const string subject = "synthetic-external-job-operator";
        const string planToken = "synthetic-reviewed-plan-token-000000000";
        const string idempotencyKey = "synthetic-reviewed-idempotency-key-000000000";
        var agentId = Guid.NewGuid();
        var inputs = new Dictionary<string, string> { ["Label"] = "synthetic-review" };
        var token = CreateTestToken(new Claim("sub", subject), new Claim("roles", "AutomationOperator"),
            new Claim("scope", NetRatelMcpHttpOptions.DefaultExecuteScope));
        var tokens = new McpOperatorDelegationTokenService(LocalCredentialDelegationOptions());
        var forwarded = new List<McpOperatorDelegation>();

        await using var mcp = await CreateApplicationAsync(production: true, configureServices: services =>
        {
            services.AddHttpClient(NetRatelMcpOutboundClient.TokenHttpClientName)
                .ConfigurePrimaryHttpMessageHandler(() => new DelegationHttpClientFactory((_, _) =>
                    Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = JsonContent.Create(new { access_token = "synthetic-gateway-service-token", expires_in = 300 })
                    })));
            services.AddHttpClient(NetRatelMcpOutboundClient.ApiHttpClientName)
                .ConfigurePrimaryHttpMessageHandler(() => new DelegationHttpClientFactory(async (request, ct) =>
                {
                    request.Headers.Authorization!.Parameter.Should().Be("synthetic-gateway-service-token");
                    var assertion = request.Headers.GetValues(McpOperatorDelegationOptions.HeaderName).Single();
                    tokens.TryValidate(assertion, out var delegation).Should().BeTrue();
                    forwarded.Add(delegation!);
                    request.RequestUri!.Host.Should().Be("api.prod.example");
                    using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
                    body.RootElement.GetProperty("inputs").GetProperty("Label").GetString().Should().Be(inputs["Label"]);
                    return request.RequestUri.AbsolutePath switch
                    {
                        var path when path == $"/api/v2/mcp/operator/agents/42/{agentId:D}/jobs/{jobId}/runs/preview" =>
                            new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(new { planToken, idempotencyKey }) },
                        var path when path == $"/api/v2/mcp/operator/agents/42/{agentId:D}/jobs/{jobId}/runs/confirm" =>
                            new HttpResponseMessage(HttpStatusCode.Accepted) { Content = JsonContent.Create(new { jobRunId = "901" }) },
                        _ => throw new InvalidOperationException("Unexpected fixture route.")
                    };
                }));
        });
        using var client = mcp.Application.GetTestClient();

        async Task<JsonElement> StartAsync(bool confirm, object request)
        {
            using var message = McpRequest(confirm ? 2 : 1, "tools/call", new
            {
                name = "netratel_job_runs",
                arguments = new { operation = "start", confirm, request }
            });
            message.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            using var response = await client.SendAsync(message, TestContext.Current.CancellationToken);
            response.StatusCode.Should().Be(HttpStatusCode.OK);
            using var payload = await ReadMcpPayloadAsync(response);
            payload.RootElement.TryGetProperty("error", out _).Should().BeFalse(payload.RootElement.GetRawText());
            var result = payload.RootElement.GetProperty("result").GetProperty("structuredContent");
            result.GetProperty("success").GetBoolean().Should().BeTrue(result.GetRawText());
            return result.GetProperty("data").Clone();
        }

        var preview = await StartAsync(false, new { tenantId = 42, agentId, jobId = jobId.ToString(), inputs });
        var receipt = await StartAsync(true, new
        {
            tenantId = 42, agentId, jobId = jobId.ToString(), inputs,
            planToken = preview.GetProperty("planToken").GetString(), idempotencyKey = preview.GetProperty("idempotencyKey").GetString()
        });
        receipt.GetProperty("jobRunId").GetString().Should().Be("901");
        forwarded.Should().HaveCount(2);
        forwarded[0].ReplayBinding.Should().BeNull();
        forwarded[1].ReplayBinding.Should().Be(new McpOperatorReplayBinding(
            McpOperatorReplayBinding.Hash(planToken), McpOperatorReplayBinding.Hash(idempotencyKey),
            McpOperatorJobConfirmationPayload.RunStartRequestHash(jobId, inputs, null)));
        foreach (var proof in forwarded)
        {
            proof.Identity.Subject.Should().Be(subject);
            proof.Identity.ExternalIssuer.Should().Be("https://auth.dev.example");
            proof.Identity.Groups.Should().Contain("netratel-operators");
            proof.Tool.Should().Be("netratel_job_runs");
            proof.Operation.Should().Be("start");
            proof.Instance.Should().Be("prod");
            proof.TenantId.Should().Be(42);
            proof.AgentId.Should().Be(agentId);
            proof.ObjectReference.Should().Be(jobId.ToString());
            proof.ObjectTargetResolutionEnabled.Should().BeTrue();
        }

        using var unboundMessage = McpRequest(3, "tools/call", new
        {
            name = "netratel_job_runs",
            arguments = new { operation = "start", request = new { tenantId = 42, agentId, jobId = jobId.ToString(), inputs } }
        });
        unboundMessage.Headers.Authorization = new AuthenticationHeaderValue("Bearer",
            CreateTestToken(new Claim("scope", NetRatelMcpHttpOptions.DefaultExecuteScope)));
        using var unboundResponse = await client.SendAsync(unboundMessage, TestContext.Current.CancellationToken);
        using var unboundPayload = await ReadMcpPayloadAsync(unboundResponse);
        var error = unboundPayload.RootElement.GetProperty("result").GetProperty("structuredContent");
        error.GetProperty("failure").GetProperty("code").GetString().Should().Be("delegated_identity_invalid");
        error.GetProperty("failure").GetProperty("retryable").GetBoolean().Should().BeFalse();
        error.GetProperty("correlationId").GetString().Should().NotBeNullOrWhiteSpace();
        error.GetRawText().Should().NotContain("stable delegated identity");
        forwarded.Should().HaveCount(2);
    }
}
