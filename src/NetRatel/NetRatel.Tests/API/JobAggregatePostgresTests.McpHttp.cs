using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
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
        budget.CancelAfter(TimeSpan.FromSeconds(recurring ? 260 : 90));
        var ct = budget.Token;
        const string issuer = "https://auth.dev.example";
        const string subject = "synthetic-external-job-operator";
        const string gatewayAudience = "synthetic-api-gateway";
        var gatewayKey = new SymmetricSecurityKey(RandomNumberGenerator.GetBytes(32));
        var gatewayBearer = new JwtSecurityTokenHandler().WriteToken(new JwtSecurityToken(issuer, gatewayAudience,
            [new Claim("client_id", "synthetic-mcp-relay")], expires: DateTime.UtcNow.AddMinutes(5),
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
        builder.Services.AddSingleton(Options.Create(new M2MOptions
        {
            Authority = issuer, Audience = gatewayAudience, AllowedCallerClientIds = ["synthetic-mcp-relay"]
        }));
        if (recurring)
        {
            builder.Services.AddScoped<ManagedOperationAdmission>(services => new(
                services.GetRequiredService<IEffectiveAccessService>(), services.GetRequiredService<IApplicationPrincipalResolver>(),
                services.GetRequiredService<IMcpOperatorAuthorization>(), services.GetRequiredService<IMcpOperatorRouteAdmission>(),
                services.GetRequiredService<OrchestratorDbContext>(), null!, services.GetRequiredService<IHostEnvironment>()));
            builder.Services.AddHostedService<JobScheduleWorker>();
        }

        await using var h = await AggregateHarness.CreateAsync(await postgres.CreateOrchestratorDatabaseAsync(ct), 1, ct,
            reviewedMcp: true, api: builder, liveClock: recurring);
        await SeedReviewedMcpAsync(h, ct, sourceTenant);
        await using (var scope = h.Services.CreateAsyncScope())
        {
            var identity = scope.ServiceProvider.GetRequiredService<NetRatelIdentityDbContext>();
            identity.ApplicationPrincipals.Add(new() { Id = McpOwner, ExternalIssuer = issuer, ExternalSubject = subject });
            if (recurring)
                (await identity.AccessRoles.SingleAsync(role => role.Name == "Synthetic job author", ct))
                    .Permissions.Add(new() { Permission = NetRatelPermissions.ScriptExecute });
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
                policy.TargetSelectorKind = McpOperatorTargetSelectorKind.ExactAgent;
                policy.AgentId = h.AgentIds[0];
                policy.Operation = null;
                policy.ConstraintsJson = JsonSerializer.Serialize(new McpOperatorConstraints(
                    AllowedShells: ["bash", "sh"], WorkingDirectories: ["/tmp"], MaxScriptBytes: 512,
                    MaxCommandDurationSeconds: 5, MaxConcurrentCommands: 1, MaxOutputBytes: 128,
                    MaxJobTargetCount: 1, MaxTaskTargetCount: 1, MaxFanOut: 1)
                    { MaxConcurrentJobTargets = 1 }, McpOperatorJsonContext.Default.McpOperatorConstraints);
                foreach (var operation in new[] { "schedule_update", "schedule_activate" })
                    db.McpOperatorPolicies.Add(TenantPolicy($"netratel_jobs/{operation}", McpOperatorOperationFamily.JobExecution, policy.ConstraintsJson));
                db.McpOperatorPolicies.Add(TenantPolicy(null, McpOperatorOperationFamily.AutomationRead |
                    McpOperatorOperationFamily.AutomationWrite | McpOperatorOperationFamily.ScriptsRead | McpOperatorOperationFamily.ScriptsWrite, "{}"));
            }
            await db.SaveChangesAsync(ct);
            var current = await db.McpOperatorPolicies.AsNoTracking().SingleAsync(item => item.Id == policy.Id, ct);
            current.PrincipalSelectorValue.Should().Be(recurring ? SchedulingGroup : subject);
            current.Environment.Should().Be(McpOperatorEnvironment.Production);
            current.TenantId.Should().Be(7);

            McpOperatorPolicyRecord TenantPolicy(string? operation, McpOperatorOperationFamily family, string constraints) => new()
            {
                Id = Guid.NewGuid(), Name = $"Synthetic tenant policy {operation ?? "definitions"}",
                Environment = McpOperatorEnvironment.Production, Effect = McpOperatorPolicyEffect.Allow, Priority = 10,
                PrincipalSelectorKind = McpOperatorPrincipalSelectorKind.OidcGroup, PrincipalSelectorValue = SchedulingGroup,
                TargetSelectorKind = McpOperatorTargetSelectorKind.Tenant, TenantId = 7, Operation = operation,
                OperationFamily = family, ConstraintsJson = constraints, CreatedAtUtc = h.Clock.GetUtcNow(),
                CreatedBy = "synthetic-independent-admin", Version = 1
            };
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
        var scopes = string.Join(' ', NetRatelMcpHttpOptions.DefaultExecuteScope, NetRatelMcpHttpOptions.DefaultObserveScope,
            NetRatelMcpHttpOptions.DefaultDevelopmentWriteScope);
        var bearer = NetRatelMcpHttpTests.CreateTestToken(new Claim("sub", subject), new Claim("client_id", "synthetic-oidc-client"),
            new Claim("roles", "AutomationOperator"), new Claim("scope", scopes),
            new Claim("groups", SchedulingGroup), new Claim("iat", DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString(System.Globalization.CultureInfo.InvariantCulture), ClaimValueTypes.Integer64));
        const string marker = "synthetic-job-output";
        var inputs = new Dictionary<string, string> { ["Label"] = marker };

        Task<JsonElement> InvokeAsync(bool confirmed, JsonElement? preview = null, string jobId = "41", bool useInputs = true)
        {
            var values = useInputs ? inputs : new Dictionary<string, string>();
            var request = confirmed
                ? (object)new
                {
                    tenantId = 7, agentId = h.AgentIds[0], jobId, inputs = values,
                    planToken = preview!.Value.GetProperty("planToken").GetString(),
                    idempotencyKey = preview.Value.GetProperty("idempotencyKey").GetString()
                }
                : new { tenantId = 7, agentId = h.AgentIds[0], jobId, inputs = values };
            return InvokeMcpJobToolAsync(client, bearer, "netratel_job_runs", "start", request, ct, confirmed);
        }

        if (recurring)
        {
            await WithFixtureGatewayHeartbeatsAsync(h, RunNativeCampaignAsync, ct);
            return;
        }

        async Task RunNativeCampaignAsync()
        {
            const string source = "printf '%s\\n' 'synthetic-job-output'";
            const string failedSource = "printf '%s\\n' 'synthetic-job-output'; exit 7";
            var script = await ConfirmMutationAsync("netratel_scripts", "tenant_create", new
                { name = "Synthetic native output", scriptType = "Bash", content = source, contentHash = ContentHash(source) });
            var scriptId = script.GetProperty("id").GetString()!;
            var job = await ConfirmMutationAsync("netratel_jobs", "definition_create", new { name = "Synthetic recurring job" });
            var jobId = job.GetProperty("id").GetString()!;
            var target = JsonSerializer.SerializeToElement(JobTargetDefinition.FromLegacy(h.AgentIds[0]), ManagedOperationCatalog.JsonOptions);
            job = await ConfirmMutationAsync("netratel_jobs", "definition_target_set", new
                { jobId, expectedRevision = job.GetProperty("revision").GetString(), target, threadCount = 1 });
            await ConfirmMutationAsync("netratel_jobs", "definition_link_script", new
                { jobId, expectedRevision = job.GetProperty("revision").GetString(), scriptId, expectedSourceRevision = script.GetProperty("revision").GetString() });

            await RunNativeManualAsync(0);
            script = await UpdateSourceAsync(failedSource, script.GetProperty("revision").GetString()!);
            await RunNativeManualAsync(7);
            await UpdateSourceAsync(source, script.GetProperty("revision").GetString()!);
            await RunNativeManualAsync(0);
            await VerifyRecurringJobAsync(h, client, bearer, jobId, ct, async () =>
            {
                var review = Success(await InvokeAsync(false, jobId: jobId, useInputs: false));
                return await InvokeAsync(true, review, jobId, useInputs: false);
            });

            Task<JsonElement> UpdateSourceAsync(string content, string revision) => ConfirmMutationAsync("netratel_scripts", "tenant_update",
                new { scriptId, expectedSourceRevision = revision, content, contentHash = ContentHash(content) });

            async Task RunNativeManualAsync(int exitCode)
            {
                var reviewed = Success(await InvokeAsync(false, jobId: jobId, useInputs: false));
                Assert.Equal(1, reviewed.GetProperty("targetCount").GetInt32());
                var run = Success(await InvokeAsync(true, reviewed, jobId, useInputs: false));
                var manualId = ulong.Parse(run.GetProperty("jobRunId").GetString()!);
                var replayed = Success(await InvokeAsync(true, reviewed, jobId, useInputs: false));
                Assert.Equal(manualId.ToString(), replayed.GetProperty("jobRunId").GetString());
                Assert.True(replayed.GetProperty("replayed").GetBoolean());
                var childId = await CompleteNativeJobAsync(h, manualId, ct, exitCode);
                await InspectNativeJobAsync(client, bearer, h.AgentIds[0], manualId, exitCode, ct);
                TestContext.Current.TestOutputHelper?.WriteLine($"Manual parent {manualId} · native {childId} · stdout {marker} · exit {exitCode}");
            }

            async Task<JsonElement> ConfirmMutationAsync(string tool, string operation, object data)
            {
                var previewReply = await InvokeMcpJobToolAsync(client, bearer, tool, operation, new { tenantId = 7, data }, ct);
                Assert.True(previewReply.GetProperty("requiresConfirmation").GetBoolean(), previewReply.GetRawText());
                var review = previewReply.GetProperty("data");
                var request = new { tenantId = 7, data, planToken = review.GetProperty("planToken").GetString(),
                    idempotencyKey = review.GetProperty("idempotencyKey").GetString() };
                return Success(await InvokeMcpJobToolAsync(client, bearer, tool, operation, request, ct, confirm: true));
            }

            static string ContentHash(string content) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(content)));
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

    [Fact]
    public async Task Recurring_local_credential_rejects_changed_policy_and_revoked_credential_before_dispatch()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var h = await AggregateHarness.CreateAsync(await postgres.CreateOrchestratorDatabaseAsync(ct), 1, ct, reviewedMcp: true);
        var credential = await SeedReviewedMcpAsync(h, ct, sourceTenant: 7);
        await using var seed = h.Services.CreateAsyncScope();
        var services = seed.ServiceProvider;
        var db = services.GetRequiredService<OrchestratorDbContext>();
        var policy = new McpOperatorPolicyRecord
        {
            Id = Guid.NewGuid(), Name = "Synthetic local recurring policy", Environment = McpOperatorEnvironment.Production,
            Effect = McpOperatorPolicyEffect.Allow, Priority = 10, PrincipalSelectorKind = McpOperatorPrincipalSelectorKind.OAuthSubject,
            PrincipalSelectorValue = McpOwner, TargetSelectorKind = McpOperatorTargetSelectorKind.Tenant, TenantId = 7,
            OperationFamily = McpOperatorOperationFamily.JobExecution, Operation = "netratel_jobs/schedule_update",
            ConstraintsJson = JsonSerializer.Serialize(new McpOperatorConstraints(MaxJobTargetCount: 2, MaxFanOut: 2),
                McpOperatorJsonContext.Default.McpOperatorConstraints),
            CreatedAtUtc = h.Clock.GetUtcNow(), CreatedBy = "synthetic-independent-admin", Version = 1
        };
        db.McpOperatorPolicies.Add(policy);
        (await db.JobParameters.SingleAsync(ct)).DefaultValue = "synthetic job";
        await db.SaveChangesAsync(ct);

        var actor = JobScheduleAuthority.CreateSavedPrincipal(McpOwner, credential);
        var binding = new JobScheduleMcpBinding(McpOperatorEnvironment.Production, 7, McpOwner, credential, null,
            McpResource, "prod", "synthetic-mcp-service", policy.Operation!, policy.Id, policy.Version, credential, null);
        var (initial, firstDue) = await ChangeScheduleAsync(binding, false, 0);
        Assert.Equal(JobScheduleActivation.Active, initial.Activation);
        policy.Version++;
        await db.SaveChangesAsync(ct);
        await AssertRejectedOccurrenceAsync(firstDue, "schedule_policy_changed");

        var (updated, secondDue) = await ChangeScheduleAsync(binding with { PolicyVersion = policy.Version }, true, initial.Revision);
        Assert.True(updated.Revision > initial.Revision);
        Assert.True(await services.GetRequiredService<IntegrationCredentialService>().RevokeAsync(McpOwner, credential, McpOwner, ct));
        await AssertRejectedOccurrenceAsync(secondDue, "schedule_credential_revoked");
        Assert.False(await db.JobRuns.AnyAsync(ct));
        Assert.Empty(h.Gateway.Dispatches);

        async Task<(JobScheduleDto Schedule, DateTimeOffset Due)> ChangeScheduleAsync(JobScheduleMcpBinding authority, bool reauthorize, long revision)
        {
            await using var scope = h.Services.CreateAsyncScope();
            var scoped = scope.ServiceProvider;
            var now = await scoped.GetRequiredService<JobScheduleClock>().GetUtcNowAsync(ct);
            var due = DateTimeOffset.FromUnixTimeSeconds(now.ToUnixTimeSeconds());
            var seconds = due.Second % 30;
            var expression = FormattableString.Invariant($"{seconds},{seconds + 30} * * * * *");
            var schedule = await scoped.GetRequiredService<JobScheduleConfiguration>().UpdateScheduleAsync(41, 7, actor,
                new(true, "UTC", CronExpression: expression), false, reauthorize, revision, ct, authority);
            return (Assert.IsType<JobScheduleDto>(schedule), due);
        }

        async Task AssertRejectedOccurrenceAsync(DateTimeOffset due, string reason)
        {
            await db.Jobs.Where(job => job.Id == 41).ExecuteUpdateAsync(setters => setters.SetProperty(job => job.NextScheduledAtUtc, due), ct);
            var claim = Assert.Single(await ClaimAsync(h, ct));
            await DispatchScheduleAsync(h, claim, ct);
            var outcome = await db.JobScheduleOccurrences.AsNoTracking().SingleAsync(row => row.Revision == claim.Admission.Revision, ct);
            Assert.Equal(JobScheduleOutcome.AuthorityRejected, outcome.Outcome);
            Assert.Equal(reason, outcome.Reason);
            Assert.Null(outcome.ParentRunId);
        }
    }

    private const string SchedulingGroup = "synthetic-recurring-operators";

    private static async Task<JsonElement> InvokeMcpJobToolAsync(HttpClient client, string bearer, string tool, string operation,
        object request, CancellationToken ct, bool? confirm = null)
    {
        var arguments = confirm is { } confirmed ? (object)new { operation, request, confirm = confirmed } : new { operation, request };
        using var message = NetRatelMcpHttpTests.McpRequest(2, "tools/call", new { name = tool, arguments });
        message.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
        using var response = await client.SendAsync(message, ct);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var payload = await NetRatelMcpHttpTests.ReadMcpPayloadAsync(response);
        return payload.RootElement.GetProperty("result").GetProperty("structuredContent").Clone();
    }

    private static JsonElement Success(JsonElement result)
    {
        Assert.True(result.GetProperty("success").GetBoolean(), result.GetRawText());
        return result.GetProperty("data");
    }

    private static async Task WithFixtureGatewayHeartbeatsAsync(AggregateHarness harness, Func<Task> run, CancellationToken ct)
    {
        var ownership = harness.Services.GetRequiredService<IClientConnectionEpochStore>();
        var owner = harness.Gateway.Owners[new ClientKey(7, harness.AgentIds[0])];
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var keepAlive = PulseAsync(lifetime.Token);
        try { await run(); }
        finally
        {
            await lifetime.CancelAsync();
            await keepAlive;
        }

        async Task PulseAsync(CancellationToken stop)
        {
            using var interval = new PeriodicTimer(TimeSpan.FromSeconds(8));
            ulong sequence = 1;
            try
            {
                while (await interval.WaitForNextTickAsync(stop))
                {
                    var heartbeat = await ownership.RecordHeartbeatAsync(new(owner, ++sequence, harness.Clock.GetUtcNow()), stop);
                    Assert.Equal(OwnershipDisposition.Accepted, heartbeat.Disposition);
                }
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { return; }
        }
    }

    private static async Task VerifyRecurringJobAsync(AggregateHarness h, HttpClient client, string bearer, string jobId,
        CancellationToken ct, Func<Task<JsonElement>> tryManualStart)
    {
        Task<JsonElement> InvokeAsync(string operation, object request, bool? confirm = null) =>
            InvokeMcpJobToolAsync(client, bearer, "netratel_jobs", operation, new { tenantId = 7, data = request }, ct, confirm);

        var target = new { jobId };
        var daily = Success(await InvokeAsync("schedule_preview", new
        {
            enabled = true, timeZoneId = "Africa/Johannesburg", cronExpression = "0 6 * * *"
        }));
        var next = daily.GetProperty("nextOccurrences")[0];
        Assert.Equal(6, next.GetProperty("local").GetDateTimeOffset().Hour);
        Assert.Equal(4, next.GetProperty("utc").GetDateTimeOffset().Hour);
        var invalid = await InvokeAsync("schedule_preview", new { enabled = true, cronExpression = "*/10 * * * * *" });
        Assert.Equal("schedule_cadence_invalid", invalid.GetProperty("error").GetProperty("code").GetString());

        var saved = Success(await InvokeAsync("schedule_update", new
        {
            jobId, expectedRevision = 0,
            schedule = new { enabled = true, timeZoneId = "Africa/Johannesburg", cronExpression = "*/30 * * * * *" }
        }, confirm: true));
        var active = Success(await InvokeAsync("schedule_activate", new
        {
            jobId, expectedRevision = saved.GetProperty("revision").GetInt64(), reauthorize = true
        }, confirm: true));
        var revision = active.GetProperty("revision").GetInt64();
        var persisted = Success(await InvokeAsync("schedule_get", target));
        Assert.Equal(revision, persisted.GetProperty("revision").GetInt64());
        Assert.Equal("*/30 * * * * *", persisted.GetProperty("cronExpression").GetString());
        Assert.Equal("Active", persisted.GetProperty("activation").GetString());

        var runs = new HashSet<ulong>();
        using var cadence = new PeriodicTimer(TimeSpan.FromSeconds(1));
        while (runs.Count < 2 && await cadence.WaitForNextTickAsync(ct))
        {
            var history = Success(await InvokeAsync("schedule_occurrences", target));
            foreach (var occurrence in history.EnumerateArray())
            {
                Assert.True(occurrence.GetProperty("outcome").GetString() is not ("AuthorityRejected" or "ValidationRejected"), occurrence.GetRawText());
                if (occurrence.GetProperty("parentRunId").ValueKind != JsonValueKind.String ||
                    !ulong.TryParse(occurrence.GetProperty("parentRunId").GetString(), out var run) || !runs.Add(run)) continue;
                Assert.Equal("Admitted", occurrence.GetProperty("outcome").GetString());
                Assert.Equal(revision, occurrence.GetProperty("revision").GetInt64());
                var childId = await CompleteNativeJobAsync(h, run, ct, bounded: true,
                    afterDispatch: runs.Count == 1 ? VerifyCompetingStartAsync : null);
                await InspectNativeJobAsync(client, bearer, h.AgentIds[0], run, 0, ct, bounded: true);
                var scheduledAt = occurrence.GetProperty("scheduledAtUtc").GetDateTimeOffset();
                TestContext.Current.TestOutputHelper?.WriteLine(
                    $"Job {jobId} · occurrence cron:{revision}:{scheduledAt.UtcTicks} at {scheduledAt:O} · parent {run} · native {childId} · stdout synthetic-job-output · exit 0");
            }
        }
        Assert.Equal(2, runs.Count);
        var stale = await InvokeAsync("schedule_update", new
        {
            jobId, expectedRevision = 0, schedule = new { enabled = false }
        }, confirm: true);
        Assert.Equal("schedule_revision_changed", stale.GetProperty("error").GetProperty("code").GetString());
        Assert.Equal("expectedRevision", stale.GetProperty("failure").GetProperty("field").GetString());

        var updated = Success(await InvokeAsync("schedule_update", new
        {
            jobId, expectedRevision = revision, reauthorize = true,
            schedule = new { enabled = true, timeZoneId = "Africa/Johannesburg", cronExpression = "15,45 * * * * *" }
        }, confirm: true));
        var updatedRevision = updated.GetProperty("revision").GetInt64();
        Assert.True(updatedRevision > revision);
        var readback = Success(await InvokeAsync("schedule_get", target));
        Assert.Equal(updatedRevision, readback.GetProperty("revision").GetInt64());
        Assert.Equal("15,45 * * * * *", readback.GetProperty("cronExpression").GetString());
        var disabled = Success(await InvokeAsync("schedule_update", new
        {
            jobId, expectedRevision = updatedRevision, schedule = new { enabled = false }
        }, confirm: true));
        Assert.False(disabled.GetProperty("enabled").GetBoolean());
        var disabledRevision = disabled.GetProperty("revision").GetInt64();
        Assert.Equal(disabledRevision, Success(await InvokeAsync("schedule_get", target)).GetProperty("revision").GetInt64());
        // Observe one full cadence plus the default admission grace after disabling.
        await Task.Delay(TimeSpan.FromSeconds(42), ct);
        var final = Success(await InvokeAsync("schedule_occurrences", target));
        Assert.Equal(runs.Count, final.EnumerateArray().Count(row => row.GetProperty("parentRunId").ValueKind == JsonValueKind.String));
        TestContext.Current.TestOutputHelper?.WriteLine($"Read revision {revision}, updated {updatedRevision}, disabled {disabledRevision}; no new admissions after disable.");

        // An accelerated execution proves dispatch. Persist the operator's daily schedule as a separate revision.
        var dailySaved = Success(await InvokeAsync("schedule_update", new
        {
            jobId, expectedRevision = disabledRevision,
            schedule = new { enabled = true, timeZoneId = "Africa/Johannesburg", cronExpression = "0 6 * * *" }
        }, confirm: true));
        var dailyActive = Success(await InvokeAsync("schedule_activate", new
        {
            jobId, expectedRevision = dailySaved.GetProperty("revision").GetInt64(), reauthorize = true
        }, confirm: true));
        var dailyRevision = dailyActive.GetProperty("revision").GetInt64();
        var dailyRead = Success(await InvokeAsync("schedule_get", target));
        Assert.Equal(dailyRevision, dailyRead.GetProperty("revision").GetInt64());
        Assert.Equal("Active", dailyRead.GetProperty("activation").GetString());
        Assert.Equal("0 6 * * *", dailyRead.GetProperty("cronExpression").GetString());
        Assert.Equal("Africa/Johannesburg", dailyRead.GetProperty("timeZoneId").GetString());
        Assert.Equal(TimeSpan.FromHours(4), dailyRead.GetProperty("nextScheduledAtUtc").GetDateTimeOffset().UtcDateTime.TimeOfDay);
        Assert.Equal("Skip", dailyRead.GetProperty("misfirePolicy").GetString());
        Assert.Equal("Skip", dailyRead.GetProperty("overlapPolicy").GetString());
        var stopped = Success(await InvokeAsync("schedule_update", new
        {
            jobId, expectedRevision = dailyRevision, schedule = new { enabled = false }
        }, confirm: true));
        Assert.False(stopped.GetProperty("enabled").GetBoolean());

        async Task VerifyCompetingStartAsync()
        {
            var competing = await tryManualStart();
            Assert.False(competing.GetProperty("success").GetBoolean(), competing.GetRawText());
            Assert.Equal("job_target_quota_exhausted", competing.GetProperty("failure").GetProperty("code").GetString());
        }
    }

    private static async Task InspectNativeJobAsync(HttpClient client, string bearer, Guid agentId, ulong run, int exitCode,
        CancellationToken ct, bool bounded = false)
    {
        var node = new { tenantId = 7, agentId, jobRunId = run.ToString(), nodeAgentId = agentId };
        var steps = Success(await InvokeMcpJobToolAsync(client, bearer, "netratel_job_runs", "node_steps", node, ct));
        var step = Assert.Single(steps.GetProperty("steps").EnumerateArray());
        Assert.Equal(exitCode, step.GetProperty("exitCode").GetInt32());
        var output = Success(await InvokeMcpJobToolAsync(client, bearer, "netratel_job_runs", "node_logs", new
        {
            node.tenantId, node.agentId, node.jobRunId, node.nodeAgentId,
            stepRunId = step.GetProperty("stepRunId").GetString(), maximumBytes = 128
        }, ct));
        var readback = output.GetProperty("output");
        if (bounded)
        {
            var stdout = Assert.Single(readback.GetProperty("logs").EnumerateArray(), log => log.GetProperty("stream").GetString() == "stdout");
            Assert.Equal("synthetic-job-output", stdout.GetProperty("message").GetString());
        }
        else Assert.Contains("synthetic-job-output", readback.GetProperty("plain").GetString());
    }

    private static async Task<ulong> CompleteNativeJobAsync(AggregateHarness h, ulong run, CancellationToken ct,
        int exitCode = 0, bool bounded = false, Func<Task>? afterDispatch = null)
    {
        await h.FillAsync(run, ct);
        if (h.Gateway.Active.IsEmpty)
        {
            var parent = await h.ReadAsync(run, ct);
            var nodes = await h.NodesAsync(run, ct);
            Assert.Fail($"No native dispatch for parent {run} in state {parent.Status}. Nodes: {string.Join(", ", nodes.Select(node => $"{node.State}/{node.Reason}"))}");
        }
        var dispatch = Assert.Single(h.Gateway.Active);
        if (bounded)
        {
            var payload = JsonSerializer.Deserialize<ExecLibraryScriptPayload>(dispatch.Value.PayloadJson!)!;
            Assert.Equal(5, payload.TimeoutSeconds);
            Assert.Equal(128, payload.OutputPolicy!.MaximumOutputBytes);
            Assert.Equal("/tmp", payload.WorkingDirectory);
        }
        if (afterDispatch is not null) await afterDispatch();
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
        Assert.Equal(exitCode, outcome.Exit);
        using var result = JsonDocument.Parse(outcome.Json!);
        Assert.Equal("synthetic-job-output", Assert.Single(result.RootElement.GetProperty("stdout").EnumerateArray()).GetString());
        var succeeded = exitCode == 0;
        await h.ReceiptAsync(dispatch.Key, succeeded ? JobGatewayLifecycleStatus.Completed : JobGatewayLifecycleStatus.Failed,
            outcome.Json!, ct, outcome.Exit);
        await h.FillAsync(run, ct);
        Assert.Equal(succeeded ? JobRunState.Succeeded : JobRunState.Failed, (await h.ReadAsync(run, ct)).Status);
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
