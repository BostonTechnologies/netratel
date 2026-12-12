using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using NetRatel.Application.Jobs;
using NetRatel.Infrastructure.Persistence;
using NetRatel.Infrastructure.Services;
using NetRatel.Shared.Contracts.Jobs;
using Xunit;

namespace NetRatel.Tests.Infrastructure;

[Collection(PostgreSqlPersistenceCollection.Name)]
public sealed class JobRetentionPostgresTests(PostgreSqlPersistenceFixture fixture)
{
    [Fact]
    public async Task MigrationStartsPausedForExistingTenantsAndPersistsIndependentRevisions()
    {
        var ct = TestContext.Current.CancellationToken;
        var connection = await fixture.CreateDatabaseAsync(ct);
        await using var db = new OrchestratorDbContext(new DbContextOptionsBuilder<OrchestratorDbContext>().UseNpgsql(connection).Options);
        var migrator = db.GetService<IMigrator>();
        await migrator.MigrateAsync("20261208064901_AddJobDetailedDescription", ct);
        // Seed the historical schema before applying the current model's additional columns.
        await db.Database.ExecuteSqlRawAsync("""
            INSERT INTO "Tenants" ("Id", "Name", "Domains", "AutoUpdate", "AutoUpdateChannel", "Version", "CreatedAtUtc", "UpdatedAtUtc")
            VALUES (51, 'A', ARRAY[]::text[], false, 'stable', 1, CURRENT_TIMESTAMP, CURRENT_TIMESTAMP),
                   (52, 'B', ARRAY[]::text[], false, 'stable', 1, CURRENT_TIMESTAMP, CURRENT_TIMESTAMP)
            """, ct);
        await migrator.MigrateAsync(cancellationToken: ct);
        var store = new JobRetentionStore(db, TimeProvider.System);
        var defaults = await store.ReadAsync(51, ct);
        Assert.Equal(new JobRetentionPolicy(0, false, new(30, 14, 365), null), defaults);
        Assert.Empty(await store.NextTenantsAsync(0, ct));

        var first = await store.SaveAsync(51, new(0, true, new(7, null, 400), "Tenant A policy"), "fixture", ct);
        var second = await store.SaveAsync(52, new(0, false, new(100, 45, null), "Tenant B policy"), "fixture", ct);
        Assert.NotNull(first);
        Assert.NotNull(second);
        Assert.Equal(1, first.Revision);
        Assert.Equal(1, second.Revision);
        Assert.Equal(new JobRetentionPeriods(7, null, 400), (await store.ReadAsync(51, ct)).Periods);
        Assert.Equal(new JobRetentionPeriods(100, 45, null), (await store.ReadAsync(52, ct)).Periods);
        Assert.Null(await store.SaveAsync(51, new(0, false, new(), "Stale draft"), "fixture", ct));
        var enabled = await store.NextTenantsAsync(0, ct);
        Assert.Equal([51], enabled);
    }

    [Fact]
    public async Task BatchesPreserveOtherTenantsActiveRunsReceiptsAndReplaySummary()
    {
        var ct = TestContext.Current.CancellationToken;
        var connection = await fixture.CreateOrchestratorDatabaseAsync(ct);
        await using var db = new OrchestratorDbContext(new DbContextOptionsBuilder<OrchestratorDbContext>().UseNpgsql(connection).Options);
        var now = DateTimeOffset.UtcNow;
        db.Tenants.AddRange(new Tenant { Id = 51, Name = "A" }, new Tenant { Id = 52, Name = "B" });
        db.Jobs.AddRange(new JobDefinition { Id = 1, Name = "Maintenance A", TenantId = 51 },
            new JobDefinition { Id = 2, Name = "Maintenance B", TenantId = 52 });
        var first = SeedRun(10, 51, 1, JobRunState.Succeeded);
        var other = SeedRun(20, 52, 2, JobRunState.Succeeded);
        var active = SeedRun(30, 51, 1, JobRunState.Running);
        var unresolved = SeedRun(40, 51, 1, JobRunState.Unknown);
        string[] retainedPayloads = ["{\"metadata\":{\"stdout\":true}}", "{\"stdout\":", "{\"stdout\":1,\"stdout\":2}"];
        for (var index = 0; index < retainedPayloads.Length; index++)
        {
            first.Activities.Add(new()
            {
                Id = 100 + index, TenantId = 51, RequestId = $"retained-task-{index}", Status = "Completed",
                CreatedAtUtc = now.AddDays(-70), CompletedAtUtc = now.AddDays(-70), ResultJson = retainedPayloads[index]
            });
        }
        db.JobRuns.AddRange(first, other, active, unresolved);
        db.Set<JobGatewayLifecycleReceiptRecord>().Add(new()
        {
            JobRunId = first.Id, JobStepRunId = 110, LifecycleSequence = 17, Version = 17, PayloadHash = new string('a', 64)
        });
        var running = new JobShadowObservationRecord
        {
            Id = Guid.NewGuid(), JobRunId = 10, JobId = 1, JobStepRunId = 110, TenantId = 51,
            SourceSystem = "akka-job-authority:10", SourceEventId = 4, RecordedAtUtc = now.AddDays(-60),
            Kind = JobObservationKind.Step, StepOrdinal = 1, StepStatus = JobStepRunState.Running, IsAuthoritative = true
        };
        var terminal = new JobShadowObservationRecord
        {
            Id = Guid.NewGuid(), JobRunId = 10, JobId = 1, JobStepRunId = 110, TenantId = 51,
            SourceSystem = "akka-job-authority:10", SourceEventId = 5, RecordedAtUtc = now.AddDays(-60),
            Kind = JobObservationKind.Step, StepOrdinal = 1, StepStatus = JobStepRunState.Succeeded, IsAuthoritative = true
        };
        db.JobShadowObservations.AddRange(running, terminal);
        await db.SaveChangesAsync(ct);
        db.ChangeTracker.Clear();

        var store = new JobRetentionStore(db, TimeProvider.System);
        Assert.NotNull(await store.SaveAsync(51, new(0, true, new(30, 14, 30), "Purge aged diagnostics"), "fixture", ct));
        var preview = await store.PreviewAsync(51, null, ct);
        Assert.Equal(new JobRetentionCounts(129, 1, 1, 1), preview.Eligible);
        await using (var competing = new OrchestratorDbContext(new DbContextOptionsBuilder<OrchestratorDbContext>().UseNpgsql(connection).Options))
        await using (var ownership = await competing.Database.BeginTransactionAsync(ct))
        {
            await competing.Database.ExecuteSqlInterpolatedAsync($"SELECT pg_advisory_xact_lock({-first.Id})", ct);
            Assert.Equal(new JobRetentionCounts(0, 0, 0, 0), await store.MaintainAsync(51, ct));
            Assert.Equal(preview.Eligible, (await store.PreviewAsync(51, null, ct)).Eligible);
        }
        var firstBatch = await store.MaintainAsync(51, ct);
        Assert.Equal(new JobRetentionCounts(128, 1, 1, 1), firstBatch);
        Assert.Equal(new JobRetentionCounts(1, 0, 0, 0), await store.MaintainAsync(51, ct));
        Assert.Null(await store.MaintainAsync(52, ct));
        Assert.NotNull((await store.StatusAsync(51, ct)).LastSuccessfulPurgeUtc);
        Assert.Equal(129, await db.JobTaskLogs.CountAsync(log => log.TenantId == 52, ct));
        Assert.Equal(129 * 2, await db.JobTaskLogs.CountAsync(log => log.TenantId == 51, ct));
        Assert.Equal(terminal.Id, (await db.JobShadowObservations.SingleAsync(ct)).Id);
        Assert.Equal(17, (await db.Set<JobGatewayLifecycleReceiptRecord>().SingleAsync(ct)).LifecycleSequence);
        var retained = await db.JobRuns.AsNoTracking().SingleAsync(row => row.Id == first.Id, ct);
        Assert.Equal((int)JobRunState.Succeeded, retained.Status);
        Assert.Null(retained.InputsJson);
        Assert.Equal("{}", retained.ProtectedExecutionJson);
        Assert.Equal("{\"metadata\":1}", (await db.JobTaskActivities.AsNoTracking().SingleAsync(row => row.Id == first.Id, ct)).ResultJson);
        Assert.Equal(retainedPayloads, await db.JobTaskActivities.AsNoTracking().Where(row => row.Id >= 100)
            .OrderBy(row => row.Id).Select(row => row.ResultJson).ToArrayAsync(ct));

        JobRunRecord SeedRun(long id, int tenant, long definition, JobRunState state)
        {
            var old = now.AddDays(-60);
            return new JobRunRecord
            {
                Id = id, TenantId = tenant, JobId = definition, Status = (int)state, CreatedAtUtc = old,
                CompletedAtUtc = state == JobRunState.Running ? null : old, InputsJson = "{}", OptionsJson = "{}",
                ProtectedExecutionJson = "{}",
                Activities = [new()
                {
                    Id = id, TenantId = tenant, RequestId = $"task-{id}", CreatedAtUtc = old,
                    CompletedAtUtc = old, Status = "Completed", ResultJson = "{\"stdout\":[\"sample\"],\"metadata\":1}",
                    Logs = Enumerable.Range(1, 129).Select(sequence => new JobTaskLogRecord
                    {
                        RequestId = $"task-{id}", TenantId = tenant, Sequence = sequence, TimestampUtc = old,
                        Message = "line", Stream = "stdout"
                    }).ToList()
                }]
            };
        }
    }
}
