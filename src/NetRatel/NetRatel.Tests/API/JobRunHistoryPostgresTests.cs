using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using NetRatel.API.Endpoints;
using NetRatel.API.Services;
using NetRatel.API.Services.Jobs;
using NetRatel.Application.Events;
using NetRatel.Application.Jobs;
using NetRatel.Application.Tenants;
using NetRatel.Infrastructure.Identity.Authorization;
using NetRatel.Infrastructure.Persistence;
using NetRatel.Infrastructure.Services;
using NetRatel.Shared;
using NetRatel.Shared.Contracts.Jobs;
using NetRatel.Tests.Infrastructure;
using Xunit;

namespace NetRatel.Tests.API;

[Collection(PostgreSqlPersistenceCollection.Name)]
public sealed class JobRunHistoryPostgresTests(PostgreSqlPersistenceFixture postgres)
{
    [Fact]
    public async Task Canonical_statistics_exclude_children_other_jobs_and_runs_without_known_durations()
    {
        var ct = TestContext.Current.CancellationToken;
        var connection = await postgres.CreateOrchestratorDatabaseAsync(ct);
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddAuthentication("Fixture").AddScheme<AuthenticationSchemeOptions, FixtureAuthentication>("Fixture", _ => { });
        builder.Services.AddAuthorization();
        builder.Services.AddSingleton(TimeProvider.System);
        builder.Services.AddSingleton<IEffectiveAccessService>(new TenantAccess(readOnly: true));
        builder.Services.AddDbContext<OrchestratorDbContext>(options => options.UseNpgsql(connection));
        builder.Services.AddScoped<IJobDefinitionService, JobDefinitionService>();
        await using var app = builder.Build();
        app.UseAuthentication();
        app.UseAuthorization();
        app.MapGet("/api/v1/jobs/{id:long}/stats", JobEndpoints.ReadStatsAsync).RequireAuthorization();
        await app.StartAsync(ct);

        await using var scope = app.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<OrchestratorDbContext>();
        var agent = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow.AddMinutes(-2);
        db.Tenants.AddRange(new Tenant { Id = 7, Name = "Fixture" }, new Tenant { Id = 8, Name = "Other" });
        db.Agents.Add(new() { Id = agent, TenantId = 7, Name = "Fixture client" });
        db.Jobs.AddRange(new JobDefinition { Id = 41, TenantId = 7, Name = "Report" }, new JobDefinition { Id = 42, TenantId = 8, Name = "Outside" });
        var parent = Run(1, JobRunState.Succeeded, 10);
        parent.IsAggregate = true;
        parent.AgentId = null;
        var child = Run(2, JobRunState.Succeeded, 100);
        child.ParentRunId = 1;
        var ancient = Run(6, JobRunState.Succeeded, 900);
        ancient.CreatedAtUtc = now.AddDays(-31);
        var foreign = Run(7, JobRunState.Succeeded, 300);
        foreign.JobId = 42;
        foreign.TenantId = 8;
        foreign.AgentId = null;
        db.JobRuns.AddRange(parent, child, Run(3, JobRunState.Failed, 20), Run(4, JobRunState.Unknown, 100),
            Run(5, JobRunState.Running, null), ancient, foreign);
        await db.SaveChangesAsync(ct);

        using var client = app.GetTestClient();
        var stats = Assert.IsType<JobRunStatsDto>(await client.GetFromJsonAsync<JobRunStatsDto>("/api/v1/jobs/41/stats", ct));
        Assert.Equal(4, stats.ExecutionCount);
        Assert.Equal(1, stats.Succeeded);
        Assert.Equal(1, stats.Failed);
        Assert.Equal(1, stats.Unknown);
        Assert.Equal(1, stats.InFlight);
        Assert.Equal(15d, stats.AverageCompletedSeconds);
        Assert.Equal(5UL, stats.Last!.Id);
        Assert.Equal(1, stats.Buckets.Sum(bucket => bucket.Succeeded));
        using var forbidden = await client.GetAsync("/api/v1/jobs/42/stats", ct);
        Assert.Equal(System.Net.HttpStatusCode.NotFound, forbidden.StatusCode);

        JobRunRecord Run(long id, JobRunState status, int? duration) => new()
        {
            Id = id, JobId = 41, TenantId = 7, AgentId = agent, Status = (int)status,
            CreatedAtUtc = now, StartedAtUtc = now, CompletedAtUtc = duration is { } seconds ? now.AddSeconds(seconds) : null
        };
    }

    [Fact]
    public async Task Definition_query_counts_visible_matches_before_paging()
    {
        var ct = TestContext.Current.CancellationToken;
        var connection = await postgres.CreateOrchestratorDatabaseAsync(ct);
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddAuthentication("Fixture").AddScheme<AuthenticationSchemeOptions, FixtureAuthentication>("Fixture", _ => { });
        builder.Services.AddAuthorization();
        builder.Services.AddSingleton<IEffectiveAccessService, TenantAccess>();
        builder.Services.AddDbContext<OrchestratorDbContext>(options => options.UseNpgsql(connection));
        await using var app = builder.Build();
        app.UseAuthentication();
        app.UseAuthorization();
        app.MapGet("/api/v1/jobs/query", JobEndpoints.QueryDefinitionsAsync).RequireAuthorization();
        await app.StartAsync(ct);

        await using var scope = app.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<OrchestratorDbContext>();
        var agent = Guid.NewGuid();
        db.Tenants.AddRange(new Tenant { Id = 7, Name = "Authorized" }, new Tenant { Id = 8, Name = "Other" });
        db.Agents.Add(new Agent { Id = agent, TenantId = 7, Name = "Fixture desktop" });
        db.Jobs.AddRange(new JobDefinition { Id = 71, TenantId = 7, Name = "Daily report", Description = "Check disk usage",
                FolderPath = "/Authorized/Ops/Reports/", TargetJson = System.Text.Json.JsonSerializer.Serialize(JobTargetDefinition.FromLegacy(agent)),
                OptionsJson = """{"executionEnvironment": 2}""" },
            new JobDefinition { Id = 72, TenantId = 7, Name = "Disk verification", FolderPath = "/Authorized/Ops/Health/" },
            new JobDefinition { Id = 81, TenantId = 8, Name = "Private disk report", FolderPath = "/Other/Ops/" },
            new JobDefinition { Id = 91, Name = "Unassigned disk report" });
        await db.SaveChangesAsync(ct);

        using var client = app.GetTestClient();
        var first = await Query("?search=disk&pageSize=1");
        Assert.Equal(2, first.TotalCount);
        Assert.Equal(2, first.Folders.Count);
        Assert.Equal(72UL, Assert.Single(first.Items).Id);
        Assert.Equal(7, Assert.Single(first.Tenants).Id);
        Assert.Equal(71UL, Assert.Single((await Query("?search=fixture%20desktop&environment=Prod")).Items).Id);
        Assert.Equal(71UL, Assert.Single((await Query("?search=disk&pageSize=1&page=1")).Items).Id);
        var denied = await Query("?tenantId=8");
        Assert.Equal(0, denied.TotalCount);
        Assert.Empty(denied.Folders);

        async Task<JobDefinitionPage> Query(string query) =>
            Assert.IsType<JobDefinitionPage>(await client.GetFromJsonAsync<JobDefinitionPage>("/api/v1/jobs/query" + query, ct));
    }

    [Fact]
    public async Task Pages_filter_in_postgres_and_only_protect_visible_selected_history()
    {
        var ct = TestContext.Current.CancellationToken;
        var connection = await postgres.CreateOrchestratorDatabaseAsync(ct);
        var access = new TenantAccess();
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddAuthentication("Fixture")
            .AddScheme<AuthenticationSchemeOptions, FixtureAuthentication>("Fixture", _ => { });
        builder.Services.AddAuthorization();
        builder.Services.AddSingleton<ExecutionActivityBroker>();
        builder.Services.AddSingleton<IDataProtectionProvider>(new EphemeralDataProtectionProvider());
        builder.Services.AddSingleton<IEffectiveAccessService>(access);
        builder.Services.AddDbContext<OrchestratorDbContext>(options => options.UseNpgsql(connection));
        builder.Services.AddScoped<IJobRunService, JobRunService>();
        builder.Services.AddScoped<IJobDefinitionService, JobDefinitionService>();
        builder.Services.AddScoped<ITenantService, TenantService>();
        builder.Services.AddSingleton<IAkkaJobAuthorityService>(_ => throw new NotSupportedException());
        builder.Services.AddSingleton<IEventRecorder>(_ => throw new NotSupportedException());
        builder.Services.AddSingleton<ICorrelationContext>(_ => throw new NotSupportedException());
        await using var app = builder.Build();
        app.UseAuthentication();
        app.UseAuthorization();
        app.MapJobRunEndpoints();
        await app.StartAsync(ct);

        var now = new DateTimeOffset(2026, 11, 30, 10, 0, 0, TimeSpan.Zero);
        var agent = Guid.NewGuid();
        await using var scope = app.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<OrchestratorDbContext>();
        db.AddRange(new Tenant { Id = 7, Name = "Authorized" }, new Tenant { Id = 8, Name = "Other" });
        db.Agents.Add(new() { Id = agent, TenantId = 7, Name = "Synthetic desktop" });
        db.Jobs.AddRange(
            new() { Id = 41, TenantId = 7, Name = "Retired %_ job", FolderPath = "/Ops/Legacy/", DeletedAtUtc = now },
            new() { Id = 42, TenantId = 8, Name = "Other tenant job" },
            new() { Id = 43, TenantId = null, Name = "Unassigned job" });
        db.JobRuns.AddRange(Enumerable.Range(1001, 21).Select(id => NewRun(id, 41, 7)));
        var child = NewRun(9003, 41, 7);
        child.ParentRunId = 1021;
        db.JobRuns.AddRange(NewRun(9001, 42, 8), NewRun(9002, 43, null), child);
        await db.SaveChangesAsync(ct);

        await db.JobRuns.Where(row => row.Id == 1021).ExecuteUpdateAsync(update => update.SetProperty(row => row.IsAggregate, true)
            .SetProperty(row => row.AgentId, (Guid?)null), ct);
        db.Set<JobRunNodeRecord>().Add(new()
        {
            ParentRunId = 1021, TenantId = 7, AgentId = agent, Ordinal = 1, TargetJson = "{}",
            State = JobRunNodeState.Succeeded
        });
        await db.SaveChangesAsync(ct);
        db.ChangeTracker.Clear();

        using var client = app.GetTestClient();
        var first = await Query("?pageSize=20");
        Assert.Equal(21, first.TotalCount);
        Assert.Equal(Enumerable.Range(1002, 20).Reverse().Select(id => (ulong)id), first.Items.Select(run => run.Id));
        Assert.All(first.Items, item => Assert.Equal(7, item.TenantId));
        Assert.Equal("Retired %_ job", first.Items[0].JobName);
        Assert.Equal(1, first.Items[0].NodeCounts?.Succeeded);
        Assert.DoesNotContain("legacy fixture value", first.Items[0].InputsJson ?? "");
        Assert.Equal(new int?[] { null, 7, 8 }, access.Scopes.Order());
        Assert.Equal(20, await db.JobRuns.CountAsync(row => row.ProtectedExecutionJson != null, ct));

        var second = await Query("?page=1&pageSize=20");
        Assert.Equal(21, second.TotalCount);
        Assert.Equal(1001UL, Assert.Single(second.Items).Id);
        var filtered = await Query($"?tenantId=7&jobId=41&agentId={agent:D}&status=Succeeded&environment=Dev&folder=ops&search=retired%20%25_&pageSize=1");
        Assert.Equal(20, filtered.TotalCount);
        Assert.Equal(1020UL, Assert.Single(filtered.Items).Id);
        var denied = await Query("?tenantId=8");
        Assert.Empty(denied.Items);
        Assert.Equal(0, denied.TotalCount);
        var beyond = await Query("?page=2147483647&pageSize=100");
        Assert.Empty(beyond.Items);
        Assert.Equal(21, beyond.TotalCount);

        JobRunRecord NewRun(long id, long job, int? tenant) => new()
        {
            Id = id, JobId = job, TenantId = tenant, AgentId = tenant == 7 ? agent : null,
            Status = (int)JobRunState.Succeeded, Environment = ClientEnvironment.Dev,
            CreatedAtUtc = now, CompletedAtUtc = now, InputsJson = """{"input":"legacy fixture value"}"""
        };

        async Task<PagedJobRunsDto> Query(string query) =>
            Assert.IsType<PagedJobRunsDto>(await client.GetFromJsonAsync<PagedJobRunsDto>("/api/v1/jobruns/query" + query, ct));
    }

    private sealed class TenantAccess(bool readOnly = false) : IEffectiveAccessService
    {
        public List<int?> Scopes { get; } = [];
        public Task<bool> AuthorizeAsync(ClaimsPrincipal principal, string permission, int? tenantId, CancellationToken cancellationToken = default)
        {
            Scopes.Add(tenantId);
            return Task.FromResult(tenantId == 7 && permission == (readOnly ? NetRatelPermissions.JobRead : NetRatelPermissions.JobManagement));
        }

        public Task<EffectiveAccessSnapshot> GetSnapshotAsync(ClaimsPrincipal principal, int? tenantId, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
        public Task<int[]?> GetAuthorizedTenantIdsAsync(ClaimsPrincipal principal, string permission, CancellationToken cancellationToken = default)
            => Task.FromResult<int[]?>(permission == NetRatelPermissions.JobManagement ? [7] : []);
        public Task ReconcileBuiltInRolesAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    private sealed class FixtureAuthentication(IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder)
        : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
    {
        protected override Task<AuthenticateResult> HandleAuthenticateAsync() => Task.FromResult(AuthenticateResult.Success(
            new AuthenticationTicket(new ClaimsPrincipal(new ClaimsIdentity([
                new Claim(ClaimTypes.NameIdentifier, "history-reader")], Scheme.Name)), Scheme.Name)));
    }
}
