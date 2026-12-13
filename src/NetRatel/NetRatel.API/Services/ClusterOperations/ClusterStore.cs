using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using NetRatel.Infrastructure.Persistence;
using NetRatel.Shared.Contracts;
using Npgsql;

namespace NetRatel.API.Services.ClusterOperations;

internal static class ClusterStore
{
    // One latest pulse per logical replica. Retention uses database time even
    // when the process and database clocks disagree during a rolling upgrade.
    public static async Task<ReplicaSample[]> ExchangeAsync(OrchestratorDbContext db, string deployment, ReplicaSample local, CancellationToken ct)
    {
        var key = deployment + local.Id;
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO "ClusterReplicaPulses" ("Id","Sample") VALUES ({key},{JsonSerializer.Serialize(local)})
            ON CONFLICT ("Id") DO UPDATE SET "Observed"=statement_timestamp(), "Sample"=excluded."Sample";
            DELETE FROM "ClusterReplicaPulses" WHERE "Observed" < statement_timestamp() - interval '10 minutes'
            """, ct);
        var rows = await db.Database.SqlQuery<string>($"""
            SELECT "Sample" AS "Value" FROM "ClusterReplicaPulses" WHERE "Id"<>{key} AND starts_with("Id", {deployment})
            ORDER BY "Observed" DESC LIMIT 127
            """).ToListAsync(ct);
        var samples = new List<ReplicaSample> { local };
        foreach (var row in rows)
        {
            try
            {
                if (JsonSerializer.Deserialize<ReplicaSample>(row) is { Id.Length: > 0, Inventory: not null, Version: not null } sample)
                    samples.Add(sample);
            }
            catch (JsonException) { continue; }
        }
        return samples.OrderBy(s => s.Id, StringComparer.Ordinal).ToArray();
    }

    public static async Task<DatabaseSample> InspectAsync(OrchestratorDbContext db, DateTimeOffset at, CancellationToken ct)
    {
        var current = !(await db.Database.GetPendingMigrationsAsync(ct)).Any();
        await using var command = ((NpgsqlConnection)db.Database.GetDbConnection()).CreateCommand();
        command.CommandTimeout = 3;
        command.CommandText = """
            SELECT current_setting('server_version'), pg_is_in_recovery(),
              (SELECT count(*)::int FROM pg_stat_replication),
              (SELECT extract(epoch FROM max(replay_lag))::float8 FROM pg_stat_replication),
              pg_database_size(current_database()),
              (SELECT count(*)::int FROM pg_stat_activity WHERE backend_type='client backend'),
              current_setting('max_connections')::int,
              current_setting('superuser_reserved_connections')::int + coalesce(current_setting('reserved_connections',true)::int,0),
              (SELECT count(*)::int FROM pg_stat_activity WHERE datname=current_database() AND wait_event_type='Lock'),
              (SELECT count(*)::int FROM pg_stat_activity WHERE datname=current_database() AND state='active'
                 AND query_start < now()-interval '30 seconds'),
              count(*) FILTER (WHERE "Status"='Queued')::int,
              count(*) FILTER (WHERE "Status"='Finalizing')::int,
              coalesce(sum("StagedBytes"),0)::bigint,
              extract(epoch FROM now()-min("QueuedAtUtc"))::float8,
              (SELECT count(*)::int FROM "JobRuns" WHERE "Status"=1 AND "ParentRunId" IS NULL),
              (SELECT count(*)::int FROM "FlowRuns" WHERE "Status"=2),
              (SELECT count(*)::int FROM "RemoteSupportV3Edges" WHERE "ExpiresAt">now()),
              current_setting('wal_level')
            FROM "SoftwareInventoryScans" WHERE "Status" IN ('Collecting','Queued','Finalizing')
            """;
        await using var reader = await command.ExecuteReaderAsync(ct);
        await reader.ReadAsync(ct);
        return new(at, reader.GetString(0), reader.GetBoolean(1), reader.GetInt32(2),
            reader.IsDBNull(3) ? null : reader.GetDouble(3), reader.GetInt64(4), reader.GetInt32(5),
            reader.GetInt32(6), reader.GetInt32(7), reader.GetInt32(8), reader.GetInt32(9), current,
            reader.GetInt32(10), reader.GetInt32(11), reader.GetInt64(12),
            reader.IsDBNull(13) ? null : reader.GetDouble(13), reader.GetInt32(14), reader.GetInt32(15), reader.GetInt32(16), reader.GetString(17));
    }
}
