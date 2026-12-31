using Microsoft.EntityFrameworkCore;

namespace NetRatel.Infrastructure.Persistence;

/// <summary>Keep a binding's validation and save on the same side of a profile removal.</summary>
public static class CredentialProfileBindingLock
{
    public static async Task AcquireAsync(OrchestratorDbContext db, int tenantId, CancellationToken ct)
    {
        if (!db.Database.IsNpgsql()) return;
        if (db.Database.CurrentTransaction is null)
            throw new InvalidOperationException("Profile binding requires a transaction.");

        // Concurrent consumers can share this lock. Profile writes take FOR UPDATE
        // on the same tenant before rechecking consumers in a separate statement.
        await db.Database.SqlQuery<int>($"""
            SELECT "Id" AS "Value" FROM "Tenants" WHERE "Id" = {tenantId} FOR KEY SHARE
            """).SingleAsync(ct);
    }
}
