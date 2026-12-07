using System.Globalization;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using NetRatel.Application.RatelDesk;
using NetRatel.Shared.Contracts.RatelDesk;
using NetRatel.Shared.SystemPairing;

namespace NetRatel.Infrastructure.Persistence;

public sealed partial class RatelDeskConnectorStore
{
    private static readonly TimeSpan HealthyReadinessInterval = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan ReadinessLease = TimeSpan.FromMinutes(1);
    internal const string ReadinessVerificationInProgress = "receiver-readiness-verifying";

    public async Task<RatelDeskConnectorState?> BeginManualReadinessCheckAsync(RatelDeskConnectorState current, CancellationToken ct)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(ct).ConfigureAwait(false);
        var record = (await db.RatelDeskConnectors.FromSqlInterpolated($"""
            SELECT * FROM "RatelDeskConnectors" WHERE "TenantId" = {current.TenantId} AND "Id" = {current.Id}
              AND "RowVersion" = {current.RowVersion} FOR UPDATE
            """).ToListAsync(ct).ConfigureAwait(false)).SingleOrDefault();
        if (record is null) return null;
        var now = await ReadinessDatabaseTimeAsync(ct).ConfigureAwait(false);
        if (record.LastReadinessCode == ReadinessVerificationInProgress && record.NextReadinessCheckAtUtc > now) return null;

        record.LastReadinessSuccessAtUtc ??= current.Readiness?.TargetValidatedAtUtc;
        record.LastReadinessCode = ReadinessVerificationInProgress;
        record.RowVersion = checked(record.RowVersion + 1);
        record.NextReadinessCheckAtUtc = now + ReadinessLease;
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        await transaction.CommitAsync(ct).ConfigureAwait(false);
        return Map(record);
    }

    public async Task<RatelDeskConnectorState?> ClaimReadinessCheckAsync(CancellationToken ct)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(ct).ConfigureAwait(false);
        var record = (await db.RatelDeskConnectors.FromSqlInterpolated($"""
            SELECT * FROM "RatelDeskConnectors"
            WHERE "ConfigurationJson" ->> 'Enabled' = 'true' AND "AuthenticationJson" ->> 'Mode' = '2'
              AND ("NextReadinessCheckAtUtc" IS NULL OR "NextReadinessCheckAtUtc" <= clock_timestamp())
            ORDER BY "NextReadinessCheckAtUtc" NULLS FIRST, "TenantId", "Id" LIMIT 1 FOR UPDATE SKIP LOCKED
            """).ToListAsync(ct).ConfigureAwait(false)).SingleOrDefault();
        if (record is null) return null;
        record.RowVersion = checked(record.RowVersion + 1);
        record.NextReadinessCheckAtUtc = await ReadinessDatabaseTimeAsync(ct).ConfigureAwait(false) + ReadinessLease;
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        await transaction.CommitAsync(ct).ConfigureAwait(false);
        return Map(record);
    }

    public async Task<bool> CompleteReadinessCheckAsync(RatelDeskConnectorState claim, RatelDeskReadinessObservation? observation,
        RatelDeskConnectionTestResult result, CancellationToken ct)
    {
        if (claim.NextReadinessCheckAtUtc is not { } deadline || observation is { } proof &&
            (proof.ConnectorRevision != claim.Revision || proof.Peer.LocalTenantId != claim.TenantId || proof.Peer.ConnectorId != claim.Id))
            return false;
        await using var transaction = await db.Database.BeginTransactionAsync(ct).ConfigureAwait(false);
        var record = (await db.RatelDeskConnectors.FromSqlInterpolated($"""
            SELECT * FROM "RatelDeskConnectors" WHERE "TenantId" = {claim.TenantId} AND "Id" = {claim.Id}
              AND "RowVersion" = {claim.RowVersion} AND "NextReadinessCheckAtUtc" = {deadline} FOR UPDATE
            """).ToListAsync(ct).ConfigureAwait(false)).SingleOrDefault();
        var now = await ReadinessDatabaseTimeAsync(ct).ConfigureAwait(false);
        if (record is null || deadline <= now) return false;
        var previous = record.LastReadinessCode;
        record.RowVersion = checked(record.RowVersion + 1);
        if (observation is { } verified)
        {
            record.ReadinessJson = JsonSerializer.Serialize(verified);
            record.LastReadinessSuccessAtUtc = verified.TargetValidatedAtUtc;
            record.LastReadinessCode = "receiver-ready";
            record.ReadinessFailures = 0;
            record.NextReadinessCheckAtUtc = now + HealthyReadinessInterval + TimeSpan.FromSeconds(Random.Shared.Next(30));
        }
        else
        {
            record.LastReadinessCode = PairingReadinessDiagnostics.IsAllowedReason(result.Code) ? result.Code : "receiver-readiness-unverified";
            record.ReadinessFailures = Math.Min(record.ReadinessFailures + 1, 10);
            record.NextReadinessCheckAtUtc = IsTransient(result)
                ? now + ReadinessBackoff(record.ReadinessFailures, result.RetryAfterSeconds) : DateTimeOffset.MaxValue;
        }

        if (previous != record.LastReadinessCode)
            db.OutboxMessages.Add(new()
            {
                Id = Guid.NewGuid(),
                OccurredUtc = now,
                Type = "RatelDeskConnectorReadinessChanged",
                Source = "rateldesk-readiness",
                TenantId = claim.TenantId.ToString(CultureInfo.InvariantCulture),
                EntityId = claim.Id.ToString("D"),
                PayloadJson = JsonSerializer.Serialize(new { claim.Id, claim.Revision, PreviousCode = previous, Code = record.LastReadinessCode }),
                Message = record.LastReadinessCode,
                Status = OutboxStatuses.Published
            });
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        if (deadline <= await ReadinessDatabaseTimeAsync(ct).ConfigureAwait(false)) return false;
        await transaction.CommitAsync(ct).ConfigureAwait(false);
        return true;
    }

    private Task<DateTimeOffset> ReadinessDatabaseTimeAsync(CancellationToken ct) =>
        db.Database.SqlQuery<DateTimeOffset>($"SELECT clock_timestamp() AS \"Value\"").SingleAsync(ct);

    private static bool IsTransient(RatelDeskConnectionTestResult result) => result.Status == RatelDeskConnectionTestStatus.Unavailable &&
        (result.RetryAfterSeconds is not null || result.Code is "connector-busy" or "receiver-rate-limited" or "receiver-capability-unavailable" or
            "receiver-target-validation-unavailable" or "receiver-response-interrupted" or "receiver-transport-unavailable" or
            "receiver-dns-unavailable" or "receiver-readiness-timeout" or "receiver-persistence-unavailable" or "connector-changed-during-readiness");

    private static TimeSpan ReadinessBackoff(int failures, int? retryAfter)
    {
        var seconds = Math.Min(30 * (1 << (failures - 1)), 900);
        return TimeSpan.FromSeconds(Math.Max(seconds, retryAfter ?? 0) + Random.Shared.Next(15));
    }
}
