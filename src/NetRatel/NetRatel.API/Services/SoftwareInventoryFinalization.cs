using Microsoft.EntityFrameworkCore;
using NetRatel.Infrastructure.Persistence;

namespace NetRatel.API.Services;

public sealed class InventoryBusyException : Exception;

public sealed partial class SoftwareInventoryService
{
    private async Task ReserveAsync(SoftwareInventoryScanRecord scan, int bytes, CancellationToken ct)
    {
        var limits = pipeline?.Limits ?? new InventoryLimits();
        // Serialize only admission, never decoding or reconciliation. The lock is
        // transaction scoped and the second statement sees the preceding commit.
        await db.Database.ExecuteSqlRawAsync("SELECT pg_advisory_xact_lock(822704, 1)", ct);
        var usage = await db.Set<SoftwareInventoryScanRecord>()
            .Where(s => s.Status == "Collecting" || s.Status == "Queued" || s.Status == "Finalizing")
            .Where(s => s.ReceivedChunks > 0)
            .GroupBy(s => 1)
            .Select(g => new { Count = g.Count(), Bytes = g.Sum(s => s.StagedBytes),
                TenantCount = g.Count(x => x.TenantId == scan.TenantId),
                TenantBytes = g.Sum(x => x.TenantId == scan.TenantId ? x.StagedBytes : 0) })
            .SingleOrDefaultAsync(ct);
        if (scan.StagedBytes + bytes > limits.ScanBytes)
            throw new ArgumentException("Inventory staging limit exceeded.");
        if (usage != null && ((scan.ReceivedChunks == 0 &&
                (usage.Count >= limits.QueueCapacity || usage.TenantCount >= limits.TenantCapacity)) ||
            usage.Bytes + bytes > limits.QueueBytes || usage.TenantBytes + bytes > limits.TenantBytes))
            throw new InventoryBusyException();
        scan.StagedBytes += bytes;
    }

    public async Task<SoftwareInventoryScanRecord?> ClaimAsync(int afterTenant, CancellationToken ct)
    {
        var now = Now;
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var scan = (await db.Set<SoftwareInventoryScanRecord>().FromSqlInterpolated($"""
            SELECT * FROM "SoftwareInventoryScans"
            WHERE "Status" IN ('Queued', 'Finalizing') AND "AvailableAtUtc" <= {now}
            ORDER BY ("TenantId" <= {afterTenant}), "TenantId", "QueuedAtUtc", "CollectionId"
            LIMIT 1 FOR UPDATE SKIP LOCKED
            """).ToListAsync(ct)).SingleOrDefault();
        if (scan is null) return null;
        scan.Status = "Finalizing";
        scan.LeaseId = Guid.NewGuid();
        scan.AvailableAtUtc = now.AddMinutes(2);
        scan.Attempts++;
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        db.Entry(scan).State = EntityState.Detached;
        return scan;
    }

    public async Task<bool> FinishAsync(SoftwareInventoryScanRecord claim, CancellationToken ct)
    {
        var tenant = claim.TenantId;
        var agent = claim.AgentId;
        var id = claim.CollectionId;
        await using var transaction = await LockAgentAsync(tenant, agent, ct);
        // The lease is fenced again at publication, even on delayed worker retries.
        var scan = (await db.Set<SoftwareInventoryScanRecord>().FromSqlInterpolated($"""
            SELECT * FROM "SoftwareInventoryScans"
            WHERE "TenantId"={tenant} AND "AgentId"={agent} AND "CollectionId"={id}
              AND "Status"='Finalizing' AND "LeaseId"={claim.LeaseId} AND "AvailableAtUtc" > {Now}
            FOR UPDATE
            """).ToListAsync(ct)).SingleOrDefault();
        if (scan is null) return false;
        var state = await StateAsync(tenant, agent, ct);
        var chunks = db.Set<SoftwareInventoryChunkRecord>().Where(c => c.TenantId == tenant && c.AgentId == agent && c.CollectionId == id);
        if (state.LatestScanId != id || scan.Attempts > 5 || scan.TotalChunks <= 0 ||
            scan.ReceivedChunks != scan.TotalChunks || await chunks.CountAsync(ct) != scan.TotalChunks)
        {
            scan.Status = "Error";
            scan.ErrorsJson = "[\"finalization_failed\"]";
            if (state.LatestScanId == id) state.NextDueUtc = Now.AddHours(1);
        }
        else if (scan.Complete)
        {
            await PublishAsync(scan, ct);
            scan.Status = "Complete";
            state.LastSuccessfulScanUtc = Now;
            state.NextDueUtc = (await PolicyAsync(tenant, ct)).NextDue(state.LastSuccessfulScanUtc.Value, agent);
        }
        else
        {
            scan.Status = scan.TotalChunks == 1 && await chunks.AnyAsync(c => c.PackagesJson == "[]", ct) ? "Error" : "Partial";
            state.NextDueUtc = Now.AddHours(1);
        }
        scan.CompletedAtUtc = Now;
        scan.AvailableAtUtc = null;
        scan.LeaseId = null;
        scan.StagedBytes = 0;
        await chunks.ExecuteUpdateAsync(update => update.SetProperty(row => row.PackagesJson, "[]"), ct);
        await db.SaveChangesAsync(ct);
        await transaction!.CommitAsync(ct);
        return true;
    }

    // PackagesJson contains server-normalized records, including the computed identity.
    // One statement sees a single old snapshot. Removed and upserted keys are disjoint.
    private async Task PublishAsync(SoftwareInventoryScanRecord scan, CancellationToken ct)
    {
        var t = scan.TenantId;
        var a = scan.AgentId;
        var id = scan.CollectionId;
        await db.Database.ExecuteSqlRawAsync("SET LOCAL work_mem = '8MB'", ct);
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            WITH incoming AS MATERIALIZED (
              SELECT DISTINCT ON (p->>'Identity') p->>'Identity' AS key, p
              FROM "SoftwareInventoryChunks" c
              CROSS JOIN LATERAL jsonb_array_elements(c."PackagesJson"::jsonb) WITH ORDINALITY AS items(p, n)
              WHERE c."TenantId"={t} AND c."AgentId"={a} AND c."CollectionId"={id}
              ORDER BY p->>'Identity', (p->>'Version') COLLATE "C" DESC, c."Index" DESC, n DESC
            ), previous AS MATERIALIZED (
              SELECT "Identity" AS key, "Name", "Version" FROM "SoftwareInstallations"
              WHERE "TenantId"={t} AND "AgentId"={a}
            ), changes AS (
              INSERT INTO "SoftwareInventoryChanges"
                ("TenantId","AgentId","CollectionId","Kind","Name","PreviousVersion","Version","DetectedAtUtc")
              SELECT {t},{a},{id}, CASE WHEN i.key IS NULL THEN 'Removed' WHEN old.key IS NULL THEN 'Added' ELSE 'Upgraded' END,
                COALESCE(i.p->>'Name', old."Name"), old."Version", i.p->>'Version', {Now}
              FROM incoming i FULL JOIN previous old USING (key)
              WHERE old."Version" IS DISTINCT FROM i.p->>'Version'
            ), removed AS (
              DELETE FROM "SoftwareInstallations" x WHERE x."TenantId"={t} AND x."AgentId"={a}
                AND NOT EXISTS (SELECT FROM incoming i WHERE i.key=x."Identity")
            )
            INSERT INTO "SoftwareInstallations"
              ("TenantId","AgentId","Identity","Name","Version","Publisher","Architecture","PackageId","Source",
               "Scope","InstallLocation","InstallDate","Os","DetectedAtUtc")
            SELECT {t},{a},key,p->>'Name',p->>'Version',p->>'Publisher',p->>'Architecture',p->>'PackageId',p->>'Source',
              p->>'Scope',p->>'InstallLocation',p->>'InstallDate',{scan.Os},{scan.DetectedAtUtc} FROM incoming
            ON CONFLICT ("TenantId","AgentId","Identity") DO UPDATE SET
              "Name"=excluded."Name","Version"=excluded."Version","Publisher"=excluded."Publisher",
              "Architecture"=excluded."Architecture","PackageId"=excluded."PackageId","Source"=excluded."Source",
              "Scope"=excluded."Scope","InstallLocation"=excluded."InstallLocation","InstallDate"=excluded."InstallDate",
              "Os"=excluded."Os","DetectedAtUtc"=excluded."DetectedAtUtc"
            """, ct);
    }

    internal async Task ExpireAbandonedAsync(CancellationToken ct)
    {
        var cutoff = Now - ScanDeadline;
        var stale = await db.Set<SoftwareInventoryScanRecord>().AsNoTracking()
            .Where(s => s.Status == "Collecting" && s.StartedAtUtc < cutoff)
            .OrderBy(s => s.StartedAtUtc).Take(32).ToListAsync(ct);
        foreach (var item in stale)
        {
            await using var transaction = await LockAgentAsync(item.TenantId, item.AgentId, ct);
            var state = await StateAsync(item.TenantId, item.AgentId, ct);
            var scan = await db.Set<SoftwareInventoryScanRecord>().SingleOrDefaultAsync(s =>
                s.TenantId == item.TenantId && s.AgentId == item.AgentId && s.CollectionId == item.CollectionId, ct);
            await ExpireAsync(state, scan, ct);
            await db.SaveChangesAsync(ct);
            await transaction!.CommitAsync(ct);
        }
    }
}
