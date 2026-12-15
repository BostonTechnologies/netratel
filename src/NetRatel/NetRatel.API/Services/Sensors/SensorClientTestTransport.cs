using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using NetRatel.Application.Secrets;
using NetRatel.Infrastructure.Persistence;
using NetRatel.Shared.Contracts.Sensors;
using NetRatel.Shared.Sensors;

namespace NetRatel.API.Services.Sensors;

/// <summary>Short-lived delivery only. These rows are never read by monitoring, history, or alerts.</summary>
public sealed class SensorClientTestTransport(OrchestratorDbContext db, IDataProtectionProvider protection,
    SensorExecutor executor, SensorAdmission admission, TimeProvider clock)
{
    private readonly IDataProtector _protector = protection.CreateProtector("NetRatel.Sensors.ClientTest.v1");

    public async Task<SensorProbeResult> SubmitAsync(int tenantId, SensorSettings settings, SensorAuthority authority,
        CancellationToken ct)
    {
        var agentId = settings.Source.AgentId ?? throw new SensorValidationException("sensor_client_required");
        var expiry = clock.GetUtcNow().AddSeconds(25 + settings.TimeoutSeconds);
        var test = new SensorClientTestRecord
        {
            TestId = Guid.NewGuid(), TenantId = tenantId, AgentId = agentId, Kind = SensorValidation.Endpoint(settings.Target).Kind,
            ExpiresAtUtc = expiry, ProtectedInput = _protector.Protect(JsonSerializer.Serialize(new Input(settings, authority)))
        };
        await using (var transaction = await db.Database.BeginTransactionAsync(ct).ConfigureAwait(false))
        {
            var locked = await db.Database.SqlQuery<bool>(
                $"""SELECT pg_try_advisory_xact_lock(1397046868, 0) AS "Value" """).FirstAsync(ct).ConfigureAwait(false);
            if (!locked || await db.SensorClientTests.CountAsync(ct).ConfigureAwait(false) >= 32)
                return SensorProbeRunner.Unknown(SensorFailure.Overloaded);
            var existing = await db.SensorClientTests.AsNoTracking()
                .AnyAsync(row => row.TenantId == tenantId && row.AgentId == agentId, ct).ConfigureAwait(false);
            if (existing) return SensorProbeRunner.Unknown(SensorFailure.Overloaded);
            db.SensorClientTests.Add(test);
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
            await transaction.CommitAsync(ct).ConfigureAwait(false);
        }

        var pending = db.SensorClientTests.Where(row => row.TenantId == tenantId && row.TestId == test.TestId);
        try
        {
            using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(500), clock);
            while (clock.GetUtcNow() < expiry && await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
            {
                var json = await pending.AsNoTracking().Select(row => row.ResultJson).SingleOrDefaultAsync(ct).ConfigureAwait(false);
                if (json is not null) return JsonSerializer.Deserialize(json, SensorJsonContext.Default.SensorProbeResult)
                    ?? SensorProbeRunner.Unknown(SensorFailure.ExecutorUnavailable);
            }
            return SensorProbeRunner.Unknown(SensorFailure.ExecutorUnavailable);
        }
        finally
        {
            // A disconnected caller's row still expires through scheduler maintenance.
            if (!ct.IsCancellationRequested) await pending.ExecuteDeleteAsync(ct).ConfigureAwait(false);
        }
    }

    public async Task<(SensorPollLease Lease, SensorExecution Execution)?> TryLeaseAsync(int tenantId, Guid agentId,
        Guid connectionId, long epoch, uint supportedKinds, bool transportEncrypted, CancellationToken ct)
    {
        SensorClientTestRecord? row;
        var now = clock.GetUtcNow();
        await using (var transaction = await db.Database.BeginTransactionAsync(ct).ConfigureAwait(false))
        {
            row = (await db.SensorClientTests.FromSqlInterpolated($"""
                SELECT * FROM "SensorClientTests" WHERE "TenantId" = {tenantId} AND "AgentId" = {agentId}
                  AND "LeaseId" IS NULL AND "ExpiresAtUtc" > {now} FOR UPDATE SKIP LOCKED
                """).AsTracking().ToArrayAsync(ct).ConfigureAwait(false)).SingleOrDefault();
            if (row is null) return null;
            row.LeaseId = Guid.NewGuid();
            row.ConnectionId = connectionId;
            row.ConnectionEpoch = epoch;
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
            await transaction.CommitAsync(ct).ConfigureAwait(false);
        }
        var input = ReadInput(row);
        var source = new SensorSource(SensorSourceKind.Client, agentId);
        var deadline = Min(row.ExpiresAtUtc, now.AddSeconds(input.Settings.TimeoutSeconds + 4));
        var lease = new SensorPollLease(tenantId, row.TestId, row.TestId, 1, row.LeaseId!.Value,
            epoch, now, deadline, source, connectionId);
        if ((supportedKinds & SensorLimits.Capability(row.Kind)) == 0)
        {
            await SaveResultAsync(row, SensorProbeRunner.Unknown(SensorFailure.Unsupported), ct).ConfigureAwait(false);
            return null;
        }
        try
        {
            var prepared = await executor.PrepareAsync(tenantId, input.Settings, input.Authority, ct, test: true).ConfigureAwait(false);
            if (prepared.Secret is not null && !transportEncrypted)
            {
                await SaveResultAsync(row, SensorProbeRunner.Unknown(SensorFailure.PolicyDenied), ct).ConfigureAwait(false);
                return null;
            }
            row.PolicyId = prepared.Policy.PolicyId;
            row.PolicyRevision = prepared.Policy.Revision;
            row.ExpiresAtUtc = deadline;
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
            return (lease, prepared);
        }
        catch (SecretProviderException)
        {
            await SaveResultAsync(row, SensorProbeRunner.Unknown(SensorFailure.CredentialUnavailable), ct).ConfigureAwait(false);
            return null;
        }
        catch (UnauthorizedAccessException error)
        {
            await SaveResultAsync(row, SensorProbeRunner.Unknown(SensorAdmissionException.Classify(error)), ct).ConfigureAwait(false);
            return null;
        }
    }

    public async Task<bool> CheckAsync(int tenantId, Guid agentId, Guid connectionId, long epoch, Guid testId, Guid leaseId,
        string scopeFingerprint, SensorProbeResult? result, CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        var target = await db.SensorClientTests.AsNoTracking().SingleOrDefaultAsync(row => row.TenantId == tenantId &&
            row.TestId == testId && row.AgentId == agentId && row.ConnectionId == connectionId && row.ConnectionEpoch == epoch &&
            row.LeaseId == leaseId && row.ResultJson == null && row.ExpiresAtUtc > now, ct).ConfigureAwait(false);
        if (target is null) return false;
        var input = ReadInput(target);
        try
        {
            await admission.RequireExecutionAsync(input.Authority, tenantId, ct, test: true).ConfigureAwait(false);
            var restrictions = await admission.RestrictionsAsync(ct).ConfigureAwait(false);
            var policy = await admission.RequireApprovalAsync(tenantId, input.Settings, ct, restrictions).ConfigureAwait(false);
            if (restrictions.Fingerprint != scopeFingerprint || policy.PolicyId != target.PolicyId || policy.Revision != target.PolicyRevision)
                throw new UnauthorizedAccessException("sensor_test_policy_changed");
            if (input.Settings.Target is HttpSensorTarget { Authentication: not null })
                await admission.RequireAsync(SensorAdmission.Principal(input.Authority), tenantId,
                    NetRatel.Infrastructure.Identity.Authorization.NetRatelPermissions.SecretUse, ct).ConfigureAwait(false);
        }
        catch (UnauthorizedAccessException error)
        {
            await SaveResultAsync(target, SensorProbeRunner.Unknown(SensorAdmissionException.Classify(error)), ct).ConfigureAwait(false);
            return false;
        }
        if (result is null) return true;
        return SensorResultValidation.Valid(target.Kind, result) && await SaveResultAsync(target, result, ct).ConfigureAwait(false);
    }

    private Task<int> WriteResultAsync(SensorClientTestRecord row, string json, CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        return db.SensorClientTests.Where(test => test.TenantId == row.TenantId && test.TestId == row.TestId &&
            test.AgentId == row.AgentId && test.LeaseId == row.LeaseId && test.ConnectionId == row.ConnectionId &&
            test.ConnectionEpoch == row.ConnectionEpoch && test.ResultJson == null && test.ExpiresAtUtc > now)
            .ExecuteUpdateAsync(set => set.SetProperty(test => test.ResultJson, json)
                .SetProperty(test => test.ProtectedInput, ""), ct);
    }

    private async Task<bool> SaveResultAsync(SensorClientTestRecord row, SensorProbeResult result, CancellationToken ct) =>
        await WriteResultAsync(row, JsonSerializer.Serialize(result, SensorJsonContext.Default.SensorProbeResult), ct)
            .ConfigureAwait(false) == 1;
    private Input ReadInput(SensorClientTestRecord row) =>
        JsonSerializer.Deserialize<Input>(_protector.Unprotect(row.ProtectedInput)) ??
        throw new InvalidDataException("sensor_test_input_unavailable");
    private static DateTimeOffset Min(DateTimeOffset left, DateTimeOffset right) => left < right ? left : right;
    private sealed record Input(SensorSettings Settings, SensorAuthority Authority);
}
