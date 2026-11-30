using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using NetRatel.Shared.Contracts.Sensors;

namespace NetRatel.Infrastructure.Persistence;

public sealed partial class SensorStore
{
    public async Task RecordTestAsync(int tenantId, SensorAuthority authority, CancellationToken ct)
    {
        RequireTenant(tenantId);
        await using var transaction = await db.Database.BeginTransactionAsync(ct).ConfigureAwait(false);
        await LockTenantAsync(tenantId, ct).ConfigureAwait(false);
        var now = await ScheduleTimeAsync(ct).ConfigureAwait(false);
        var after = now.AddMinutes(-1);
        var count = await db.SensorAudits.CountAsync(row => row.TenantId == tenantId && row.Operation == "sensor.test" &&
            row.OccurredAtUtc > after, ct).ConfigureAwait(false);
        if (count >= 4) throw new SensorStoreException(SensorStoreFailure.Capacity, "sensor_test_capacity_exceeded");
        Audit(tenantId, Guid.Empty, 0, "sensor.test", authority, now);
        await SaveAsync(ct).ConfigureAwait(false);
        await transaction.CommitAsync(ct).ConfigureAwait(false);
    }

    public async Task PruneAsync(IReadOnlyDictionary<int, int> tenantRetention, CancellationToken ct)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(ct).ConfigureAwait(false);
        if (!await db.Database.SqlQuery<bool>($"""SELECT pg_try_advisory_xact_lock({TenantMutationLock}, -1) AS "Value" """)
            .FirstAsync(ct).ConfigureAwait(false)) return;
        var now = await ScheduleTimeAsync(ct).ConfigureAwait(false);
        var shortestDays = tenantRetention.Values.Append(SensorLimits.RawRetentionDays).Min();
        await db.SensorClientTests.Where(row => row.ExpiresAtUtc <= now).ExecuteDeleteAsync(ct).ConfigureAwait(false);
        await db.SensorClientCapabilities.Where(row => row.AdvertisedAtUtc < now.AddDays(-30))
            .ExecuteDeleteAsync(ct).ConfigureAwait(false);
        var earliestCutoff = now.AddDays(-shortestDays);
        var policy = JsonSerializer.Serialize(tenantRetention);
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            WITH old AS (
              SELECT "TenantId", "SensorId", "PollId" FROM "SensorPolls"
              WHERE "CompletedAtUtc" < {earliestCutoff} AND
                "CompletedAtUtc" < {now} - make_interval(days => coalesce((CAST({policy} AS jsonb) ->> "TenantId"::text)::int, {SensorLimits.RawRetentionDays}))
              ORDER BY "CompletedAtUtc" LIMIT 4096 FOR UPDATE SKIP LOCKED
            )
            DELETE FROM "SensorPolls" AS poll USING old WHERE
              poll."TenantId" = old."TenantId" AND poll."SensorId" = old."SensorId" AND poll."PollId" = old."PollId"
            """, ct).ConfigureAwait(false);
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            WITH old AS (
              SELECT "GapId" FROM "SensorScheduleGaps" WHERE "LastSlotUtc" < {earliestCutoff}
                AND "LastSlotUtc" < {now} - make_interval(days => coalesce((CAST({policy} AS jsonb) ->> "TenantId"::text)::int, {SensorLimits.RawRetentionDays}))
              ORDER BY "LastSlotUtc" LIMIT 4096 FOR UPDATE SKIP LOCKED
            )
            DELETE FROM "SensorScheduleGaps" AS gap USING old WHERE gap."GapId" = old."GapId"
            """, ct).ConfigureAwait(false);
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            WITH old AS (
              SELECT "AuditId" FROM "SensorAudits" WHERE "OccurredAtUtc" < {now.AddDays(-90)}
              ORDER BY "OccurredAtUtc" LIMIT 4096 FOR UPDATE SKIP LOCKED
            )
            DELETE FROM "SensorAudits" AS audit USING old WHERE audit."AuditId" = old."AuditId"
            """, ct).ConfigureAwait(false);
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            WITH old AS (
              SELECT sensor."TenantId", sensor."SensorId" FROM "Sensors" AS sensor
              WHERE sensor."RetiredAtUtc" < {now.AddDays(-SensorLimits.RawRetentionDays)}
                AND NOT EXISTS (SELECT 1 FROM "SensorPolls" AS poll
                  WHERE poll."TenantId" = sensor."TenantId" AND poll."SensorId" = sensor."SensorId")
              LIMIT 128 FOR UPDATE OF sensor SKIP LOCKED
            )
            DELETE FROM "Sensors" AS sensor USING old WHERE sensor."TenantId" = old."TenantId" AND sensor."SensorId" = old."SensorId"
            """, ct).ConfigureAwait(false);
        await transaction.CommitAsync(ct).ConfigureAwait(false);
    }
}
