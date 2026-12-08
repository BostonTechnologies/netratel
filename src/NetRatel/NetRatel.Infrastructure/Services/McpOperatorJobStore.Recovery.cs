using Microsoft.EntityFrameworkCore;
using System.Text.Json;
using NetRatel.Application.Jobs;
using NetRatel.Application.Operations;
using NetRatel.Infrastructure.Persistence;
using NetRatel.Shared.Contracts.Jobs;

namespace NetRatel.Infrastructure.Services;

public sealed partial class McpOperatorJobStore
{
    public async Task<string> RecordAdmittedRunAsync(Guid idempotencyId, ulong runId, CancellationToken ct) =>
        (await RecordAdmittedRunCoreAsync(idempotencyId, runId, ct).ConfigureAwait(false)).State;

    private async Task<(string State, McpOperatorJobRunLease? Legacy)> RecordAdmittedRunCoreAsync(Guid idempotencyId, ulong runId, CancellationToken ct)
    {
        var receipt = await _db.McpOperatorIdempotencyRecords.AsNoTracking().SingleAsync(row => row.Id == idempotencyId, ct).ConfigureAwait(false);
        var material = await _db.Set<McpReviewedJobAdmissionRecord>().AsNoTracking().SingleAsync(row => row.IdempotencyId == idempotencyId, ct).ConfigureAwait(false);
        var plan = await _db.McpOperatorConfirmationPlans.AsNoTracking().SingleAsync(row => row.ConsumedIdempotencyId == idempotencyId, ct).ConfigureAwait(false);
        if (runId == 0 || runId > long.MaxValue || receipt.Operation != "netratel_job_runs/start" ||
            receipt.Outcome is not (McpOperatorIdempotencyOutcome.Pending or McpOperatorIdempotencyOutcome.Succeeded) ||
            receipt.TenantId != material.TenantId || plan.PayloadHash != receipt.PayloadHash ||
            plan.Subject != receipt.Subject || plan.ClientId != receipt.ClientId)
            throw new InvalidOperationException("The original reviewed run admission is unavailable.");
        var key = McpAggregateAdmissionKey.For(receipt.TenantId, receipt.Subject, idempotencyId);
        await using var transaction = _db.Database.IsRelational() && _db.Database.CurrentTransaction is null
            ? await _db.Database.BeginTransactionAsync(ct).ConfigureAwait(false) : null;
        if (_db.Database.IsNpgsql())
            await _db.Database.ExecuteSqlInterpolatedAsync($"SELECT pg_advisory_xact_lock({McpAggregateAdmissionKey.LockKey(key)})", ct).ConfigureAwait(false);
        var projection = await _db.JobRuns.AsNoTracking().SingleOrDefaultAsync(row => row.Id == checked((long)runId) &&
            row.JobId == material.JobId && row.TenantId == receipt.TenantId && row.IsAggregate, ct).ConfigureAwait(false);
        var actual = projection?.TargetPlanJson is { } json ? JsonSerializer.Deserialize<JobResolvedTargetPlan>(json, ResolvedPlanJson) : null;
        if (projection is null || actual is null || actual.ComputeDigest() != projection.TargetPlanDigest ||
            actual.TenantId != projection.TenantId || actual.JobId != checked((ulong)projection.JobId) ||
            actual.DefinitionDigest != projection.DefinitionDigest || actual.NeedsHaWorkerSelection ||
            !await _db.JobAggregateControls.AsNoTracking().AnyAsync(row => row.ParentRunId == checked((long)runId) &&
                row.AdmissionKey == key, ct).ConfigureAwait(false) ||
            !await _db.Set<McpJobTargetReservationRecord>().AsNoTracking().AnyAsync(row => row.IdempotencyId == idempotencyId &&
                row.TargetPlanDigest == actual.AdmissionPlanDigest, ct).ConfigureAwait(false))
            throw new InvalidOperationException("The original reviewed admission has no matching committed parent.");
        var existing = await _db.McpOperatorJobRuns.SingleOrDefaultAsync(row => row.IdempotencyId == idempotencyId ||
            row.JobRunId == checked((long)runId), ct).ConfigureAwait(false);
        if (existing is not null)
        {
            if (existing.IdempotencyId != idempotencyId || existing.JobRunId != checked((long)runId) || existing.JobId != material.JobId)
                throw new InvalidOperationException("The reviewed receipt is already bound to another parent.");
            var lease = ToRunLease(existing, projection);
            return (lease.State, lease);
        }
        var audit = await _db.McpOperatorAcceptedAudits.AsNoTracking().SingleOrDefaultAsync(row => row.Id == material.AcceptedAuditId &&
            row.TenantId == receipt.TenantId && row.Subject == receipt.Subject && row.ClientId == receipt.ClientId &&
            row.Operation == receipt.Operation && row.AgentId == receipt.AgentId, ct).ConfigureAwait(false)
            ?? throw new InvalidOperationException("The original accepted operation audit is unavailable.");
        var owner = await _db.McpOperatorJobs.SingleOrDefaultAsync(row => row.JobId == material.JobId, ct).ConfigureAwait(false);
        if (owner is null)
        {
            if (await _db.DevelopmentMcpMarkerJobs.AnyAsync(row => row.JobId == material.JobId, ct).ConfigureAwait(false))
                throw new InvalidOperationException("The reviewed execution is not a canonical job.");
            if (transaction is not null) await transaction.CommitAsync(ct).ConfigureAwait(false);
            return (((JobRunState)projection.Status).ToString(), null);
        }
        if (owner.TenantId != receipt.TenantId || owner.AgentId != receipt.AgentId || owner.Subject != receipt.Subject ||
            owner.ClientId != receipt.ClientId || owner.McpResource != plan.McpResource || owner.McpInstance != plan.McpInstance)
            throw new InvalidOperationException("The original reviewed owner binding is unavailable.");
        var now = DateTimeOffset.UtcNow;
        var record = new McpOperatorJobRunRecord
        {
            Id = Guid.NewGuid(), JobRunId = checked((long)runId), JobRecordId = owner.Id, JobId = material.JobId,
            TenantId = receipt.TenantId, AgentId = owner.AgentId, AcceptedAuditId = audit.Id, IdempotencyId = idempotencyId,
            CorrelationId = audit.CorrelationId, TargetSetDigest = receipt.TargetSetDigest,
            CreatedAtUtc = now, UpdatedAtUtc = now, Version = 1
        };
        _db.McpOperatorJobRuns.Add(record);
        _db.McpOperatorJobRunAudits.Add(RunAudit(record, "started", audit.Id, now));
        await _db.SaveChangesAsync(ct).ConfigureAwait(false);
        if (transaction is not null) await transaction.CommitAsync(ct).ConfigureAwait(false);
        var recorded = ToRunLease(record, projection);
        return (recorded.State, recorded);
    }
}
