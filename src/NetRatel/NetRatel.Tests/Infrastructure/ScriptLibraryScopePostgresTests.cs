using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using NetRatel.Application.Scripts;
using NetRatel.Infrastructure.Persistence;
using NetRatel.Infrastructure.Services;
using Npgsql;
using Xunit;

namespace NetRatel.Tests.Infrastructure;

[Collection(PostgreSqlPersistenceCollection.Name)]
public sealed class ScriptLibraryScopePostgresTests(PostgreSqlPersistenceFixture postgres)
{
    [Fact]
    public async Task Upgrade_preserves_source_identity_revision_and_job_references()
    {
        var ct = TestContext.Current.CancellationToken;
        var connection = await postgres.CreateDatabaseAsync(ct);
        await using var db = new OrchestratorDbContext(new DbContextOptionsBuilder<OrchestratorDbContext>().UseNpgsql(connection).Options);
        var migrator = db.GetService<IMigrator>();
        const string previous = "20261205120000_AddRemoteSupportV3RelayEdges";
        await migrator.MigrateAsync(previous, ct);
        await db.Database.ExecuteSqlRawAsync("""
            INSERT INTO "Tenants" ("Id", "Name", "Domains", "AutoUpdate", "AutoUpdateChannel", "Version", "CreatedAtUtc", "UpdatedAtUtc")
            VALUES (7, 'Fixture tenant', ARRAY[]::text[], false, 'stable', 1, now(), now());
            INSERT INTO "Scripts" ("Id", "Name", "FolderPath", "Description", "Content", "ManifestJson", "ScriptType", "CreatedAtUtc", "UpdatedAtUtc", "SourceRevision")
            VALUES (51, 'Disk report', '/Linux/', 'Tenant diagnostics', 'printf ''fixture''', '{{"params":[]}}', 'Bash', now(), now(), 4);
            INSERT INTO "Jobs" ("Id", "TenantId", "Name", "FolderPath", "ClientIdentity", "ScheduleActivation", "ScheduleRevision", "CreatedAtUtc", "UpdatedAtUtc")
            VALUES (71, 7, 'Daily report', '/Ops/', '', 0, 0, now(), now());
            INSERT INTO "JobSteps" ("Id", "JobId", "Ordinal", "Type", "ScriptId", "Enabled") VALUES (81, 71, 1, 1, 51, true);
            """, ct);

        await migrator.MigrateAsync(cancellationToken: ct);
        var scripts = new ScriptService(db);
        var source = await scripts.GetLibraryScriptAsync(51, ScriptLibraryQuery.Shared, ct);
        Assert.NotNull(source);
        Assert.Null(source.TenantId);
        Assert.Equal(4, source.SourceRevision);
        Assert.Equal("/Linux/", source.FolderPath);
        Assert.Equal("printf 'fixture'", source.Content);
        Assert.Equal("{\"params\":[]}", source.ManifestJson);
        Assert.Equal(51, (await db.JobSteps.SingleAsync(step => step.Id == 81, ct)).ScriptId);

        var copy = await scripts.CopySharedAsync(51, 7, 4, null, null, ct);
        Assert.NotNull(copy);
        Assert.NotEqual(source.Id, copy.Id);
        Assert.Equal(7, copy.TenantId);
        Assert.Equal(1, copy.SourceRevision);
        Assert.Null(await scripts.GetLibraryScriptAsync(copy.Id, ScriptLibraryQuery.ForTenant(8), ct));
        var rollback = await Assert.ThrowsAsync<PostgresException>(() => migrator.MigrateAsync(previous, ct));
        Assert.Contains("Tenant script sources require", rollback.MessageText);
    }
}
