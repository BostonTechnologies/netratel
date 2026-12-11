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
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Tokens;
using NetRatel.AgentClient;
using NetRatel.API.Endpoints.Client;
using NetRatel.API.Gateway;
using NetRatel.API.Middleware;
using NetRatel.API.Services.Jobs;
using NetRatel.API.Security.Authorization;
using NetRatel.API.Security.M2M;
using NetRatel.Client.Service.Tasks;
using NetRatel.Infrastructure.Identity.Authorization;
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
    public Task Production_HTTP_OIDC_job_start_preserves_review_replay_and_quota_with_a_simulated_gateway(int? sourceTenant) =>
        ExerciseProductionJobAsync(sourceTenant, recurring: false);

    [Fact]
    [Trait("category", "manual-integration")]
    public Task Production_HTTP_OIDC_bounded_schedule_dispatches_two_native_shell_executions_and_disables() =>
        ExerciseProductionJobAsync(7, recurring: true);

    private async Task ExerciseProductionJobAsync(int? sourceTenant, bool recurring)
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        budget.CancelAfter(TimeSpan.FromSeconds(recurring ? 215 : 90));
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
        void RelayJwt(JwtBearerOptions options) => options.TokenValidationParameters = new()
        {
            IssuerSigningKey = gatewayKey, ValidIssuer = issuer, ValidAudience = gatewayAudience,
            ValidateIssuerSigningKey = true, ValidateLifetime = true
        };
        var authentication = builder.Services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
            .AddJwtBearer(RelayJwt).AddJwtBearer("M2M", RelayJwt);
        ManagedOperationAuthorization.AddAuthentication(authentication);
        builder.Services.AddAuthorization(options =>
        {
            options.AddPolicy("M2MOnly", policy => policy.RequireAuthenticatedUser().RequireClaim("client_id", "synthetic-mcp-relay"));
            ManagedOperationAuthorization.AddPolicies(options);
        });
        ManagedOperationAuthorization.AddHandlers(builder.Services);
        builder.Services.AddSingleton(Options.Create(new M2MOptions { AllowedCallerClientIds = ["synthetic-mcp-relay"] }));
        if (recurring)
        {
            builder.Services.AddScoped<ManagedOperationAdmission>(services => new(
                services.GetRequiredService<IEffectiveAccessService>(), services.GetRequiredService<IApplicationPrincipalResolver>(),
                services.GetRequiredService<IMcpOperatorAuthorization>(), services.GetRequiredService<IMcpOperatorRouteAdmission>(),
                services.GetRequiredService<OrchestratorDbContext>(), null!, services.GetRequiredService<IHostEnvironment>()));
            builder.Services.AddHostedService<JobScheduleWorker>();
        }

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
            if (recurring)
            {
                policy.PrincipalSelectorKind = McpOperatorPrincipalSelectorKind.OidcGroup;
                policy.PrincipalSelectorValue = SchedulingGroup;
                policy.Operation = null;
                policy.OperationFamily |= McpOperatorOperationFamily.AutomationRead;
                policy.ConstraintsJson = JsonSerializer.Serialize(new McpOperatorConstraints(
                    AllowedShells: ["bash", "sh"], WorkingDirectories: ["/tmp"], MaxScriptBytes: 512,
                    MaxCommandDurationSeconds: 5, MaxConcurrentCommands: 1, MaxOutputBytes: 128,
                    MaxJobTargetCount: 1, MaxTaskTargetCount: 1, MaxFanOut: 1)
                    { MaxConcurrentJobTargets = 1 }, McpOperatorJsonContext.Default.McpOperatorConstraints);
                (await db.JobParameters.SingleAsync(ct)).DefaultValue = "synthetic-job-output";
                (await db.Scripts.SingleAsync(ct)).Content = "printf '%s\n' 'synthetic-job-output'";
                (await db.JobSteps.SingleAsync(step => step.Ordinal == 2, ct)).Enabled = false;
            }
            await db.SaveChangesAsync(ct);
            var current = await db.McpOperatorPolicies.AsNoTracking().SingleAsync(item => item.Id == policy.Id, ct);
            current.PrincipalSelectorValue.Should().Be(recurring ? SchedulingGroup : subject);
            current.Environment.Should().Be(McpOperatorEnvironment.Production);
            current.TenantId.Should().Be(7);
        }

        var api = h.Application!;
        api.UseAuthentication();
        api.UseMiddleware<McpOperatorDelegationMiddleware>();
        api.UseAuthorization();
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
        if (recurring) api.MapManagedOperationEndpoints();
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
            new Claim("roles", "AutomationOperator"), new Claim("scope", NetRatelMcpHttpOptions.DefaultExecuteScope),
            new Claim("groups", SchedulingGroup), new Claim("iat", DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString(System.Globalization.CultureInfo.InvariantCulture), ClaimValueTypes.Integer64));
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

        if (recurring)
        {
            var manual = Success(await InvokeAsync(true, Success(await InvokeAsync(false))));
            var manualId = ulong.Parse(manual.GetProperty("jobRunId").GetString()!);
            await CompleteNativeJobAsync(h, manualId, ct);
            await VerifyRecurringJobAsync(h, client, bearer, ct);
            return;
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

    [Fact]
    public async Task Newer_external_OAuth_authority_removes_groups_and_older_tokens_cannot_restore_them()
    {
        var ct = TestContext.Current.CancellationToken;
        var options = new DbContextOptionsBuilder<OrchestratorDbContext>()
            .UseNpgsql(await postgres.CreateOrchestratorDatabaseAsync(ct)).Options;
        await using var db = new OrchestratorDbContext(options);
        var clock = new TestClock();
        var authority = new McpRecurringOAuthAuthority(db, clock);
        var now = clock.GetUtcNow();
        const string issuer = "https://issuer.example.test";
        const string subject = "synthetic-operator";
        const string client = "synthetic-mcp-oauth";
        var identity = new McpOperatorDelegationIdentity(subject, client, client, [SchedulingGroup],
            ["AutomationOperator"], [NetRatelMcpHttpOptions.DefaultExecuteScope])
        {
            ExternalIssuer = issuer, ExternalIssuedAtUtc = now.AddSeconds(-4), ExternalExpiresAtUtc = now.AddMinutes(2)
        };
        var proof = new McpOperatorDelegation(identity, "synthetic-service", "netratel_jobs", "schedule_get",
            "synthetic-request", now.AddSeconds(30), "https://mcp.example.test/mcp", "prod", 7);
        var binding = new JobScheduleMcpBinding(McpOperatorEnvironment.Production, 7, subject, client, client, proof.Resource!,
            proof.Instance!, proof.ServicePrincipal, "netratel_jobs/schedule_update", Guid.NewGuid(), 1, null, issuer);

        await authority.ObserveAsync(proof, ct);
        Assert.Contains(SchedulingGroup, (await authority.ReadAsync(binding, ct))!.Groups);
        await authority.ObserveAsync(proof with
        {
            Identity = identity with { Groups = [], ExternalIssuedAtUtc = now.AddSeconds(-2) }
        }, ct);
        await authority.ObserveAsync(proof, ct);
        Assert.Empty((await authority.ReadAsync(binding, ct))!.Groups);
        Assert.Null(await authority.ReadAsync(binding with { ClientId = "different-client" }, ct));
        clock.UtcNow += TimeSpan.FromMinutes(3);
        Assert.Null(await authority.ReadAsync(binding, ct));
        await authority.ClearExpiredClaimsAsync(ct);
        Assert.Equal("{}", (await db.Set<McpRecurringOAuthAuthorityRecord>().AsNoTracking().SingleAsync(ct)).ClaimsJson);
    }

    private const string SchedulingGroup = "synthetic-recurring-operators";

    private static async Task VerifyRecurringJobAsync(AggregateHarness h, HttpClient client, string bearer, CancellationToken ct)
    {
        async Task<JsonElement> InvokeAsync(string operation, object request, bool confirm = false, string tool = "netratel_jobs")
        {
            using var message = NetRatelMcpHttpTests.McpRequest(2, "tools/call", new
            {
                name = tool, arguments = new { operation, request = tool == "netratel_jobs" ? new { tenantId = 7, data = request } : request, confirm }
            });
            message.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
            using var response = await client.SendAsync(message, ct);
            response.EnsureSuccessStatusCode();
            using var payload = await NetRatelMcpHttpTests.ReadMcpPayloadAsync(response);
            return payload.RootElement.GetProperty("result").GetProperty("structuredContent").Clone();
        }
        static JsonElement Successful(JsonElement result)
        {
            Assert.True(result.GetProperty("success").GetBoolean(), result.GetRawText());
            return result.GetProperty("data");
        }
        const int tenantId = 7;
        const string jobId = "41";
        var target = new { jobId };
        var daily = Successful(await InvokeAsync("schedule_preview", new
        {
            enabled = true, timeZoneId = "Africa/Johannesburg", cronExpression = "0 6 * * *"
        }));
        var next = daily.GetProperty("nextOccurrences")[0];
        Assert.Equal(6, next.GetProperty("local").GetDateTimeOffset().Hour);
        Assert.Equal(4, next.GetProperty("utc").GetDateTimeOffset().Hour);
        var invalid = await InvokeAsync("schedule_preview", new { enabled = true, cronExpression = "*/10 * * * * *" });
        Assert.Equal("schedule_cadence_invalid", invalid.GetProperty("error").GetProperty("code").GetString());

        var active = Successful(await InvokeAsync("schedule_update", new
        {
            jobId, expectedRevision = 0,
            schedule = new { enabled = true, timeZoneId = "Africa/Johannesburg", cronExpression = "*/30 * * * * *" }
        }, confirm: true));
        var revision = active.GetProperty("revision").GetInt64();
        var persisted = Successful(await InvokeAsync("schedule_get", target));
        Assert.Equal(revision, persisted.GetProperty("revision").GetInt64());
        Assert.Equal("*/30 * * * * *", persisted.GetProperty("cronExpression").GetString());

        var runs = new HashSet<ulong>();
        using var cadence = new PeriodicTimer(TimeSpan.FromSeconds(1));
        while (runs.Count < 2 && await cadence.WaitForNextTickAsync(ct))
        {
            var history = Successful(await InvokeAsync("schedule_occurrences", target));
            foreach (var occurrence in history.EnumerateArray())
            {
                if (occurrence.GetProperty("parentRunId").ValueKind != JsonValueKind.String ||
                    !ulong.TryParse(occurrence.GetProperty("parentRunId").GetString(), out var run) || !runs.Add(run)) continue;
                var childId = await CompleteNativeJobAsync(h, run, ct);
                var node = new { tenantId, agentId = h.AgentIds[0], jobRunId = run.ToString(), nodeAgentId = h.AgentIds[0] };
                var steps = Successful(await InvokeAsync("node_steps", node, tool: "netratel_job_runs"));
                var step = Assert.Single(steps.GetProperty("steps").EnumerateArray());
                Assert.Equal(0, step.GetProperty("exitCode").GetInt32());
                var output = Successful(await InvokeAsync("node_logs", new
                {
                    tenantId, agentId = h.AgentIds[0], jobRunId = run.ToString(), nodeAgentId = h.AgentIds[0],
                    stepRunId = step.GetProperty("stepRunId").GetString(), maximumBytes = 128
                }, tool: "netratel_job_runs"));
                Assert.Contains("synthetic-job-output", output.GetProperty("output").GetProperty("plain").GetString());
                TestContext.Current.TestOutputHelper?.WriteLine(
                    $"Scheduled {occurrence.GetProperty("scheduledAtUtc")} · parent {run} · native {childId} · stdout synthetic-job-output · exit 0");
            }
        }
        Assert.Equal(2, runs.Count);
        var stale = await InvokeAsync("schedule_update", new
        {
            jobId, expectedRevision = 0, schedule = new { enabled = false }
        }, confirm: true);
        Assert.Equal("schedule_revision_changed", stale.GetProperty("error").GetProperty("code").GetString());
        Assert.Equal("expectedRevision", stale.GetProperty("failure").GetProperty("field").GetString());

        var updated = Successful(await InvokeAsync("schedule_update", new
        {
            jobId, expectedRevision = revision,
            schedule = new { enabled = true, timeZoneId = "Africa/Johannesburg", cronExpression = "15,45 * * * * *" }
        }, confirm: true));
        var updatedRevision = updated.GetProperty("revision").GetInt64();
        Assert.True(updatedRevision > revision);
        Assert.Equal(updatedRevision, Successful(await InvokeAsync("schedule_get", target)).GetProperty("revision").GetInt64());
        var disabled = Successful(await InvokeAsync("schedule_update", new
        {
            jobId, expectedRevision = updatedRevision, schedule = new { enabled = false }
        }, confirm: true));
        Assert.False(disabled.GetProperty("enabled").GetBoolean());
        var disabledRevision = disabled.GetProperty("revision").GetInt64();
        Assert.Equal(disabledRevision, Successful(await InvokeAsync("schedule_get", target)).GetProperty("revision").GetInt64());
        // Observe the next original cadence boundary after disabling.
        await Task.Delay(TimeSpan.FromSeconds(32), ct);
        var final = Successful(await InvokeAsync("schedule_occurrences", target));
        Assert.Equal(runs.Count, final.EnumerateArray().Count(row => row.GetProperty("parentRunId").ValueKind == JsonValueKind.String));
        TestContext.Current.TestOutputHelper?.WriteLine($"Read revision {revision}, updated {updatedRevision}, disabled {disabledRevision}; no new admissions after disable.");
    }

    private static async Task<ulong> CompleteNativeJobAsync(AggregateHarness h, ulong run, CancellationToken ct)
    {
        await h.FillAsync(run, ct);
        var dispatch = Assert.Single(h.Gateway.Active);
        var completed = new TaskCompletionSource<(string? Json, int? Exit)>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var native = new ClientTaskManager((_, status, json, exitCode) =>
        {
            if (status is "completed" or "failed" or "cancelled") completed.TrySetResult((json, exitCode));
            return Task.CompletedTask;
        }, message => TestContext.Current.TestOutputHelper?.WriteLine(message));
        native.Start(7, 0);
        Assert.True(native.EnqueueGatewayCommand(dispatch.Value.RequestId, dispatch.Value.TaskType,
            dispatch.Value.PayloadJson, 7, 0));
        var outcome = await completed.Task.WaitAsync(ct);
        Assert.Equal(0, outcome.Exit);
        using var result = JsonDocument.Parse(outcome.Json!);
        Assert.Equal("synthetic-job-output", Assert.Single(result.RootElement.GetProperty("stdout").EnumerateArray()).GetString());
        await h.ReceiptAsync(dispatch.Key, JobGatewayLifecycleStatus.Completed, outcome.Json!, ct);
        await h.FillAsync(run, ct);
        Assert.Equal(JobRunState.Succeeded, (await h.ReadAsync(run, ct)).Status);
        return dispatch.Key;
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
