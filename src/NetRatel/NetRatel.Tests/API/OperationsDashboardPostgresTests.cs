using System.Collections.Immutable;
using System.Security.Claims;
using System.Text.Json;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using NetRatel.API.Services.Dashboard;
using NetRatel.API.Services.Monitoring;
using NetRatel.Application.Presence;
using NetRatel.Infrastructure.Identity.Authorization;
using NetRatel.Infrastructure.Persistence;
using NetRatel.Infrastructure.Services;
using NetRatel.Shared.Contracts.Monitoring;
using NetRatel.Shared.Contracts.Access;
using NetRatel.Shared.Contracts.Sensors;
using NetRatel.Tests.Infrastructure;
using Xunit;

namespace NetRatel.Tests.API;

[Collection(PostgreSqlPersistenceCollection.Name)]
public sealed class OperationsDashboardPostgresTests(PostgreSqlPersistenceFixture fixture)
{
    [Fact]
    public async Task Tenant_totals_include_acknowledged_alerts_beyond_the_page_and_presence_obeys_authority_expiry()
    {
        var connection = await fixture.CreateDatabaseAsync();
        var now = DateTimeOffset.UtcNow;
        var clock = new DashboardClock(now);
        await using var provider = new ServiceCollection().AddLogging().AddSingleton<TimeProvider>(clock)
            .AddSingleton(new OwnershipPolicy(TimeSpan.FromSeconds(30), TimeSpan.FromMinutes(10), TimeSpan.FromSeconds(10)))
            .AddDbContext<OrchestratorDbContext>(options => options.UseNpgsql(connection))
            .AddNetRatelClientServicesPersistence().BuildServiceProvider();
        var ids = Enumerable.Range(0, 30).Select(_ => Guid.NewGuid()).ToArray();
        await using (var scope = provider.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<OrchestratorDbContext>();
            await db.Database.MigrateAsync();
            db.Tenants.AddRange(new Tenant { Id = 1, Name = "Example dashboard" }, new Tenant { Id = 2, Name = "Excluded tenant" });
            db.Agents.AddRange(ids.Select((id, index) => new Agent { Id = id, TenantId = 1, Name = $"Client {index}", CreatedAtUtc = now,
                DeviceInfoJson = JsonSerializer.Serialize(new { hostName = $"host-{index}", ipAddress = $"192.0.2.{index + 1}" }) }));
            db.Agents.Add(new() { Id = Guid.NewGuid(), TenantId = 1, Name = "Deleted client", CreatedAtUtc = now, DeletedAtUtc = now });
            db.Agents.Add(new() { Id = Guid.NewGuid(), TenantId = 2, Name = "Other tenant", CreatedAtUtc = now });
            for (var index = 0; index < 28; index++) db.MonitoringSeries.Add(Series(1, ids[index], now,
                index == 0 ? MonitoringSeverity.Critical : MonitoringSeverity.Warning,
                index == 27 ? MonitoringPhase.Recovering : MonitoringPhase.Firing,
                acknowledged: index is 0 or 1, suppressed: index == 2, unknown: index == 27));
            db.MonitoringSeries.Add(Series(1, ids[0], now, MonitoringSeverity.Information));
            db.MonitoringSeries.Add(Series(1, ids[28], now, MonitoringSeverity.Warning, MonitoringPhase.Pending, active: false));
            db.MonitoringSeries.Add(Series(1, ids[29], now, MonitoringSeverity.Warning, MonitoringPhase.Healthy, active: false, unknown: true));
            db.MonitoringSeries.Add(Series(2, Guid.NewGuid(), now, MonitoringSeverity.Critical));
            var job = new JobDefinition { Id = 1, TenantId = 1, Name = "Inventory", CreatedAtUtc = now, UpdatedAtUtc = now };
            db.Jobs.Add(job);
            db.JobRuns.AddRange(Enumerable.Range(1, 8).Select(index => new JobRunRecord { Id = index, JobId = job.Id, TenantId = 1,
                AgentId = ids[0], CreatedAtUtc = now.AddSeconds(index), Status = 2 }));
            db.JobRuns.Add(new() { Id = 9, JobId = job.Id, TenantId = 2, AgentId = ids[0], CreatedAtUtc = now.AddMinutes(1), Status = 2 });
            await db.SaveChangesAsync();
        }
        var ownership = provider.GetRequiredService<IClientConnectionEpochStore>();
        // PostgreSQL checks admission against its wall clock. Seed timestamps
        // can be older by the time the isolated schema finishes migrating.
        var admissionAt = DateTimeOffset.UtcNow;
        clock.Advance(admissionAt - now);
        for (var index = 0; index < 3; index++)
        {
            var admission = await ownership.ReserveAsync(new(new(1, ids[index]), Guid.NewGuid(), Guid.NewGuid(), 0,
                admissionAt, admissionAt.AddSeconds(30), admissionAt.AddMinutes(index == 2 ? 1 : 10), new("dashboard-fixture", ["presence"], null)), default);
            admission.Disposition.Should().Be(OwnershipDisposition.Accepted);
            var reservation = admission.Reservation!;
            (await ownership.CommitAsync(reservation, new(reservation.Owner, 1, admissionAt), default)).Disposition.Should().Be(OwnershipDisposition.Accepted);
        }
        clock.Advance(TimeSpan.FromMinutes(2));
        var scopes = provider.GetRequiredService<IServiceScopeFactory>();
        var service = new OperationsDashboardService(new JobsAccess(), scopes, clock);
        var first = await service.ReadAsync(1, 0, 25, new(), default);
        var second = await service.ReadAsync(1, 1, 25, new(), default);
        first.OnlineClients.Should().Be(2); first.OfflineClients.Should().Be(28);
        first.ActiveOccurrences.Should().Be(29); first.FiringClients.Should().Be(27); first.AlertingClients.Should().Be(28);
        first.PendingSeries.Should().Be(1); first.UnknownSeries.Should().Be(2); first.SuppressedOccurrences.Should().Be(1);
        first.Clients.Should().HaveCount(25); second.Clients.Should().HaveCount(3);
        second.ActiveOccurrences.Should().Be(first.ActiveOccurrences); second.FiringClients.Should().Be(first.FiringClients);
        first.Clients.Select(client => client.AgentId).Intersect(second.Clients.Select(client => client.AgentId)).Should().BeEmpty();
        var highest = first.Clients[0];
        highest.AgentId.Should().Be(ids[0]); highest.HighestSeverity.Should().Be(MonitoringSeverity.Critical);
        highest.ActiveOccurrences.Should().Be(2); highest.AcknowledgedOccurrences.Should().Be(1);
        highest.Identity.DisplayName.Should().Be("Client 0"); highest.Identity.Hostname.Should().Be("host-0");
        first.Clients.Concat(second.Clients).Sum(client => client.ActiveOccurrences).Should().Be(first.ActiveOccurrences);
        await using (var scope = provider.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<OrchestratorDbContext>();
            db.MonitoringSeries.Add(Series(1, Guid.Empty, now, MonitoringSeverity.Critical,
                offlineClients: [ids[0], ids[29]]));
            await db.SaveChangesAsync();
        }
        var grouped = await service.ReadAsync(1, 0, 50, new(), default);
        grouped.ActiveOccurrences.Should().Be(first.ActiveOccurrences + 1);
        grouped.FiringClients.Should().Be(first.FiringClients + 1); // Existing alerting client is counted once across both kinds.
        grouped.AlertingClients.Should().Be(first.AlertingClients + 1);
        grouped.Clients.Should().NotContain(client => client.AgentId == Guid.Empty);
        grouped.Clients.Single(client => client.AgentId == ids[0]).ActiveOccurrences.Should().Be(3);
        grouped.Clients.Single(client => client.AgentId == ids[29]).ActiveOccurrences.Should().Be(1);
        var scoped = await new OperationsDashboardService(new ScopedAccess(ids[..3]), scopes, clock).ReadAsync(1, 0, 2, new(), default);
        scoped.OnlineClients.Should().Be(2);
        scoped.OfflineClients.Should().Be(1);
        scoped.ActiveOccurrences.Should().Be(5);
        scoped.FiringClients.Should().Be(3);
        scoped.AlertingClients.Should().Be(3);
        scoped.Clients.Should().HaveCount(2).And.OnlyContain(row => ids.Take(3).Contains(row.AgentId));
        scoped.Clients.Single(row => row.AgentId == ids[0]).ActiveOccurrences.Should().Be(3);
        scoped.CanReadJobs.Should().BeFalse();
        var sensorId = Guid.NewGuid();
        await using (var scope = provider.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<OrchestratorDbContext>();
            var excluded = Guid.NewGuid();
            db.Sensors.AddRange(
                new SensorDefinitionRecord
                {
                    TenantId = 1, SensorId = sensorId, Name = "Example sensor", SettingsJson = "{}",
                    Revision = 1, SchemaVersion = 1, Kind = SensorKind.Http, SourceKind = SensorSourceKind.Server,
                    CreatedAtUtc = now, UpdatedAtUtc = now
                },
                new SensorDefinitionRecord
                {
                    TenantId = 1, SensorId = excluded, Name = "Excluded sensor", SettingsJson = "{}",
                    Revision = 1, SchemaVersion = 1, Kind = SensorKind.Http, SourceKind = SensorSourceKind.Server,
                    CreatedAtUtc = now, UpdatedAtUtc = now
                });
            db.MonitoringSeries.AddRange(Series(1, ids[29], now, MonitoringSeverity.Warning, sensorId: sensorId),
                Series(1, ids[29], now, MonitoringSeverity.Critical, sensorId: excluded));
            await db.SaveChangesAsync();
        }
        var withSensor = await new OperationsDashboardService(new ScopedAccess(ids[..3], sensorId: sensorId), scopes, clock)
            .ReadAsync(1, 0, 25, new(), default);
        withSensor.ActiveOccurrences.Should().Be(6);
        withSensor.SensorAlerts.Should().ContainSingle().Which.Name.Should().Be("Example sensor");
        withSensor.Clients.Should().NotContain(row => row.AgentId == ids[29]);
        var administrator = await service.ReadAsync(1, 0, 50, new(), default);
        administrator.ActiveOccurrences.Should().Be(grouped.ActiveOccurrences + 2);
        administrator.SensorAlerts.Select(alert => alert.Name).Should().Contain(["Example sensor", "Excluded sensor"]);
        withSensor.Clients.Sum(row => row.AcknowledgedOccurrences).Should().Be(2);
        var restrictedPage = await new OperationsDashboardService(new ScopedAccess(ids[..3], sensorId: sensorId), scopes, clock)
            .ReadAsync(1, 1, 2, new(), default);
        restrictedPage.ActiveOccurrences.Should().Be(withSensor.ActiveOccurrences);
        ids[..3].Should().Contain(Assert.Single(restrictedPage.Clients).AgentId);
        var clientOnly = await new OperationsDashboardService(new ScopedAccess(ids[..3], alerts: false), scopes, clock)
            .ReadAsync(1, 0, 25, new(), default);
        clientOnly.CanReadClients.Should().BeTrue();
        clientOnly.CanReadAlerts.Should().BeFalse();
        clientOnly.Clients.Should().BeEmpty();
        var jobs = await new OperationsRecentJobsService(new JobsAccess(), provider.GetRequiredService<IServiceScopeFactory>()).ReadAsync(1, new(), default);
        jobs.Should().HaveCount(6); jobs.Select(job => job.RunId).Should().Equal(8, 7, 6, 5, 4, 3);
        jobs.Should().OnlyContain(job => job.JobName == "Inventory" && job.ClientIdentity!.DisplayName == "Client 0");
    }

    [Fact]
    public async Task Recent_runs_keep_retired_job_names_only_in_the_original_tenant()
    {
        var connection = await fixture.CreateDatabaseAsync();
        var now = DateTimeOffset.UtcNow;
        await using var provider = new ServiceCollection()
            .AddDbContext<OrchestratorDbContext>(options => options.UseNpgsql(connection)).BuildServiceProvider();
        await using (var scope = provider.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<OrchestratorDbContext>();
            await db.Database.MigrateAsync();
            db.Tenants.AddRange(new Tenant { Id = 1, Name = "Owned tenant" }, new Tenant { Id = 2, Name = "Other tenant" });
            db.Jobs.AddRange(
                new JobDefinition { Id = 1, TenantId = 1, Name = "Retained inventory", CreatedAtUtc = now, UpdatedAtUtc = now },
                new JobDefinition { Id = 2, TenantId = 2, Name = "Private other tenant job", CreatedAtUtc = now, UpdatedAtUtc = now },
                new JobDefinition { Id = 3, TenantId = 1, Name = "Current inventory", CreatedAtUtc = now, UpdatedAtUtc = now });
            db.JobRuns.AddRange(
                new JobRunRecord { Id = 1, JobId = 1, TenantId = 1, CreatedAtUtc = now, Status = 2 },
                new JobRunRecord { Id = 2, JobId = 2, TenantId = 1, CreatedAtUtc = now.AddSeconds(1), Status = 2 },
                new JobRunRecord { Id = 3, JobId = 1, TenantId = 2, CreatedAtUtc = now.AddSeconds(2), Status = 2 },
                new JobRunRecord { Id = 4, JobId = 1, TenantId = 1, ParentRunId = 1,
                    AgentId = Guid.NewGuid(), CreatedAtUtc = now.AddSeconds(3), Status = 2 },
                new JobRunRecord { Id = 5, JobId = 3, TenantId = 1, CreatedAtUtc = now.AddSeconds(4), Status = 2 });
            await db.SaveChangesAsync();
            (await new JobDefinitionService(db).DeleteAsync(1)).Should().NotBeNull();
        }

        var rows = await new OperationsRecentJobsService(new JobsAccess(), provider.GetRequiredService<IServiceScopeFactory>())
            .ReadAsync(1, new(), default);
        rows.Select(row => row.RunId).Should().Equal(5, 2, 1);
        rows.Single(row => row.RunId == 1).JobName.Should().Be("Retained inventory");
        rows.Single(row => row.RunId == 2).JobName.Should().Be("Job unavailable");

        var reader = await new OperationsRecentJobsService(new JobsAccess(canManage: false), provider.GetRequiredService<IServiceScopeFactory>())
            .ReadAsync(1, new(), default);
        reader.Should().ContainSingle().Which.JobName.Should().Be("Current inventory");
    }

    [Fact]
    public async Task Unauthorized_tenant_and_unbounded_page_are_rejected_before_database_access()
    {
        using var provider = new ServiceCollection().BuildServiceProvider();
        var service = new OperationsDashboardService(new JobsAccess(), provider.GetRequiredService<IServiceScopeFactory>(), TimeProvider.System);
        var denied = await Assert.ThrowsAsync<MonitoringApiException>(() => service.ReadAsync(2, 0, 25, new(), default));
        denied.StatusCode.Should().Be(403);
        var invalid = await Assert.ThrowsAsync<MonitoringApiException>(() => service.ReadAsync(1, 0, 51, new(), default));
        invalid.StatusCode.Should().Be(400);
        var jobs = new OperationsRecentJobsService(new JobsAccess(), provider.GetRequiredService<IServiceScopeFactory>());
        var jobsDenied = await Assert.ThrowsAsync<MonitoringApiException>(() => jobs.ReadAsync(2, new(), default));
        jobsDenied.StatusCode.Should().Be(403);
        (await Assert.ThrowsAsync<MonitoringApiException>(() => jobs.ReadAsync(0, new(), default))).StatusCode.Should().Be(400);
    }

    private static MonitoringSeriesRecord Series(int tenantId, Guid agentId, DateTimeOffset now,
        MonitoringSeverity severity, MonitoringPhase phase = MonitoringPhase.Firing, bool acknowledged = false,
        bool suppressed = false, bool unknown = false, bool active = true, IReadOnlyList<Guid>? offlineClients = null, Guid? sensorId = null)
    {
        var ruleId = sensorId ?? Guid.NewGuid(); var occurrenceId = Guid.NewGuid();
        var resource = sensorId.HasValue ? "sensor:fixture" : offlineClients is null ? "cpu" : MonitoringOfflinePresentation.ResourceKey;
        var key = new MonitoringSeriesKey(tenantId, ruleId, agentId, resource);
        var rule = new MonitoringRuleDto(tenantId, ruleId, 1, 1, "Controlled CPU", true, severity,
            new(MonitoringTargetMode.Selected, offlineClients?.ToImmutableArray() ?? [agentId], []), new(MonitoringMetricKind.CpuUsagePercent, MonitoringNumericUnit.Percent, 80, 70, null, null, []),
            TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(30), TimeSpan.FromMinutes(2), AlertIfOffline: offlineClients is not null);
        var evidence = new MonitoringEvidenceDto(new(1, 1), Guid.NewGuid(), now, now,
            unknown ? MonitoringEvidenceQuality.Unknown : MonitoringEvidenceQuality.Fresh, MonitoringClassification.Breach, offlineClients?.Count ?? 90, 1, null,
            OfflineSummary: offlineClients is null ? null : new(offlineClients.Count, offlineClients.Count, string.Join(", ", offlineClients), false));
        var occurrence = new MonitoringOccurrenceDto(occurrenceId, Guid.NewGuid(), now, now, rule, evidence,
            MonitoringFlowDispatchDisposition.NoFlowSelected, acknowledged ? Guid.NewGuid() : null, acknowledged ? now : null);
        var state = new MonitoringSeriesState(key, 1, 1, phase, evidence.Quality, LatestEvidence: evidence,
            Occurrence: active ? occurrence : null, Suppressed: suppressed, ApplicableBypassIds: [], OfflineAgentIds: offlineClients?.ToImmutableArray() ?? default);
        return new() { TenantId = tenantId, RuleId = ruleId, AgentId = agentId, ResourceKey = resource, StateRevision = 1,
            Phase = phase, EvidenceQuality = evidence.Quality, ActiveOccurrenceId = active ? occurrenceId : null,
            Acknowledged = acknowledged, Suppressed = suppressed, StateJson = JsonSerializer.Serialize(state), UpdatedAtUtc = now };
    }

    private sealed class DashboardClock(DateTimeOffset now) : TimeProvider
    {
        private DateTimeOffset _now = now;
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan elapsed) => _now += elapsed;
    }

    private sealed class ScopedAccess(Guid[] clients, bool alerts = true, Guid? sensorId = null) : IEffectiveAccessService
    {
        public Task<bool> AuthorizeAsync(ClaimsPrincipal principal, string permission, int? tenantId, CancellationToken ct = default) =>
            Task.FromResult(false);
        public Task<Guid[]?> GetAuthorizedResourceIdsAsync(ClaimsPrincipal principal, string permission, int tenantId,
            AccessResourceKind kind, CancellationToken ct = default) =>
            Task.FromResult<Guid[]?>(tenantId != 1 ? [] : kind switch
            {
                AccessResourceKind.Client when permission == NetRatelPermissions.ClientRead ||
                    alerts && permission == NetRatelPermissions.AlertRead => clients,
                AccessResourceKind.Sensor when sensorId is { } sensor &&
                    permission is NetRatelPermissions.SensorRead or NetRatelPermissions.AlertRead => [sensor],
                _ => []
            });
        public Task<EffectiveAccessSnapshot> GetSnapshotAsync(ClaimsPrincipal principal, int? tenantId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<int[]?> GetAuthorizedTenantIdsAsync(ClaimsPrincipal principal, string permission, CancellationToken ct = default) => throw new NotSupportedException();
        public Task ReconcileBuiltInRolesAsync(CancellationToken ct = default) => Task.CompletedTask;
    }

    private sealed class JobsAccess(bool canManage = true) : IEffectiveAccessService
    {
        public Task<bool> AuthorizeAsync(ClaimsPrincipal principal, string permission, int? tenantId, CancellationToken cancellationToken = default) =>
            Task.FromResult(tenantId == 1 && (canManage
                ? permission is NetRatelPermissions.MonitoringRead or NetRatelPermissions.JobManagement or NetRatelPermissions.ClientRead or
                    NetRatelPermissions.AlertRead or NetRatelPermissions.SensorRead
                : permission == NetRatelPermissions.JobRead));
        public Task<EffectiveAccessSnapshot> GetSnapshotAsync(ClaimsPrincipal principal, int? tenantId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<int[]?> GetAuthorizedTenantIdsAsync(ClaimsPrincipal principal, string permission, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task ReconcileBuiltInRolesAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
    }
}
