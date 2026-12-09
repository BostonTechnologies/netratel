using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text.Json;
using AwesomeAssertions;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.IdentityModel.Tokens;
using NetRatel.AgentClient;
using NetRatel.API.Endpoints.Client;
using NetRatel.API.Gateway;
using NetRatel.API.Middleware;
using NetRatel.API.Services.Jobs;
using NetRatel.Application.Jobs;
using NetRatel.Application.Operations;
using NetRatel.Application.Presence;
using NetRatel.Infrastructure.Identity;
using NetRatel.Infrastructure.Persistence;
using NetRatel.Mcp.Http;
using NetRatel.Shared.Contracts.Jobs;
using NetRatel.Shared.Contracts.Tasks;
using NetRatel.Shared.Operations;
using NetRatel.Tests.Mcp;
using Xunit;

namespace NetRatel.Tests.API;

public sealed partial class JobAggregatePostgresTests
{
    [Theory]
    [InlineData(null)]
    [InlineData(7)]
    public async Task Production_HTTP_OIDC_job_start_preserves_review_replay_and_quota_with_a_simulated_gateway(int? sourceTenant)
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        budget.CancelAfter(TimeSpan.FromSeconds(90));
        var ct = budget.Token;
        const string issuer = "https://auth.dev.example";
        const string subject = "synthetic-external-job-operator";
        const string gatewayAudience = "synthetic-api-gateway";
        var gatewayKey = new SymmetricSecurityKey(RandomNumberGenerator.GetBytes(32));
        var gatewayBearer = new JwtSecurityTokenHandler().WriteToken(new JwtSecurityToken(issuer, gatewayAudience,
            [new Claim("client_id", "synthetic-mcp-relay")], expires: DateTime.UtcNow.AddMinutes(4),
            signingCredentials: new SigningCredentials(gatewayKey, SecurityAlgorithms.HmacSha256)));
        var delegation = NetRatelMcpHttpTests.LocalCredentialDelegationOptions();
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = Environments.Production });
        builder.WebHost.UseTestServer();
        builder.Services.AddSingleton(delegation);
        builder.Services.AddSingleton<McpOperatorDelegationTokenService>();
        builder.Services.AddSingleton(new McpOperatorLocalAgentOptions());
        builder.Services.AddSingleton<IClientPresenceRouter, ReviewedReadiness>();
        builder.Services.AddSingleton<IAgentCommandAuthorityDispatcher, ReviewedReadiness>();
        builder.Services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme).AddJwtBearer(options =>
        {
            options.TokenValidationParameters = new()
            {
                IssuerSigningKey = gatewayKey, ValidIssuer = issuer, ValidAudience = gatewayAudience,
                ValidateIssuerSigningKey = true, ValidateLifetime = true
            };
        });
        builder.Services.AddAuthorization(options => options.AddPolicy("M2MOnly", policy =>
            policy.RequireAuthenticatedUser().RequireClaim("client_id", "synthetic-mcp-relay")));

        await using var h = await AggregateHarness.CreateAsync(await postgres.CreateDatabaseAsync(ct), 1, ct, reviewedMcp: true, api: builder);
        await SeedReviewedMcpAsync(h, ct, sourceTenant);
        await using (var scope = h.Services.CreateAsyncScope())
        {
            var identity = scope.ServiceProvider.GetRequiredService<NetRatelIdentityDbContext>();
            identity.ApplicationPrincipals.Add(new() { Id = McpOwner, ExternalIssuer = issuer, ExternalSubject = subject });
            await identity.SaveChangesAsync(ct);

            var db = scope.ServiceProvider.GetRequiredService<OrchestratorDbContext>();
            db.McpOperatorJobs.Remove(await db.McpOperatorJobs.SingleAsync(ct));
            db.McpOperatorScripts.Remove(await db.McpOperatorScripts.SingleAsync(ct));
            var policy = await db.McpOperatorPolicies.SingleAsync(item =>
                item.Environment == McpOperatorEnvironment.Production && item.AgentId == h.AgentIds[0], ct);
            policy.Name = "Synthetic OIDC operator policy";
            policy.PrincipalSelectorKind = McpOperatorPrincipalSelectorKind.OAuthSubject;
            policy.PrincipalSelectorValue = subject;
            policy.TargetSelectorKind = McpOperatorTargetSelectorKind.Tenant;
            policy.AgentId = null;
            policy.ConstraintsJson = JsonSerializer.Serialize(new McpOperatorConstraints(MaxJobTargetCount: 1, MaxTaskTargetCount: 1, MaxFanOut: 1)
                { MaxConcurrentJobTargets = 1 }, McpOperatorJsonContext.Default.McpOperatorConstraints);
            (await db.Jobs.SingleAsync(ct)).TargetJson = JsonSerializer.Serialize(JobTargetDefinition.FromLegacy(h.AgentIds[0]));
            foreach (var step in await db.JobSteps.ToArrayAsync(ct)) step.PayloadJson = null;
            await db.SaveChangesAsync(ct);
            var current = await db.McpOperatorPolicies.AsNoTracking().SingleAsync(item => item.Id == policy.Id, ct);
            current.PrincipalSelectorValue.Should().Be(subject);
            current.Environment.Should().Be(McpOperatorEnvironment.Production);
            current.TenantId.Should().Be(7);
        }

        var api = h.Application!;
        api.UseAuthentication();
        api.UseAuthorization();
        api.UseMiddleware<McpOperatorDelegationMiddleware>();
        api.Use(async (context, next) =>
        {
            if (context.TryGetMcpOperatorDelegation(out var proof))
            {
                proof!.Identity.Subject.Should().Be(subject);
                proof.TenantId.Should().Be(7);
                var principal = new McpOperatorPrincipal(proof.Identity.Subject, proof.Identity.ClientId, proof.Identity.AuthorizedParty,
                    proof.Identity.Groups.ToHashSet(StringComparer.Ordinal), proof.Identity.Roles.ToHashSet(StringComparer.Ordinal),
                    proof.Identity.Scopes.ToHashSet(StringComparer.Ordinal));
                var authority = context.RequestServices.GetRequiredService<IMcpOperatorAuthorization>();
                (await authority.HasTenantVisibilityAsync(McpOperatorEnvironment.Production, principal, 7, ct)).Should().BeTrue();
            }
            await next(context);
        });
        api.MapMcpOperatorJobEndpoints();
        await api.StartAsync(ct);
        await using var mcp = await NetRatelMcpHttpTests.CreateApplicationAsync(production: true,
            configureServices: services =>
            {
                services.AddHttpClient(NetRatelMcpOutboundClient.TokenHttpClientName)
                    .ConfigurePrimaryHttpMessageHandler(() => new FixtureTokenEndpoint(gatewayBearer));
                services.AddHttpClient(NetRatelMcpOutboundClient.ApiHttpClientName)
                    .ConfigurePrimaryHttpMessageHandler(() => api.GetTestServer().CreateHandler());
            });
        using var client = mcp.Application.GetTestClient();
        var bearer = NetRatelMcpHttpTests.CreateTestToken(new Claim("sub", subject), new Claim("client_id", "synthetic-oidc-client"),
            new Claim("roles", "AutomationOperator"), new Claim("scope", NetRatelMcpHttpOptions.DefaultExecuteScope));
        const string marker = "synthetic-job-output";
        var inputs = new Dictionary<string, string> { ["Label"] = marker };

        async Task<JsonElement> InvokeAsync(bool confirmed, JsonElement? preview = null)
        {
            using var message = NetRatelMcpHttpTests.McpRequest(1, "tools/call", new
            {
                name = "netratel_job_runs",
                arguments = new
                {
                    operation = "start", confirm = confirmed,
                    request = confirmed ? (object)new
                    {
                        tenantId = 7, agentId = h.AgentIds[0], jobId = "41", inputs,
                        planToken = preview!.Value.GetProperty("planToken").GetString(),
                        idempotencyKey = preview.Value.GetProperty("idempotencyKey").GetString()
                    } : new { tenantId = 7, agentId = h.AgentIds[0], jobId = "41", inputs }
                }
            });
            message.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
            using var response = await client.SendAsync(message, ct);
            response.StatusCode.Should().Be(HttpStatusCode.OK);
            using var payload = await NetRatelMcpHttpTests.ReadMcpPayloadAsync(response);
            return payload.RootElement.GetProperty("result").GetProperty("structuredContent").Clone();
        }

        static JsonElement Success(JsonElement result)
        {
            result.GetProperty("success").GetBoolean().Should().BeTrue(result.GetRawText());
            return result.GetProperty("data");
        }

        var preview = Success(await InvokeAsync(false));
        preview.GetProperty("targetCount").GetInt32().Should().Be(1);
        var first = Success(await InvokeAsync(true, preview));
        var parent = ulong.Parse(first.GetProperty("jobRunId").GetString()!);
        var replay = Success(await InvokeAsync(true, preview));
        replay.GetProperty("jobRunId").GetString().Should().Be(parent.ToString());
        replay.GetProperty("replayed").GetBoolean().Should().BeTrue();
        var whileActive = await InvokeAsync(true, Success(await InvokeAsync(false)));
        whileActive.GetProperty("success").GetBoolean().Should().BeFalse();
        whileActive.GetProperty("failure").GetProperty("code").GetString().Should().Be("job_target_quota_exhausted");

        await h.FillAsync(parent, ct);
        var dispatch = Assert.Single(h.Gateway.Active);
        var payload = JsonSerializer.Deserialize<ExecLibraryScriptPayload>(dispatch.Value.PayloadJson!)!;
        payload.ScriptContent.Should().Be(ReviewedContent);
        payload.Parameters!["Label"].Should().Be(marker);
        // This receipt simulates the Unix agent's reply. Installed agent execution is a separate acceptance check.
        while (h.Gateway.Active.ContainsKey(dispatch.Key))
            await h.ReceiptAsync(dispatch.Key, JobGatewayLifecycleStatus.Completed, JsonSerializer.Serialize(new { exitCode = 0, stdout = marker }), ct);
        await h.FillAsync(parent, ct);
        (await h.ReadAsync(parent, ct)).Status.Should().Be(JobRunState.Succeeded);
        await using (var proof = h.Services.CreateAsyncScope())
        {
            var runs = proof.ServiceProvider.GetRequiredService<IJobRunService>();
            var details = (await runs.GetDetailsAsync(dispatch.Key, ct))!;
            details.Steps.Should().OnlyContain(step => step.Status == JobStepRunState.Succeeded);
            details.Activities.Should().HaveCount(2);
            foreach (var activity in details.Activities)
            {
                activity.ExitCode.Should().Be(0);
                using var output = JsonDocument.Parse(activity.ResultJson!);
                output.RootElement.GetProperty("stdout").GetString().Should().Be(marker);
            }
            var db = proof.ServiceProvider.GetRequiredService<OrchestratorDbContext>();
            (await db.JobRuns.CountAsync(row => row.IsAggregate, ct)).Should().Be(1);
        }
        var next = Success(await InvokeAsync(false));
        var nextReceipt = Success(await InvokeAsync(true, next));
        nextReceipt.GetProperty("jobRunId").GetString().Should().NotBe(parent.ToString(), "the completed parent releases its single-target quota");
    }

    private sealed class FixtureTokenEndpoint(string bearer) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = JsonContent.Create(new { access_token = bearer, expires_in = 120 })
            });
    }
}
