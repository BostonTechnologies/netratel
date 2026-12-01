using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Options;
using NetRatel.API.Endpoints;
using NetRatel.API.Endpoints.Client;
using NetRatel.API.Middleware;
using NetRatel.API.Services;
using NetRatel.Application.Events;
using NetRatel.Infrastructure;
using NetRatel.Infrastructure.Identity;
using NetRatel.Infrastructure.Persistence;
using NetRatel.Shared.Contracts.SoftwareInventory;
using Npgsql;
using Testcontainers.PostgreSql;
using Xunit;

namespace NetRatel.Tests.API;

public sealed class SoftwareInventoryCapacityPostgresTests
{
    private const int TenantId = 7;
    private const string WorkRoute = "/api/v2/agent/software-inventory/work";
    internal static readonly Guid AgentId = Guid.Parse("eb23e162-d184-438a-a16b-31faf9c9c1ef");

    [Fact]
    public void Explicit_pool_settings_take_precedence_and_budget_counts_rolling_overlap()
    {
        var settings = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ConnectionStrings:NetRatelDb"] = "Host=pg.example;Database=netratel;Maximum Pool Size=8;Timeout=7",
            ["Database:MaxPoolSize"] = "20",
            ["Database:CheckoutTimeoutSeconds"] = "5",
            ["Database:ConnectionBudget:MaxConnections"] = "50",
            ["Database:ConnectionBudget:ApiReplicas"] = "2",
            ["Database:ConnectionBudget:RollingOverlap"] = "1"
        }).Build();
        var database = NetRatelDatabaseConfigurationResolver.Resolve(settings);
        Assert.Equal(8, database.MaxPoolSize);
        Assert.Equal(7, database.CheckoutTimeoutSeconds);
        Assert.Equal(44L, database.AllocatedConnections);
        settings["Database:ConnectionBudget:MaxConnections"] = "40";
        Assert.Throws<InvalidOperationException>(() => NetRatelDatabaseConfigurationResolver.Resolve(settings));
    }

    [Fact]
    public async Task Server_and_pool_exhaustion_return_distinct_correlated_responses_and_recover()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var postgres = new PostgreSqlBuilder("postgres:16-alpine")
            .WithTmpfsMount("/var/lib/postgresql/data")
            .WithCommand("-c", "max_connections=8", "-c", "superuser_reserved_connections=2")
            .Build();
        await postgres.StartAsync(ct);
        var adminConnection = new NpgsqlConnectionStringBuilder(postgres.GetConnectionString()) { Pooling = false };
        await using var admin = new NpgsqlConnection(adminConnection.ConnectionString);
        await admin.OpenAsync(ct);
        await SeedAsync(admin, ct);

        var applicationConnection = new NpgsqlConnectionStringBuilder(adminConnection.ConnectionString)
        {
            Username = "inventory_fixture", Password = "inventory-test-role", Pooling = true, MaxPoolSize = 2, Timeout = 1
        };
        await using var app = await StartAsync(applicationConnection.ConnectionString, ct);
        using var http = app.GetTestClient();
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Fixture");
        var recorder = app.Services.GetRequiredService<Events>();
        var logger = app.Services.GetRequiredService<AvailabilityLogs>();
        var providerLogs = app.Services.GetRequiredService<ProviderOutageLogs>();
        var fillers = new List<NpgsqlConnection>();
        try
        {
            applicationConnection.Pooling = false;
            for (var index = 0; index < 5; index++)
            {
                var connection = new NpgsqlConnection(applicationConnection.ConnectionString);
                fillers.Add(connection);
                await connection.OpenAsync(ct);
            }

            using (var check = new NpgsqlCommand("SELECT current_setting('max_connections')", admin))
                Assert.Equal("8", await check.ExecuteScalarAsync(ct));
            for (var index = 0; index < 4; index++)
                await AssertOverloadAsync(http, "database_server_connections_exhausted", ct);
            Assert.Equal(1, logger.Messages.Count);
            Assert.Equal(HttpStatusCode.OK, (await http.GetAsync("/health/live", ct)).StatusCode);
            Assert.Equal(HttpStatusCode.ServiceUnavailable, (await http.GetAsync("/health/ready", ct)).StatusCode);
            await fillers[^1].DisposeAsync();
            fillers.RemoveAt(fillers.Count - 1);
            Assert.Equal(HttpStatusCode.OK, (await http.GetAsync("/health/ready", ct)).StatusCode);
            Assert.Contains(logger.Messages, message => message.Contains("probe_succeeded") && message.Contains("count=4"));
            await AssertIdleAsync(http, ct);
        }
        finally
        {
            foreach (var connection in fillers) await connection.DisposeAsync();
        }

        await using (var held = app.Services.CreateAsyncScope())
        {
            var appDb = held.ServiceProvider.GetRequiredService<OrchestratorDbContext>();
            var identity = held.ServiceProvider.GetRequiredService<NetRatelIdentityDbContext>();
            await appDb.Database.OpenConnectionAsync(ct);
            await identity.Database.OpenConnectionAsync(ct);
            var admission = app.Services.GetRequiredService<SoftwareInventoryAdmission>();
            using (var permit = admission.TryEnter(TenantId, "work"))
            {
                Assert.NotNull(permit);
                using var response = await http.PostAsync(WorkRoute, null, ct);
                Assert.Equal(HttpStatusCode.TooManyRequests, response.StatusCode);
                Assert.Equal(TimeSpan.FromSeconds(3), response.Headers.RetryAfter?.Delta);
            }
            await AssertOverloadAsync(http, "database_pool_checkout_exhausted", ct);
        }
        await AssertIdleAsync(http, ct);
        Assert.Equal(0, recorder.IndependentWrites);
        Assert.Equal(0, providerLogs.RawFailures);
        using (var revoke = new NpgsqlCommand("UPDATE \"Agents\" SET \"IsEnabled\"=false", admin))
            await revoke.ExecuteNonQueryAsync(ct);
        Assert.Equal(HttpStatusCode.Forbidden, (await http.PostAsync(WorkRoute, null, ct)).StatusCode);
    }

    private static async Task AssertOverloadAsync(HttpClient http, string code, CancellationToken ct)
    {
        using var response = await http.PostAsync(WorkRoute, null, ct);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Equal(TimeSpan.FromSeconds(5), response.Headers.RetryAfter?.Delta);
        var body = await response.Content.ReadAsStringAsync(ct);
        Assert.Contains(code, body);
        Assert.Contains("capacity-fixture", body);
        Assert.DoesNotContain("inventory_fixture", body);
        Assert.DoesNotContain("too many clients", body);
    }

    private static async Task AssertIdleAsync(HttpClient http, CancellationToken ct)
    {
        using var response = await http.PostAsync(WorkRoute, null, ct);
        response.EnsureSuccessStatusCode();
        var work = await response.Content.ReadFromJsonAsync<SoftwareScanWork>(cancellationToken: ct);
        Assert.NotNull(work);
        Assert.Null(work.CollectionId);
        Assert.Equal(300, work.NextPollAfterSeconds);
    }

    private static async Task SeedAsync(NpgsqlConnection admin, CancellationToken ct)
    {
        var options = new DbContextOptionsBuilder<OrchestratorDbContext>().UseNpgsql(admin).Options;
        await using var db = new OrchestratorDbContext(options);
        await db.Database.MigrateAsync(ct);
        db.AddRange(new Tenant { Id = TenantId, Name = "Example" }, new Agent { Id = AgentId, TenantId = TenantId, Name = "Example agent" },
            new SoftwareInventoryPolicyRecord { TenantId = TenantId, Enabled = false, Interval = 1, Unit = "weeks" });
        await db.SaveChangesAsync(ct);
        using var role = new NpgsqlCommand("""
            CREATE ROLE inventory_fixture LOGIN PASSWORD 'inventory-test-role';
            GRANT USAGE ON SCHEMA public TO inventory_fixture;
            GRANT SELECT ON ALL TABLES IN SCHEMA public TO inventory_fixture;
            """, admin);
        await role.ExecuteNonQueryAsync(ct);
    }

    internal static async Task<WebApplication> StartAsync(string connectionString, CancellationToken ct)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Configuration["ConnectionStrings:NetRatelDb"] = connectionString;
        builder.Services.AddNetRatelInfrastructure(builder.Configuration);
        // This fixture controls every connection through HTTP or the explicit capacity holders.
        builder.Services.RemoveAll<IHostedService>();
        builder.Services.AddSingleton<TimeProvider>(TimeProvider.System);
        builder.Services.AddAuthentication("Fixture")
            .AddScheme<AuthenticationSchemeOptions, FixtureAuthentication>("Fixture", _ => { });
        builder.Services.AddAuthorization(options =>
        {
            foreach (var policy in new[] { "TelemetryReader", "ClientManager", "TenantAdministrator", "SoftwareInventoryDiscovery", "AgentGatewayAccess", "HealthRead" })
                options.AddPolicy(policy, policy => policy.RequireAuthenticatedUser());
        });
        builder.Services.AddSingleton<Events>();
        builder.Services.AddSingleton<IEventRecorder>(services => services.GetRequiredService<Events>());
        builder.Services.AddSingleton<ICorrelationContext, Correlation>();
        builder.Services.AddSingleton<AvailabilityLogs>();
        builder.Services.AddSingleton<ProviderOutageLogs>();
        builder.Services.AddSingleton<ILoggerProvider>(services => services.GetRequiredService<ProviderOutageLogs>());
        builder.Services.AddSingleton<ILogger<ExceptionNotificationMiddleware>>(services => services.GetRequiredService<AvailabilityLogs>());
        builder.Services.AddSingleton<DatabaseAvailabilityTelemetry>();
        builder.Services.AddScoped<SoftwareInventoryService>();
        builder.Services.AddSingleton<SoftwareInventoryAdmission>();
        builder.Services.AddHealthChecks().AddCheck<DatabaseReadinessCheck>("postgresql");
        var app = builder.Build();
        app.UseMiddleware<ExceptionNotificationMiddleware>();
        app.UseAuthentication();
        app.UseAuthorization();
        app.MapSoftwareInventoryEndpoints();
        app.MapHealthEndpoints();
        await app.StartAsync(ct);
        return app;
    }

    private sealed class FixtureAuthentication(IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder)
        : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
    {
        protected override Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            var identity = new ClaimsIdentity([
                new("role", "agent"), new("scope", "netratel:connect"), new("tenant_id", TenantId.ToString()),
                new("agent_id", AgentId.ToString()), new("sub", AgentId.ToString())
            ], Scheme.Name);
            return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(identity), Scheme.Name)));
        }
    }

    private sealed class Correlation : ICorrelationContext
    {
        public string Current => "capacity-fixture";
        public string GetOrCreate() => Current;
    }

    private sealed class Events : IEventRecorder
    {
        public int IndependentWrites { get; private set; }
        public Task RecordAsync(DomainEvent domainEvent, CancellationToken ct = default) => Task.CompletedTask;
        public Task RecordIndependentAsync(DomainEvent domainEvent, CancellationToken ct = default)
        {
            IndependentWrites++;
            throw new InvalidOperationException("Independent recorder failure fixture");
        }
    }

    private sealed class AvailabilityLogs : ILogger<ExceptionNotificationMiddleware>
    {
        public List<string> Messages { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel level, EventId id, TState state, Exception? error, Func<TState, Exception?, string> format) =>
            Messages.Add(format(state, error));
    }

    private sealed class ProviderOutageLogs : ILoggerProvider
    {
        private int _failures;
        public int RawFailures => Volatile.Read(ref _failures);
        public ILogger CreateLogger(string categoryName) => categoryName.StartsWith("Microsoft.EntityFrameworkCore.", StringComparison.Ordinal)
            ? new ProviderLogger(this) : NullLogger.Instance;
        public void Dispose() { /* The fixture owns no external resources. */ }

        private sealed class ProviderLogger(ProviderOutageLogs owner) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
            public bool IsEnabled(LogLevel logLevel) => true;
            public void Log<TState>(LogLevel level, EventId id, TState state, Exception? error, Func<TState, Exception?, string> format)
            {
                if (id == RelationalEventId.ConnectionError || (error is not null && DatabaseExceptionClassifier.ClassifyRequestFailure(error).HasValue))
                    Interlocked.Increment(ref owner._failures);
            }
        }
    }
}
