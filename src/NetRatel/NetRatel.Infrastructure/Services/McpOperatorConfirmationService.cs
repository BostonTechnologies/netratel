using System.Security.Cryptography;
using System.Text;
using System.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.AspNetCore.DataProtection;
using NetRatel.Application.Jobs;
using NetRatel.Application.Operations;
using NetRatel.Infrastructure.Persistence;

namespace NetRatel.Infrastructure.Services;

/// <summary>
/// Persists the two-stage mutation admission contract. A plan contains only
/// identity, policy, target-set, and canonical payload hashes; it never stores
/// a command, file body, script body, or operation result content.
/// </summary>
public sealed partial class McpOperatorConfirmationService(OrchestratorDbContext db, IDataProtectionProvider? protection = null, IMcpOperatorAuthorization? authorization = null) : IMcpOperatorConfirmationService
{
    private const int MinimumPlanLifetimeSeconds = 30;
    private const int MaximumPlanLifetimeSeconds = 600;
    private readonly OrchestratorDbContext _db = db;

    public async Task<McpOperatorConfirmationPlan> CreatePlanAsync(
        McpOperatorConfirmationPlanRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ValidatePreview(request);
        if (request.JobRequestHash is { } jobRequestHash && !IsSha256(jobRequestHash))
            throw new ArgumentException("The job replay request hash is invalid.");

        var now = DateTimeOffset.UtcNow;
        var expiresAtUtc = request.ExpiresAtUtc ?? now.AddMinutes(5);
        var lifetimeSeconds = (expiresAtUtc - now).TotalSeconds;
        if (lifetimeSeconds is < MinimumPlanLifetimeSeconds or > MaximumPlanLifetimeSeconds)
            throw new ArgumentOutOfRangeException(nameof(request), "Confirmation plans must expire between 30 seconds and 10 minutes after preview.");

        var planToken = NewOpaqueToken();
        var idempotencyKey = NewOpaqueToken();
        var access = request.Decision.Request;
        var record = new McpOperatorConfirmationPlanRecord
        {
            Id = Guid.NewGuid(),
            TokenHash = Hash(planToken),
            Environment = access.Environment,
            Subject = access.Principal.Subject,
            ClientId = ClientId(access),
            McpResource = access.McpResource,
            McpInstance = access.McpInstance,
            TenantId = access.TenantId,
            AgentId = access.AgentId,
            TargetSetDigest = access.TargetSetDigest!,
            PolicyId = PolicyId(request.Decision),
            PolicyVersion = PolicyVersion(request.Decision),
            OperationFamily = access.OperationFamily,
            Operation = access.Operation,
            ConfirmationClass = access.ConfirmationClass,
            PayloadHash = request.PayloadHash,
            JobRequestHash = request.JobRequestHash,
            IdempotencyKey = idempotencyKey,
            CreatedAtUtc = now,
            ExpiresAtUtc = expiresAtUtc,
            Version = 1
        };

        _db.McpOperatorConfirmationPlans.Add(record);
        await _db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        return new McpOperatorConfirmationPlan(
            planToken,
            idempotencyKey,
            record.ExpiresAtUtc,
            record.ConfirmationClass,
            record.PayloadHash,
            access.TargetSetDigest);
    }

    public async Task<McpOperatorConfirmationAdmission?> TryJobReplayAsync(string planToken, string idempotencyKey,
        string jobRequestHash, McpOperatorDecision currentDecision, CancellationToken cancellationToken)
    {
        if (!IsOpaqueToken(planToken) || !IsOpaqueToken(idempotencyKey) || !IsSha256(jobRequestHash) || !IsUsableDecision(currentDecision))
            return McpOperatorConfirmationAdmission.Denied("confirmation_plan_invalid");
        var plan = await _db.McpOperatorConfirmationPlans.AsNoTracking().SingleOrDefaultAsync(
            candidate => candidate.TokenHash == Hash(planToken), cancellationToken).ConfigureAwait(false);
        if (plan is null || plan.JobRequestHash is null) return null; // Old singleton receipts retain their existing format.
        var access = currentDecision.Request;
        if (plan.Operation != "netratel_job_runs/start" || plan.IdempotencyKey != idempotencyKey || plan.JobRequestHash != jobRequestHash ||
            plan.Environment != access.Environment || plan.Subject != access.Principal.Subject || plan.ClientId != ClientId(access) ||
            plan.McpResource != access.McpResource || plan.McpInstance != access.McpInstance || plan.TenantId != access.TenantId ||
            plan.AgentId != access.AgentId || plan.Operation != access.Operation || plan.OperationFamily != access.OperationFamily)
            return McpOperatorConfirmationAdmission.Denied("idempotency_conflict");
        var existing = await FindIdempotencyAsync(plan, cancellationToken).ConfigureAwait(false);
        // Expiration bounds unused previews. An already admitted receipt retains
        // its exact original identity, inputs and protected plan after group edits.
        return existing is null ? null : AdmissionFor(existing, plan);
    }

    public Task<McpOperatorConfirmationAdmission> ConfirmAsync(
        McpOperatorConfirmationRequest request,
        CancellationToken cancellationToken) => request.JobTargetQuotas is { Count: > 0 }
        ? ConfirmJobTargetsAsync(request, cancellationToken)
        : ConfirmCoreAsync(request, cancellationToken);

    private async Task<McpOperatorConfirmationAdmission> ConfirmJobTargetsAsync(
        McpOperatorConfirmationRequest request, CancellationToken cancellationToken)
    {
        var quotas = request.JobTargetQuotas!;
        if (request.JobTargetPlanDigest is not { Length: 64 } digest || !digest.All(char.IsAsciiHexDigit) ||
            quotas.Count > 10000 || quotas.Select(quota => quota.PolicyId).Distinct().Count() != quotas.Count ||
            quotas.Any(quota => quota.PolicyId == Guid.Empty || quota.PolicyVersion <= 0 || quota.TargetCount is < 1 or > 10000 ||
                quota.MaximumConcurrentJobTargets is <= 0))
            return McpOperatorConfirmationAdmission.Denied("job_target_quota_invalid");

        await using var transaction = _db.Database.IsRelational()
            ? await _db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken).ConfigureAwait(false)
            : null;
        // Lock in a stable order. All quota consumers and policy mutations use the
        // same persisted policy rows, so simultaneous whole-plan confirmations
        // cannot each observe the same remaining capacity.
        foreach (var quota in quotas.OrderBy(quota => quota.PolicyId))
        {
            var policy = _db.Database.IsRelational()
                ? await _db.McpOperatorPolicies.FromSqlInterpolated($"SELECT * FROM \"McpOperatorPolicies\" WHERE \"Id\" = {quota.PolicyId} FOR UPDATE")
                    .AsNoTracking().SingleOrDefaultAsync(cancellationToken).ConfigureAwait(false)
                : await _db.McpOperatorPolicies.AsNoTracking().SingleOrDefaultAsync(policy => policy.Id == quota.PolicyId, cancellationToken).ConfigureAwait(false);
            if (policy is null || policy.Version != quota.PolicyVersion || policy.DisabledAtUtc is not null ||
                policy.LifecycleState != McpOperatorPolicyLifecycleState.Active || policy.ExpiresAtUtc <= DateTimeOffset.UtcNow)
                return McpOperatorConfirmationAdmission.Denied("confirmation_plan_stale");
        }

        // The same source-row fence is used by both definition retirement paths.
        // Holding it through the admission commit makes the accepted material
        // visible to deletion before the source lock can be acquired elsewhere.
        if (request.JobSubmission is { } submitted &&
            (!await JobDefinitionMutationFence.LockActiveAsync(_db, checked((long)submitted.Snapshot.Definition.Job.Id), cancellationToken).ConfigureAwait(false) ||
             !await _db.Jobs.AsNoTracking().AnyAsync(job => job.Id == checked((long)submitted.Snapshot.Definition.Job.Id) &&
                 job.TenantId == request.CurrentDecision.Request.TenantId, cancellationToken).ConfigureAwait(false)))
            return McpOperatorConfirmationAdmission.Denied("job_not_found");

        var replay = await ConfirmCoreAsync(request with { ReplayOnly = true }, cancellationToken).ConfigureAwait(false);
        if (replay.IsReplay || replay.FailureCode is not null || request.ReplayOnly)
        {
            if (transaction is not null) await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            return replay;
        }
        if (request.JobSubmission?.Snapshot is { IsCanonical: true } canonical &&
            !await CanonicalReviewIsCurrentAsync(canonical, cancellationToken).ConfigureAwait(false))
            return McpOperatorConfirmationAdmission.Denied("confirmation_plan_stale");

        foreach (var quota in quotas.Where(quota => quota.MaximumConcurrentJobTargets.HasValue))
        {
            var active = await (from reserved in _db.Set<McpJobTargetReservationRecord>().AsNoTracking()
                                join admitted in _db.McpOperatorIdempotencyRecords.AsNoTracking() on reserved.IdempotencyId equals admitted.Id
                                where reserved.PolicyId == quota.PolicyId &&
                                    (admitted.Outcome == McpOperatorIdempotencyOutcome.Pending ||
                                     admitted.Outcome == McpOperatorIdempotencyOutcome.Succeeded &&
                                     _db.JobRuns.Any(run => run.IsAggregate && run.TenantId == admitted.TenantId &&
                                         (admitted.ResultReference == run.Id.ToString() || _db.McpOperatorJobRuns.Any(owned =>
                                             owned.IdempotencyId == admitted.Id && run.Id == owned.JobRunId)) &&
                                         run.Status != (int)JobRunState.Succeeded && run.Status != (int)JobRunState.Failed &&
                                         run.Status != (int)JobRunState.Cancelled && run.Status != (int)JobRunState.TimedOut &&
                                         run.Status != (int)JobRunState.Unknown))
                                select (long)reserved.TargetCount).SumAsync(cancellationToken).ConfigureAwait(false);
            if (active + quota.TargetCount > quota.MaximumConcurrentJobTargets)
                return McpOperatorConfirmationAdmission.Denied("job_target_quota_exhausted");
        }

        var confirmation = await ConfirmCoreAsync(request, cancellationToken).ConfigureAwait(false);
        if (confirmation.IsNewDispatch && confirmation.IdempotencyId is { } id)
        {
            foreach (var quota in quotas)
                _db.Add(new McpJobTargetReservationRecord
                { IdempotencyId = id, PolicyId = quota.PolicyId, TargetCount = quota.TargetCount, TargetPlanDigest = digest });
            if (request.JobSubmission is { } submission)
                await SaveReviewedSubmissionAsync(id, submission, request, cancellationToken).ConfigureAwait(false);
            await _db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        }
        if (transaction is not null) await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return confirmation;
    }

    private async Task<McpOperatorConfirmationAdmission> ConfirmCoreAsync(
        McpOperatorConfirmationRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!IsOpaqueToken(request.PlanToken) || !IsOpaqueToken(request.IdempotencyKey) || !IsSha256(request.PayloadHash))
            return McpOperatorConfirmationAdmission.Denied("confirmation_plan_invalid");
        if (!IsUsableDecision(request.CurrentDecision))
            return McpOperatorConfirmationAdmission.Denied(request.CurrentDecision.FailureCode ?? "target_policy_missing");

        var plan = await _db.McpOperatorConfirmationPlans.SingleOrDefaultAsync(
            candidate => candidate.TokenHash == Hash(request.PlanToken), cancellationToken).ConfigureAwait(false);
        if (plan is null)
            return McpOperatorConfirmationAdmission.Denied("confirmation_plan_invalid");

        var access = request.CurrentDecision.Request;
        var existing = await FindIdempotencyAsync(plan, cancellationToken).ConfigureAwait(false);
        // A successful target-profile write changes the profile-derived target digest.
        // Only an exact replay of that completed write may use the original digest.
        var completedTargetProfileReplay = request.ReplayOnly &&
            plan.Operation == "netratel_policy/upsert_target_profile" &&
            existing?.Outcome == McpOperatorIdempotencyOutcome.Succeeded;
        if (!PlanMatches(plan, request.CurrentDecision, request.PayloadHash, request.IdempotencyKey, completedTargetProfileReplay))
            return McpOperatorConfirmationAdmission.Denied("confirmation_plan_stale");
        if (plan.ExpiresAtUtc <= DateTimeOffset.UtcNow)
            return McpOperatorConfirmationAdmission.Denied("confirmation_plan_expired");

        if (existing is not null)
            return AdmissionFor(existing, plan);

        if (plan.ConsumedAtUtc is not null)
            return McpOperatorConfirmationAdmission.Denied("confirmation_plan_stale");

        if (request.ReplayOnly)
            return new McpOperatorConfirmationAdmission(false, false, null, null, null, null);

        var idempotency = new McpOperatorIdempotencyRecord
        {
            Id = Guid.NewGuid(),
            Environment = access.Environment,
            Subject = access.Principal.Subject,
            ClientId = ClientId(access),
            TenantId = access.TenantId,
            AgentId = access.AgentId,
            TargetSetDigest = access.TargetSetDigest!,
            PolicyId = PolicyId(request.CurrentDecision),
            PolicyVersion = PolicyVersion(request.CurrentDecision),
            OperationFamily = access.OperationFamily,
            Operation = access.Operation,
            IdempotencyKey = request.IdempotencyKey,
            PayloadHash = request.PayloadHash,
            Outcome = McpOperatorIdempotencyOutcome.Pending,
            CreatedAtUtc = DateTimeOffset.UtcNow,
            Version = 1
        };
        plan.ConsumedAtUtc = idempotency.CreatedAtUtc;
        plan.ConsumedIdempotencyId = idempotency.Id;
        plan.Version++;
        _db.McpOperatorIdempotencyRecords.Add(idempotency);

        try
        {
            await _db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            return new McpOperatorConfirmationAdmission(true, false, null, idempotency.Id, idempotency.Outcome, null);
        }
        catch (DbUpdateException)
        {
            _db.ChangeTracker.Clear();
            var concurrent = await FindIdempotencyAsync(plan, cancellationToken).ConfigureAwait(false);
            if (concurrent is null)
                throw;
            return AdmissionFor(concurrent, plan);
        }
    }

    public async Task CompleteAsync(
        Guid idempotencyId,
        McpOperatorIdempotencyOutcome outcome,
        string? resultReference,
        CancellationToken cancellationToken)
    {
        if (idempotencyId == Guid.Empty || outcome == McpOperatorIdempotencyOutcome.Pending ||
            !IsSafeResultReference(resultReference))
            throw new ArgumentException("A completed operator dispatch requires an identifier, terminal outcome, and an optional bounded result reference.");

        var record = await _db.McpOperatorIdempotencyRecords.SingleOrDefaultAsync(
            candidate => candidate.Id == idempotencyId, cancellationToken).ConfigureAwait(false)
            ?? throw new KeyNotFoundException("The operator idempotency admission was not found.");
        await _db.Entry(record).ReloadAsync(cancellationToken).ConfigureAwait(false);
        if (record.Outcome != McpOperatorIdempotencyOutcome.Pending)
        {
            if (record.Outcome != outcome || !string.Equals(record.ResultReference, resultReference, StringComparison.Ordinal))
                throw new InvalidOperationException("A completed operator dispatch cannot be overwritten by a conflicting result.");
            return;
        }

        record.Outcome = outcome;
        record.ResultReference = resultReference;
        record.CompletedAtUtc = DateTimeOffset.UtcNow;
        record.Version++;
        try { await _db.SaveChangesAsync(cancellationToken).ConfigureAwait(false); }
        catch (DbUpdateConcurrencyException)
        {
            await _db.Entry(record).ReloadAsync(cancellationToken).ConfigureAwait(false);
            if (record.Outcome != outcome || !string.Equals(record.ResultReference, resultReference, StringComparison.Ordinal)) throw;
        }
    }

    private async Task<McpOperatorIdempotencyRecord?> FindIdempotencyAsync(
        McpOperatorConfirmationPlanRecord plan,
        CancellationToken cancellationToken) =>
        await _db.McpOperatorIdempotencyRecords.SingleOrDefaultAsync(candidate =>
            candidate.Environment == plan.Environment &&
            candidate.Subject == plan.Subject &&
            candidate.ClientId == plan.ClientId &&
            candidate.TenantId == plan.TenantId &&
            candidate.OperationFamily == plan.OperationFamily &&
            candidate.Operation == plan.Operation &&
            candidate.IdempotencyKey == plan.IdempotencyKey,
            cancellationToken).ConfigureAwait(false);

    private static McpOperatorConfirmationAdmission AdmissionFor(
        McpOperatorIdempotencyRecord record,
        McpOperatorConfirmationPlanRecord plan)
    {
        if (record.PayloadHash != plan.PayloadHash || record.TargetSetDigest != plan.TargetSetDigest ||
            record.AgentId != plan.AgentId || record.PolicyId != plan.PolicyId || record.PolicyVersion != plan.PolicyVersion ||
            record.OperationFamily != plan.OperationFamily)
            return McpOperatorConfirmationAdmission.Denied("idempotency_conflict");

        return new McpOperatorConfirmationAdmission(
            false,
            true,
            null,
            record.Id,
            record.Outcome,
            record.ResultReference);
    }

    private static bool PlanMatches(
        McpOperatorConfirmationPlanRecord plan,
        McpOperatorDecision decision,
        string payloadHash,
        string idempotencyKey,
        bool allowTargetSetDigestDrift = false)
    {
        var access = decision.Request;
        return plan.Environment == access.Environment &&
               plan.Subject == access.Principal.Subject &&
               plan.ClientId == ClientId(access) &&
               string.Equals(plan.McpResource, access.McpResource, StringComparison.Ordinal) &&
               string.Equals(plan.McpInstance, access.McpInstance, StringComparison.Ordinal) &&
               plan.TenantId == access.TenantId &&
               plan.AgentId == access.AgentId &&
               (allowTargetSetDigestDrift || plan.TargetSetDigest == access.TargetSetDigest) &&
               plan.PolicyId == PolicyId(decision) &&
               plan.PolicyVersion == PolicyVersion(decision) &&
               plan.OperationFamily == access.OperationFamily &&
               plan.Operation == access.Operation &&
               plan.ConfirmationClass == access.ConfirmationClass &&
               plan.PayloadHash == payloadHash &&
               plan.IdempotencyKey == idempotencyKey;
    }

    private static void ValidatePreview(McpOperatorConfirmationPlanRequest request)
    {
        if (!IsUsableDecision(request.Decision) || !IsSha256(request.PayloadHash))
            throw new ArgumentException("A preview requires an allowed, target-frozen decision and canonical SHA-256 payload hash.", nameof(request));
    }

    private static bool IsUsableDecision(McpOperatorDecision decision)
    {
        if (!decision.IsAllowed) return false;
        var access = decision.Request;
        if (decision.AccountAuthority is { } account)
        {
            if (decision.MatchingPolicyIds.Count != 0 || decision.SelectedPolicyVersion is not null || !account.Matches(access))
                return false;
        }
        else if (decision.MatchingPolicyIds.Count != 1 || decision.MatchingPolicyIds[0] == Guid.Empty || decision.SelectedPolicyVersion is null or <= 0)
            return false;
        return access.ConfirmationClass != McpOperatorConfirmationClass.None &&
               IsSha256(access.TargetSetDigest) &&
               IsSafeIdentity(access.Principal.Subject) &&
               (access.Principal.ClientId is null || IsSafeIdentity(access.Principal.ClientId)) &&
               IsSafeIdentity(access.Operation) &&
               (!string.IsNullOrWhiteSpace(access.McpResource) ? IsSafeIdentity(access.McpResource) : true) &&
               (!string.IsNullOrWhiteSpace(access.McpInstance) ? IsSafeIdentity(access.McpInstance) : true);
    }

    // The existing confirmation tables have no policy foreign key. Empty/zero
    // explicitly means account authority, never a synthetic operator-policy row.
    // The account-specific resource binds its principal and is matched at confirm.
    private static Guid PolicyId(McpOperatorDecision decision) =>
        decision.AccountAuthority is not null ? Guid.Empty : decision.MatchingPolicyIds.Single();

    private static long PolicyVersion(McpOperatorDecision decision) =>
        decision.AccountAuthority is not null ? 0 : decision.SelectedPolicyVersion!.Value;

    private static string ClientId(McpOperatorAccessRequest access) => access.Principal.ClientId ?? string.Empty;

    private static string NewOpaqueToken() => Convert.ToBase64String(RandomNumberGenerator.GetBytes(32))
        .TrimEnd('=')
        .Replace('+', '-')
        .Replace('/', '_');

    private static string Hash(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    private static bool IsSha256(string? value) =>
        value is { Length: 64 } && value.All(char.IsAsciiHexDigit);

    private static bool IsOpaqueToken(string? value) =>
        value is { Length: >= 32 and <= 128 } &&
        value.All(character => char.IsAsciiLetterOrDigit(character) || character is '-' or '_');

    private static bool IsSafeIdentity(string? value) =>
        value is { Length: > 0 and <= 512 } && !value.Any(char.IsControl);

    private static bool IsSafeResultReference(string? value) =>
        value is null || (value.Length <= 512 && !value.Any(char.IsControl));
}
