using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Encodings.Web;
using AwesomeAssertions;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using NetRatel.API.Endpoints.Client;
using NetRatel.API.Services;
using NetRatel.Application.Presence;
using NetRatel.Infrastructure.Persistence;
using NetRatel.Tests.Infrastructure;
using Xunit;

namespace NetRatel.Tests.API;

public sealed class ClientUpdateHistoryEndpointPostgresTests(PostgreSqlPersistenceFixture postgres)
    : IAsyncLifetime, IClassFixture<PostgreSqlPersistenceFixture>
{
    private string _connectionString = null!;
    private DbContextOptions<OrchestratorDbContext> _options = null!;

    public async ValueTask InitializeAsync()
    {
        _connectionString = await postgres.CreateDatabaseAsync();
        _options = new DbContextOptionsBuilder<OrchestratorDbContext>()
            .UseNpgsql(_connectionString)
            .Options;
        await using var db = new OrchestratorDbContext(_options);
        await db.Database.MigrateAsync();
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    [Fact]
    public async Task Rollout_counts_one_latest_attempt_per_client_across_pages_and_honors_filters()
    {
        await SeedAsync();
        await using var db = new OrchestratorDbContext(_options);
        var original = await db.ClientUpdateAttempts.SingleAsync();
        for (var i = 0; i < 12; i++)
        {
            db.ClientUpdateAttempts.Add(new ClientUpdateAttemptRecord
            {
                PublicId = Guid.NewGuid(), ReleaseId = original.ReleaseId, TenantId = original.TenantId,
                AgentId = original.AgentId, FromVersion = original.FromVersion, TargetVersion = original.TargetVersion,
                RuntimeId = original.RuntimeId, State = ClientUpdateAttemptState.Accepted,
                AdmissionNonceHash = Guid.NewGuid().ToString("N") + Guid.NewGuid().ToString("N"),
                CreatedAtUtc = DateTimeOffset.UtcNow, UpdatedAtUtc = DateTimeOffset.UtcNow
            });
        }
        await db.SaveChangesAsync();
        using var app = await BuildAppAsync();
        var client = app.GetTestClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Test");
        const string path = "/api/v1/client-updates/history?page=1&pageSize=10&overview=true";
        var page = await client.GetFromJsonAsync<ClientUpdateHistoryPageDto>(path);
        Assert.Equal(13, page!.Total);
        Assert.Equal(3, page.Items.Count);
        var counts = Assert.Single(page.Rollout!);
        Assert.Equal((1, 0, 0), (counts.Accepted, counts.Updating, counts.Attention));
        var other = await client.GetFromJsonAsync<ClientUpdateHistoryPageDto>(path + "&tenantId=" + (original.TenantId + 1));
        Assert.Empty(other!.Rollout!);
    }

    [Fact]
    public async Task History_UsesPostgresPaginationFiltersAndHostnamePresentation()
    {
        var releaseId = await SeedAsync();
        using var app = await BuildAppAsync();
        var client = app.GetTestClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Test");

        var response = await client.GetAsync(
            $"/api/v1/client-updates/history?page=0&pageSize=10&search=canary-host&status=RolledBack&releaseId={releaseId}&overview=true");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var page = await response.Content.ReadFromJsonAsync<ClientUpdateHistoryPageDto>();
        page.Should().NotBeNull();
        page!.Total.Should().Be(1);
        var tenant = Assert.Single(page.Rollout!);
        Assert.Equal(page.Items[0].TenantId, tenant.TenantId);
        Assert.Equal((0, 0, 1), (tenant.Accepted, tenant.Updating, tenant.Attention));
        page.Items.Should().ContainSingle();
        page.Items[0].ClientHostName.Should().Be("canary-host");
        page.Items[0].ClientDisplayName.Should().Be("Canary agent");
        page.Items[0].Status.Should().Be("RolledBack");
        page.Items[0].FailureCode.Should().Be("activation_timeout");
        page.Items[0].FromVersion.Should().Be("0.4.101");
        page.Items[0].ObservedRunningVersion.Should().BeNull("the target release is not a running-version observation");
        page.Items[0].SuspendedAtUtc.Should().NotBeNull();
        page.Items[0].SuspensionReason.Should().Be("operator-review");
        page.Items[0].PolicyRevision.Should().Be(1);

        // Produce committed owner metadata through the real writer and commit guard.
        // A target release alone must never become an observed running version.
        await using var ownerServices = new ServiceCollection()
            .AddDbContext<OrchestratorDbContext>(options => options.UseNpgsql(_connectionString))
            .BuildServiceProvider();
        var owners = new ClientConnectionEpochStore(ownerServices.GetRequiredService<IServiceScopeFactory>(),
            TimeProvider.System, new OwnershipPolicy(TimeSpan.FromSeconds(30), TimeSpan.FromMinutes(5), TimeSpan.FromSeconds(10)));
        var key = new ClientKey(page.Items[0].TenantId, page.Items[0].AgentId);
        var receivedAt = DateTimeOffset.UtcNow;
        var reserved = await owners.ReserveAsync(new AdmissionRequest(key, Guid.NewGuid(), Guid.NewGuid(), 0,
            receivedAt, receivedAt.AddSeconds(30), receivedAt.AddMinutes(10),
            new PresenceMetadata("0.4.101", [], null)), CancellationToken.None);
        reserved.Disposition.Should().Be(OwnershipDisposition.Accepted);
        var observedAt = new DateTimeOffset(DateTimeOffset.UtcNow.UtcTicks / 10 * 10, TimeSpan.Zero);
        var committed = await owners.CommitAsync(reserved.Reservation!,
            new HeartbeatRequest(reserved.Reservation!.Owner, 1, observedAt), CancellationToken.None);
        committed.Disposition.Should().Be(OwnershipDisposition.Accepted);
        committed.Current!.AcceptanceGuardAtUtc.Should().NotBeNull();
        var observedPage = await client.GetFromJsonAsync<ClientUpdateHistoryPageDto>(
            $"/api/v1/client-updates/history?page=0&pageSize=10&search=canary-host&status=RolledBack&releaseId={releaseId}");
        var observed = observedPage!.Items.Should().ContainSingle().Subject;
        observed.TargetVersion.Should().Be("0.4.102");
        observed.ObservedRunningVersion.Should().Be("0.4.101");
        observed.ObservedAtUtc.Should().Be(observedAt);
        observed.PresenceActive.Should().BeTrue();

        await using (var db = new OrchestratorDbContext(_options))
        {
            var owner = await db.ClientConnectionOwners.SingleAsync(row => row.TenantId == key.TenantId && row.AgentId == key.AgentId);
            owner.PresenceExpiresAtUtc = observedAt.AddMinutes(-1);
            await db.SaveChangesAsync();
        }
        var expiredPage = await client.GetFromJsonAsync<ClientUpdateHistoryPageDto>(
            $"/api/v1/client-updates/history?page=0&pageSize=10&search=canary-host&status=RolledBack&releaseId={releaseId}");
        var lastKnown = expiredPage!.Items.Should().ContainSingle().Subject;
        lastKnown.PresenceActive.Should().BeFalse();
        lastKnown.ObservedRunningVersion.Should().Be("0.4.101");
        lastKnown.ObservedAtUtc.Should().Be(observedAt);
    }

    [Fact]
    public async Task History_RejectsUnboundedPageSizes()
    {
        using var app = await BuildAppAsync();
        var client = app.GetTestClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Test");

        var response = await client.GetAsync("/api/v1/client-updates/history?page=0&pageSize=501");

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task AgentStates_UseTheSameFriendlyHostnamePresentation()
    {
        await SeedAsync();
        using var app = await BuildAppAsync();
        var client = app.GetTestClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Test");

        var response = await client.GetAsync("/api/v1/client-updates/agent-states");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var states = await response.Content.ReadFromJsonAsync<List<AgentClientUpdateStateDto>>();
        var state = states.Should().ContainSingle().Subject;
        state.ClientHostName.Should().Be("canary-host");
        state.ClientDisplayName.Should().Be("Canary agent");
    }

    [Fact]
    public async Task ManagementPages_AreBoundedFilteredAndRetainFriendlyClientPresentation()
    {
        await SeedAsync();
        using var app = await BuildAppAsync();
        var client = app.GetTestClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Test");

        var releases = await client.GetFromJsonAsync<ClientUpdateReleasePageDto>(
            "/api/v1/client-updates/management/releases?page=0&pageSize=10&runtimeId=win-x64&enabled=true");
        releases.Should().NotBeNull();
        releases!.Total.Should().Be(1);
        releases.Items.Should().ContainSingle(release => release.Version == "0.4.102");

        var attempts = await client.GetFromJsonAsync<ClientUpdateHistoryPageDto>(
            "/api/v1/client-updates/history?page=0&pageSize=10&tenantId=87&version=0.4.102");
        attempts.Should().NotBeNull();
        attempts!.Items.Should().ContainSingle(attempt => attempt.ClientHostName == "canary-host");

        var suspended = await client.GetFromJsonAsync<AgentClientUpdateStatePageDto>(
            "/api/v1/client-updates/management/suspended?page=0&pageSize=10&tenantId=87&search=canary-host");
        suspended.Should().NotBeNull();
        suspended!.Total.Should().Be(1);
        suspended.Items.Should().ContainSingle(state => state.ClientHostName == "canary-host");

        var invalid = await client.GetAsync("/api/v1/client-updates/management/releases?page=0&pageSize=25");
        invalid.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task TenantPrereleaseSummaryPageContractAcceptsTenAndStillRejectsFive()
    {
        using var app = await BuildAppAsync();
        var client = app.GetTestClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Test");
        var supported = await client.GetAsync("/api/v1/client-updates/management/releases?page=0&pageSize=10&channel=prerelease&enabled=true");
        Assert.Equal(HttpStatusCode.OK, supported.StatusCode);
        var mismatched = await client.GetAsync("/api/v1/client-updates/management/releases?page=0&pageSize=5&channel=prerelease&enabled=true");
        Assert.Equal(HttpStatusCode.BadRequest, mismatched.StatusCode);
        var unconfirmed = await client.PostAsJsonAsync("/api/v1/client-updates/local-releases/1.2.3/delete", new { confirmedVersion = "1.2.4" });
        Assert.Equal(HttpStatusCode.BadRequest, unconfirmed.StatusCode);
        client.DefaultRequestHeaders.Authorization = null;
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/api/v1/client-updates/local-releases/1.2.3/delete-preview")).StatusCode);
    }

    private async Task<int> SeedAsync()
    {
        const int tenantId = 87;
        var agentId = Guid.NewGuid();
        await using var db = new OrchestratorDbContext(_options);
        var release = new ClientUpdateReleaseRecord
        {
            PublicId = Guid.NewGuid(),
            Revision = 1,
            RuntimeId = "win-x64",
            Version = "0.4.102",
            ArtifactKey = "win-x64/0.4.102.zip",
            Sha256 = new string('a', 64),
            SizeBytes = 42,
            ManifestJson = "{}",
            PublishedAtUtc = DateTimeOffset.UtcNow
        };
        db.Tenants.Add(new Tenant { Id = tenantId, Name = "Canary" });
        db.Agents.Add(new Agent
        {
            Id = agentId,
            TenantId = tenantId,
            Name = "Canary agent",
            DeviceInfoJson = """{"hostName":"canary-host"}"""
        });
        db.ClientUpdateReleases.Add(release);
        await db.SaveChangesAsync();
        db.ClientUpdateAttempts.Add(new ClientUpdateAttemptRecord
        {
            PublicId = Guid.NewGuid(),
            ReleaseId = release.Id,
            TenantId = tenantId,
            AgentId = agentId,
            FromVersion = "0.4.101",
            TargetVersion = release.Version,
            RuntimeId = release.RuntimeId,
            State = ClientUpdateAttemptState.RolledBack,
            AdmissionNonceHash = new string('b', 64),
            FailureCode = "activation_timeout",
            CreatedAtUtc = DateTimeOffset.UtcNow.AddMinutes(-1),
            UpdatedAtUtc = DateTimeOffset.UtcNow
        });
        db.AgentClientUpdateStates.Add(new AgentClientUpdateStateRecord
        {
            AgentId = agentId,
            TenantId = tenantId,
            SuspendedAtUtc = DateTimeOffset.UtcNow,
            SuspensionReason = "operator-review",
            PolicyRevision = 1
        });
        await db.SaveChangesAsync();
        return release.Id;
    }

    private async Task<IHost> BuildAppAsync()
    {
        var builder = Host.CreateDefaultBuilder();
        builder.ConfigureWebHost(web =>
        {
            web.UseTestServer();
            web.ConfigureServices(services =>
            {
                services.AddRouting();
                services.AddAuthentication("Test")
                    .AddScheme<AuthenticationSchemeOptions, TestAuthHandler>("Test", _ => { });
                services.AddAuthorization(options =>
                {
                    options.AddPolicy("Operator", policy => policy.RequireAuthenticatedUser());
                    options.AddPolicy("ArtifactPublisher", policy => policy.RequireAuthenticatedUser());
                });
                services.AddDbContext<OrchestratorDbContext>(options => options.UseNpgsql(_connectionString));
                services.AddSingleton<IClientArtifactsService>(_ => throw new NotSupportedException());
                services.AddSingleton<IClientUpdatePublisher>(_ => throw new NotSupportedException());
                services.AddScoped<ClientUpdateAuthorityService>();
                services.AddScoped<ClientReleaseDeletionService>();
                services.Configure<ClientArtifactsOptions>(_ => { });
                services.AddSingleton<TimeProvider>(TimeProvider.System);
            });
            web.Configure(app =>
            {
                app.UseRouting();
                app.UseAuthentication();
                app.UseAuthorization();
                app.UseEndpoints(endpoints => endpoints.MapClientUpdatesEndpoints());
            });
        });
        return await builder.StartAsync();
    }

    private sealed class TestAuthHandler(
        IOptionsMonitor<AuthenticationSchemeOptions> options,
        ILoggerFactory logger,
        UrlEncoder encoder)
        : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
    {
        protected override Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            if (!Request.Headers.ContainsKey("Authorization"))
            {
                return Task.FromResult(AuthenticateResult.Fail("Missing authorization header."));
            }

            var identity = new ClaimsIdentity([new Claim(ClaimTypes.Name, "test-admin")], Scheme.Name);
            return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(identity), Scheme.Name)));
        }
    }
}
