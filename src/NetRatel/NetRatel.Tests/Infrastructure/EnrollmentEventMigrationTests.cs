using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using NetRatel.Infrastructure.Persistence;
using Xunit;

namespace NetRatel.Tests.Infrastructure;

[Collection(PostgreSqlPersistenceCollection.Name)]
public sealed class EnrollmentEventMigrationTests(PostgreSqlPersistenceFixture postgres)
{
    [Fact]
    public async Task Migrating_before_first_enrollment_and_reapplying_preserves_existing_events()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var db = new OrchestratorDbContext(new DbContextOptionsBuilder<OrchestratorDbContext>()
            .UseNpgsql(await postgres.CreateDatabaseAsync(ct)).Options);
        const string prior = "20261219111943_AddTenantRemoteSupportExtensions";
        var migrator = db.GetService<IMigrator>();
        await migrator.MigrateAsync(prior, ct);
        await db.Database.MigrateAsync(ct);

        var entry = new AgentTokenEvent
        {
            Id = Guid.NewGuid(), TenantId = 1, AgentId = Guid.NewGuid(),
            EventType = "TokenIssued", CreatedAtUtc = DateTimeOffset.UtcNow
        };
        db.AgentTokenEvents.Add(entry);
        await db.SaveChangesAsync(ct);
        db.ChangeTracker.Clear();

        await migrator.MigrateAsync(prior, ct);
        Assert.Equal(entry.Id, await db.AgentTokenEvents.Select(e => e.Id).SingleAsync(ct));
        await db.Database.MigrateAsync(ct);
        Assert.Equal(entry.Id, await db.AgentTokenEvents.Select(e => e.Id).SingleAsync(ct));
        Assert.True(await db.Database.SqlQuery<bool>($"""
            SELECT to_regclass('"IX_AgentTokenEvents_TenantId_AgentId_CreatedAtUtc"') IS NOT NULL AS "Value"
            """).SingleAsync(ct));
    }
}
