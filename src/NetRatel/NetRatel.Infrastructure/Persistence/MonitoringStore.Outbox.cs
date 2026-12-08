using System.Collections.Immutable;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using NetRatel.Application.Monitoring;
using NetRatel.Application.Presence;
using NetRatel.Shared.Contracts.Flows;
using NetRatel.Shared.Contracts.Monitoring;

namespace NetRatel.Infrastructure.Persistence;

public sealed partial class MonitoringStore
{
    public async Task<ImmutableArray<MonitoringOutboxLease>> ClaimOutboxAsync(MonitoringOutboxClaimRequest request, CancellationToken cancellationToken)
    {
        RequireTenant(request.TenantId);
        if (request.WorkerId == Guid.Empty || request.MaximumCount is < 1 or > MonitoringLimits.MaximumOutboxClaims ||
            request.LeaseDuration <= TimeSpan.Zero || request.LeaseDuration > MonitoringLimits.MaximumOutboxLease) throw new ArgumentException("invalid_lease_claim");
        await using var scope = scopeFactory.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<OrchestratorDbContext>();
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var configRow = await LockConfigurationAsync(db, request.TenantId, cancellationToken, shared: true).ConfigureAwait(false);
        MonitoringConfigurationSnapshot? configuration = null;
        var now = await EvidenceNowAsync(db, timeProvider, cancellationToken).ConfigureAwait(false);
        var pending = (short)MonitoringOutboxStatus.Pending; var leased = (short)MonitoringOutboxStatus.Leased;
        // Lock ordering is configuration -> effective owner -> evidence -> series -> outbox. Read candidates without locks; each row is rechecked below.
        var candidates = await db.MonitoringFlowOutbox.AsNoTracking().Where(row => row.TenantId == request.TenantId &&
            (row.Status == MonitoringOutboxStatus.Pending && (row.NextAttemptAtUtc == null || row.NextAttemptAtUtc <= now) ||
             row.Status == MonitoringOutboxStatus.Leased && row.LeaseExpiresAtUtc <= now)).OrderBy(row => row.CreatedAtUtc).ThenBy(row => row.OutboxId)
            .Take(request.MaximumCount * 2).ToListAsync(cancellationToken).ConfigureAwait(false);
        var claims = new List<(MonitoringFlowOutboxRecord Row, MonitoringOutboxIntent Intent, MonitoringEvidenceFence? Fence)>();
        foreach (var candidate in candidates)
        {
            if (claims.Count >= request.MaximumCount) break;
            var intent = Deserialize<MonitoringOutboxIntent>(candidate.IntentJson);
            var offline = MonitoringOfflinePresentation.IsSeries(intent.Series);
            var synthetic = intent.Series.Sensor is not null;
            var admitted = !offline && !synthetic && intent.EvidenceAdmission is not null;
            var client = new ClientKey(intent.Series.TenantId, intent.Series.AgentId);
            MonitoringEvidenceFence? fence = null;
            var evidenceValid = false;
            var eligible = ImmutableArray<Guid>.Empty;
            if (candidate.FlowRunId is null)
            {
                configuration ??= await ReadConfigurationAsync(db, request.TenantId, configRow.Revision, cancellationToken).ConfigureAwait(false);
                if (!offline && !synthetic && await db.Agents.AsNoTracking().AnyAsync(agent => agent.TenantId == client.TenantId && agent.Id == client.AgentId &&
                    agent.IsEnabled && agent.Status == AgentStatus.Active && agent.RevokedAtUtc == null && agent.DeletedAtUtc == null && agent.SupersededAtUtc == null,
                    cancellationToken).ConfigureAwait(false)) eligible = [client.AgentId];
                fence = offline || synthetic || admitted ? null : await LockCurrentEvidenceAsync(db, client, cancellationToken).ConfigureAwait(false);
                evidenceValid = fence is not null;
            }
            var series = await LockSeriesAsync(db, intent.Series, cancellationToken).ConfigureAwait(false);
            now = await EvidenceNowAsync(db, timeProvider, cancellationToken).ConfigureAwait(false);
            var rows = await db.MonitoringFlowOutbox.FromSqlInterpolated($"""
                SELECT * FROM "MonitoringFlowOutbox" WHERE "OutboxId" = {candidate.OutboxId} AND "TenantId" = {request.TenantId}
                AND (("Status" = {pending} AND ("NextAttemptAtUtc" IS NULL OR "NextAttemptAtUtc" <= {now}))
                    OR ("Status" = {leased} AND "LeaseExpiresAtUtc" <= {now})) FOR UPDATE SKIP LOCKED
                """).ToListAsync(cancellationToken).ConfigureAwait(false);
            var row = rows.SingleOrDefault();
            if (row is null || row.IntentJson != candidate.IntentJson) continue;
            if (row.FlowRunId is not null)
            {
                // A durable handoff is reconciled by its existing run, even after clear/offline/configuration changes.
                if (now - row.CreatedAtUtc > (admitted ? FlowLimits.MaximumRetryAge : TimeSpan.FromMinutes(15)))
                {
                    await FailUnstartedAsync(db, row, series is null ? null : ReadState(series), "handed_off_outcome_unknown", configRow.Revision, true, cancellationToken).ConfigureAwait(false);
                    continue;
                }
                row.Status = MonitoringOutboxStatus.Leased; row.WorkerId = request.WorkerId; row.LeaseId = Guid.NewGuid();
                row.LeaseFence = checked(row.LeaseFence + 1); row.LeaseExpiresAtUtc = NormalizeDatabaseTime(now + request.LeaseDuration);
                claims.Add((row, intent, null));
                continue;
            }
            var currentRule = synthetic
                ? await ReadSensorRuleAsync(db, intent.Series, cancellationToken).ConfigureAwait(false)
                : configuration!.Rules.SingleOrDefault(rule => rule.RuleId == intent.Series.RuleId);
            var state = series is null ? null : ReadState(series);
            var occurrence = admitted
                ? await ReadAdmittedOccurrenceAsync(db, state, intent, cancellationToken).ConfigureAwait(false)
                : state?.Occurrence;
            var occurrenceAvailable = occurrence is not null && occurrence.OccurrenceId == intent.OccurrenceId &&
                (occurrence.EndedAtUtc is null || admitted && occurrence.ClosureDisposition == MonitoringClosureDisposition.Recovered);
            if (currentRule is null || !(synthetic ? currentRule.Enabled :
                offline ? currentRule.Enabled && currentRule.AlertIfOffline : Applicable(currentRule, client.AgentId, configuration!, eligible)) ||
                !occurrenceAvailable)
            {
                if (row.Attempts > 0)
                    await FailUnstartedAsync(db, row, state, "occurrence_unavailable_after_attempt", configRow.Revision, true, cancellationToken).ConfigureAwait(false);
                else { row.Status = MonitoringOutboxStatus.Cancelled; row.Code = "occurrence_unavailable"; }
                continue;
            }
            if (row.Attempts >= MonitoringLimits.MaximumOutboxAttempts ||
                (admitted ? now - intent.AtUtc >= FlowLimits.MaximumRetryAge : now - row.CreatedAtUtc > TimeSpan.FromMinutes(15)))
            {
                var uncertain = row.Attempts > 0;
                await FailUnstartedAsync(db, row, state, uncertain ? "attempt_limit_unknown" : "pending_expired", configRow.Revision, uncertain, cancellationToken).ConfigureAwait(false);
                continue;
            }
            if (!await publishedFlows.IsPublishedAsync(request.TenantId, intent.PublishedFlowVersionId, cancellationToken).ConfigureAwait(false))
            {
                await FailUnstartedAsync(db, row, state, "published_flow_unavailable", configRow.Revision, row.Attempts > 0, cancellationToken).ConfigureAwait(false);
                continue;
            }
            if (synthetic)
            {
                if (!new MonitoringSeriesEvaluator(new AdmissionClock(now)).CanDispatch(state!, currentRule, intent,
                    intent.Series.Sensor!.SensorId, configuration!.Bypasses, configuration.Groups)) continue;
            }
            else if (offline)
            {
                if (!await CanDispatchOfflineAsync(db, state!, currentRule, intent, configuration!, timeProvider, cancellationToken).ConfigureAwait(false)) continue;
            }
            else if (admitted)
            {
                if (!new MonitoringSeriesEvaluator(new AdmissionClock(now)).CanDispatchAdmitted(occurrence, currentRule, intent,
                    configuration!.Bypasses, configuration.Groups)) continue;
            }
            else
            {
                if (!evidenceValid || fence is null || state!.Cursor?.ConnectionEpoch != fence.ConnectionEpoch ||
                    !_evaluator.CanDispatch(state, currentRule, intent, fence.EvidenceStreamId, configuration!.Bypasses, configuration.Groups)) continue;
                if (!await CheckEpochAsync(db, fence, cancellationToken).ConfigureAwait(false)) continue;
            }
            row.Status = MonitoringOutboxStatus.Leased; row.WorkerId = request.WorkerId; row.LeaseId = Guid.NewGuid();
            row.LeaseFence = checked(row.LeaseFence + 1); row.LeaseExpiresAtUtc = NormalizeDatabaseTime(now + request.LeaseDuration); row.Attempts = checked(row.Attempts + 1);
            claims.Add((row, intent, fence));
        }
        // Earlier claims can expire while a later candidate waits. Keep every exact
        // unstarted fence, and observe current owner deadlines under our held locks.
        var claimTime = await CurrentClaimTimeAsync(db, claims.Select(claim => claim.Fence), cancellationToken).ConfigureAwait(false);
        if (claimTime is null || claims.Any(claim => claim.Fence is not null && claimTime.Value - claim.Row.CreatedAtUtc > TimeSpan.FromMinutes(15)))
        {
            await transaction.RollbackAsync(cancellationToken).ConfigureAwait(false);
            return [];
        }
        foreach (var claim in claims)
            claim.Row.LeaseExpiresAtUtc = NormalizeDatabaseTime(claimTime.Value + request.LeaseDuration);
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        // SaveChanges is another asynchronous boundary. FOR SHARE prevents replacement
        // and renewal while held, but cannot keep an authentication/presence deadline alive.
        var commitTime = await CurrentClaimTimeAsync(db, claims.Select(claim => claim.Fence), cancellationToken).ConfigureAwait(false);
        if (commitTime is null || claims.Any(claim => claim.Row.LeaseExpiresAtUtc <= commitTime.Value ||
            claim.Fence is not null && commitTime.Value - claim.Row.CreatedAtUtc > TimeSpan.FromMinutes(15)))
        {
            await transaction.RollbackAsync(cancellationToken).ConfigureAwait(false);
            return [];
        }
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return claims.Select(claim => new MonitoringOutboxLease(claim.Row.OutboxId, claim.Intent, request.WorkerId,
            claim.Row.LeaseId!.Value, claim.Row.LeaseFence, claim.Row.LeaseExpiresAtUtc!.Value, claim.Row.Attempts, claim.Row.FlowRunId)).ToImmutableArray();
    }

    private async Task<DateTimeOffset?> CurrentClaimTimeAsync(OrchestratorDbContext db,
        IEnumerable<MonitoringEvidenceFence?> fences, CancellationToken ct)
    {
        var owners = new List<OwnerSnapshot>();
        foreach (var fence in fences)
        {
            if (fence is null) continue; // Existing run receipt reconciliation does not start a new effect.
            var current = await ClientConnectionEpochStore.LockEffectiveOwnerSnapshotAsync(db,
                new OwnerKey(fence.Client, fence.ConnectionId, fence.ConnectionEpoch), timeProvider, ct).ConfigureAwait(false);
            if (current is null) return null;
            owners.Add(current);
        }
        // A final shared clock sample also covers elapsed time during the other owner
        // reads. Revision renewal is eligible: identity is OwnerKey, never a captured revision.
        var now = await EvidenceNowAsync(db, timeProvider, ct).ConfigureAwait(false);
        return owners.All(owner => owner.IsEffective(now)) ? now : null;
    }

    private async Task FailUnstartedAsync(OrchestratorDbContext db, MonitoringFlowOutboxRecord row, MonitoringSeriesState? state,
        string code, ulong configurationRevision, bool uncertain, CancellationToken ct)
    {
        var outcome = new MonitoringFlowOutcomeDto(row.FlowRunId, uncertain ? MonitoringFlowOutcomeKind.DeliveryUnknown : MonitoringFlowOutcomeKind.Failed, timeProvider.GetUtcNow(), code);
        row.Status = uncertain ? MonitoringOutboxStatus.DeliveryUnknown : MonitoringOutboxStatus.Failed;
        row.Code = code; row.OutcomeJson = Serialize(outcome); row.WorkerId = null; row.LeaseId = null; row.LeaseExpiresAtUtc = null;
        if (state?.Occurrence?.OccurrenceId == row.OccurrenceId)
        {
            var result = _evaluator.RecordFlowOutcome(state, row.OccurrenceId, row.EventId, outcome);
            await ApplyEvaluationAsync(db, result, configurationRevision, ct).ConfigureAwait(false);
        }
        else await ApplyHistoricalFlowOutcomeAsync(db, Deserialize<MonitoringOutboxIntent>(row.IntentJson), outcome, ct).ConfigureAwait(false);
    }

    public async Task<bool> CompleteOutboxAsync(MonitoringOutboxCompletion completion, CancellationToken cancellationToken)
    {
        var lease = completion.Lease;
        RequireSeries(lease.Intent.Series);
        if (lease.OutboxId == Guid.Empty || lease.WorkerId == Guid.Empty || lease.LeaseId == Guid.Empty || lease.LeaseFence <= 0 ||
            completion.Status is MonitoringOutboxStatus.Leased or MonitoringOutboxStatus.Cancelled || !Enum.IsDefined(completion.Status) ||
            completion.Code is { } code && (code.Length is < 1 or > 64 || code.Any(character => character is not (>= 'a' and <= 'z' or >= '0' and <= '9' or '_' or '-'))))
            throw new ArgumentException("invalid_lease_completion");
        if (completion.Status is MonitoringOutboxStatus.Completed or MonitoringOutboxStatus.Skipped or MonitoringOutboxStatus.Failed or MonitoringOutboxStatus.DeliveryUnknown)
        {
            var expected = completion.Status switch { MonitoringOutboxStatus.Completed => MonitoringFlowOutcomeKind.Succeeded, MonitoringOutboxStatus.Skipped => MonitoringFlowOutcomeKind.Skipped,
                MonitoringOutboxStatus.Failed => MonitoringFlowOutcomeKind.Failed, _ => MonitoringFlowOutcomeKind.DeliveryUnknown };
            if (completion.Outcome?.Outcome != expected && !(completion.Status == MonitoringOutboxStatus.Completed &&
                completion.Outcome?.Outcome == MonitoringFlowOutcomeKind.PartiallySucceeded)) throw new ArgumentException("matching_flow_outcome_required");
        }
        else if (completion.Outcome is not null) throw new ArgumentException("retry_cannot_complete_outcome");
        await using var scope = scopeFactory.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<OrchestratorDbContext>();
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var configRow = await LockConfigurationAsync(db, lease.Intent.Series.TenantId, cancellationToken).ConfigureAwait(false);
        var series = await LockSeriesAsync(db, lease.Intent.Series, cancellationToken).ConfigureAwait(false);
        var row = (await db.MonitoringFlowOutbox.FromSqlInterpolated($"""SELECT * FROM "MonitoringFlowOutbox" WHERE "OutboxId" = {lease.OutboxId} AND "TenantId" = {lease.Intent.Series.TenantId} FOR UPDATE""")
            .ToListAsync(cancellationToken).ConfigureAwait(false)).SingleOrDefault();
        var now = NormalizeDatabaseTime(timeProvider.GetUtcNow());
        if (row is null || row.Status != MonitoringOutboxStatus.Leased || row.WorkerId != lease.WorkerId || row.LeaseId != lease.LeaseId || row.LeaseFence != lease.LeaseFence ||
            row.LeaseExpiresAtUtc <= now || row.LeaseExpiresAtUtc != lease.LeaseExpiresAtUtc || row.Attempts != lease.Attempt ||
            Serialize(Deserialize<MonitoringOutboxIntent>(row.IntentJson)) != Serialize(lease.Intent)) return false;
        if (completion.Outcome?.FlowRunId is { } completedRun)
        {
            if (row.FlowRunId is { } knownRun && completedRun != knownRun) return false;
            row.FlowRunId = completedRun; row.HandedOffAtUtc ??= now;
        }
        else if (row.FlowRunId is not null && completion.Outcome is not null) throw new ArgumentException("known_flow_run_id_required");
        row.Code = completion.Code; row.WorkerId = null; row.LeaseId = null; row.LeaseExpiresAtUtc = null;
        if (completion.Status == MonitoringOutboxStatus.Pending)
        {
            row.Status = row.FlowRunId is not null || row.Attempts < MonitoringLimits.MaximumOutboxAttempts ? MonitoringOutboxStatus.Pending : MonitoringOutboxStatus.Failed;
            row.NextAttemptAtUtc = row.Status == MonitoringOutboxStatus.Pending ? now + TimeSpan.FromSeconds(Math.Min(300, Math.Pow(2, row.Attempts))) : null;
            if (row.Status == MonitoringOutboxStatus.Failed)
            {
                row.Code = "attempt_limit";
                await FailUnstartedAsync(db, row, series is null ? null : ReadState(series), "attempt_limit", configRow.Revision, true, cancellationToken).ConfigureAwait(false);
            }
        }
        else
        {
            row.Status = completion.Status; row.OutcomeJson = Serialize(completion.Outcome);
            if (series is not null && ReadState(series).Occurrence?.OccurrenceId == lease.Intent.OccurrenceId)
            {
                var result = _evaluator.RecordFlowOutcome(ReadState(series), lease.Intent.OccurrenceId, lease.Intent.EventId, completion.Outcome!);
                await ApplyEvaluationAsync(db, result, configRow.Revision, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                // A started run may finish after clear and a newer episode. Record only its historical occurrence.
                await ApplyHistoricalFlowOutcomeAsync(db, lease.Intent, completion.Outcome!, cancellationToken).ConfigureAwait(false);
            }
        }
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return true;
    }
}
