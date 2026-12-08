using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using NetRatel.Application.Flows;
using NetRatel.Application.RatelDesk;
using NetRatel.Infrastructure.Flows;
using NetRatel.Infrastructure.Persistence;
using NetRatel.Infrastructure.RatelDesk;
using NetRatel.Shared.Contracts.Flows;
using NetRatel.Shared.SystemPairing;

namespace NetRatel.API.Services.IncidentDeliveries;

public sealed partial class IncidentDeliveryRecovery
{
    internal static readonly TimeSpan WorkDeadline = TimeSpan.FromMinutes(2);

    internal async Task<(long Id, Guid Token)?> ClaimAsync(CancellationToken ct)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var entry = await Journal.FromSqlInterpolated($"""
            SELECT * FROM "IncidentDeliveryResolutions"
            WHERE "Resolution" = 1 OR ("Resolution" = 2 AND "LeaseExpiresAtUtc" <= CURRENT_TIMESTAMP)
            ORDER BY "Id" LIMIT 1 FOR UPDATE SKIP LOCKED
            """).SingleOrDefaultAsync(ct);
        if (entry is null) return null;
        var leaseToken = Guid.NewGuid();
        entry.Resolution = IncidentDeliveryResolution.Processing;
        entry.LeaseToken = leaseToken;
        entry.LeaseExpiresAtUtc = time.GetUtcNow() + WorkDeadline + TimeSpan.FromSeconds(30);
        entry.Code = "retry-processing";
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        return (entry.Id, leaseToken);
    }

    internal async Task ExecuteAsync(long id, Guid lease, CancellationToken ct)
    {
        var recovery = await Active(id, lease).AsNoTracking().SingleOrDefaultAsync(ct);
        if (recovery is null) return;
        var action = await db.FlowActions.AsNoTracking().SingleOrDefaultAsync(row => row.TenantId == recovery.TenantId &&
            row.RunId == recovery.RunId && row.NodeId == recovery.NodeId, ct);
        var run = await db.FlowRuns.AsNoTracking().SingleOrDefaultAsync(row => row.TenantId == recovery.TenantId && row.Id == recovery.RunId, ct);
        var draft = Parse<FlowIncidentActionDraft>(action?.DraftJson);
        if (draft is not { Kind: FlowActionKind.RatelDeskIncident } || run?.CompletedAtUtc is null || run.LeaseToken is not null ||
            run.OccurrenceId != recovery.OccurrenceId || action?.ReceiptJson is not null ||
            action?.Status is not (FlowActionStatus.Failed or FlowActionStatus.DeliveryUnknown))
        {
            await FinishAsync(id, lease, "delivery-active", null, null, null, ct);
            return;
        }
        var late = recovery.Decision == IncidentDeliveryDecision.LateFirstDelivery;
        if (late && (action is null || recovery.ConnectorId != draft.ConnectorId || !NeverDispatched(action, null) ||
            await db.Set<FlowReceiverEvidenceRecord>().AnyAsync(row => row.TenantId == recovery.TenantId &&
                row.RunId == recovery.RunId && row.NodeId == recovery.NodeId, ct)))
        {
            await FinishAsync(id, lease, "late-first-delivery-unavailable", null, null, null, ct);
            return;
        }

        var authority = new FlowExecutionAuthorityDto(recovery.Actor, recovery.IntegrationCredentialId);
        var principal = FlowAuthorityPrincipal.Create(authority);
        async Task<FlowDispatchDecision> Gate(CancellationToken token)
        {
            var visibility = await queries.GetVisibilityAsync(recovery.TenantId, principal, token);
            if (!visibility.Resolve || !visibility.CanReadSource(draft.Event.ExecutionEvent?.SourceKind) ||
                !await connectorAccess.CanExecuteAsync(authority.PrincipalId, authority.IntegrationCredentialId, recovery.TenantId, token) ||
                late && !await services.GetRequiredService<IFlowExecutionAuthorityVerifier>().AuthorizeAsync(recovery.TenantId, draft.Event.Authority, token))
                return new(false, "delivery-authority-denied");
            return await Active(id, lease).AnyAsync(token)
                ? new(true, "delivery-authorized") : new(false, "action-lease-lost");
        }

        var permit = await Gate(ct);
        if (!permit.Allowed)
        {
            await FinishAsync(id, lease, permit.Code, null, null, null, ct);
            return;
        }
        if (recovery.ConnectorId is not { } connector || recovery.ConnectorRevision is not { } revision ||
            Parse<RatelDeskSemanticPeer>(recovery.PeerJson) is not { } peer)
        {
            await FinishAsync(id, lease, "receiver-continuity-unverified", null, null, null, ct);
            return;
        }
        var prepared = Parse<RatelDeskReceiverPreparationV2>(recovery.PreparationJson);
        var request = Parse<FlowIncidentActionRequest>(recovery.ActionJson);
        var origin = late ? recovery.RequestedAtUtc : await VerifiedPreparationOriginAsync(run, recovery.NodeId, prepared, ct);

        async Task<bool> MarkPost(CancellationToken token)
        {
            if (!(await Gate(token)).Allowed) return false;
            var now = time.GetUtcNow();
            var changed = await Active(id, lease)
                .Where(row => row.PostLeaseToken != lease && row.PreparationJson != null &&
                    row.PreviousAttempts + row.PostAttempts < FlowLimits.MaximumActionAttempts)
                .ExecuteUpdateAsync(update => update.SetProperty(row => row.PostLeaseToken, lease)
                    .SetProperty(row => row.LastAttemptUtc, now)
                    .SetProperty(row => row.PostAttempts, row => row.PostAttempts + 1)
                    .SetProperty(row => row.MayHaveCommitted, true), token);
            return changed == 1;
        }

        RatelDeskReceiverObservation observation;
        try
        {
            if (prepared is null && !recovery.MayHaveCommitted && recovery.PreviousAttempts + recovery.PostAttempts == 0 &&
                time.GetUtcNow() < origin + FlowLimits.MaximumRetryAge)
            {
                var preparation = await adapter.PrepareReceiverAsync(draft with { ConnectorId = connector, ConnectorRevision = revision },
                    origin, authority, ct);
                if (preparation is not { Status: FlowIncidentPreparationStatus.Ready, Evidence: { } frozen, Action: { } frozenAction })
                {
                    await FinishAsync(id, lease, preparation.Code ?? "receiver-preparation-unavailable", null, null, null, ct);
                    return;
                }
                if (!PairingRatelDeskBindingResolver.Same(frozen.Peer, peer))
                {
                    await FinishAsync(id, lease, "receiver-continuity-unverified", null, null, null, ct);
                    return;
                }
                var persisted = await Active(id, lease).Where(row => row.PreparationJson == null && !row.MayHaveCommitted)
                    .ExecuteUpdateAsync(update => update
                        .SetProperty(row => row.PreparationJson, JsonSerializer.Serialize(frozen, Json))
                        .SetProperty(row => row.ActionJson, JsonSerializer.Serialize(frozenAction, Json)), ct);
                if (persisted != 1) return;
                (prepared, request) = (frozen, frozenAction);
            }

            if (prepared is null || request is null || !ReceiverPreparedBinding.Valid(prepared, request, draft with
                { ConnectorId = prepared.ConnectorId, ConnectorRevision = prepared.ConnectorRevision }, origin, fingerprint))
            {
                await FinishAsync(id, lease, "historical-receiver-evidence-unavailable", null, null, null, ct);
                return;
            }

            var startedAt = time.GetUtcNow();
            if (startedAt >= ReceiptLookupUntil(origin, prepared))
            {
                await FinishAsync(id, lease, "receiver-receipt-retention-expired", null, null, null, ct);
                return;
            }
            var attempts = recovery.PreviousAttempts + recovery.PostAttempts;
            var receiptOnly = attempts >= FlowLimits.MaximumActionAttempts || startedAt >= prepared.AutomaticReplayUntilUtc;
            var evidence = new RatelDeskDispatchEvidence(prepared, recovery.MayHaveCommitted, attempts, recovery.LastAttemptUtc);
            observation = await adapter.RecoverAsync(evidence, connector, revision, peer, authority, receiptOnly, Gate, MarkPost, ct);
            if (observation.Kind == RatelDeskReceiverObservationKind.PossibleCommit && (await Gate(ct)).Allowed)
            {
                var lookup = await adapter.RecoverAsync(evidence with { MayHaveCommitted = true }, connector, revision, peer, authority,
                    receiptOnly: true, Gate, MarkPost, ct);
                if (lookup.Kind == RatelDeskReceiverObservationKind.Committed) observation = lookup;
            }
        }
        catch (UnauthorizedAccessException)
        { observation = new(RatelDeskReceiverObservationKind.AuthenticationRejected, "receiver-current-authority-denied"); }
        catch (PairingException error)
        {
            observation = new(RatelDeskReceiverObservationKind.Unavailable,
                error.StatusCode is 401 or 403 ? "receiver-current-authority-denied" : "receiver-current-profile-unavailable");
        }
        catch (Exception error) when (error is RatelDeskReceiverReadException or HttpRequestException or IOException or InvalidDataException or JsonException)
        { observation = new(RatelDeskReceiverObservationKind.TransientReadFailure, "receiver-operation-interrupted"); }

        var finalGate = await Gate(ct);
        await FinishAsync(id, lease, finalGate.Allowed ? observation.Code : finalGate.Code,
            finalGate.Allowed ? observation.Receipt : null, prepared, request, ct);
    }

    private IQueryable<IncidentDeliveryResolutionRecord> Active(long id, Guid lease) => Journal.Where(row =>
        row.Id == id && row.Resolution == IncidentDeliveryResolution.Processing && row.LeaseToken == lease &&
        row.LeaseExpiresAtUtc > time.GetUtcNow());

    internal async Task FinishInterruptedAsync(long id, Guid lease, CancellationToken ct) =>
        await FinishAsync(id, lease, "receiver-operation-interrupted", null, null, null, ct);

    private async Task FinishAsync(long id, Guid lease, string code, RatelDeskVerifiedReceipt? receipt,
        RatelDeskReceiverPreparationV2? prepared, FlowIncidentActionRequest? action, CancellationToken ct)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var entry = await Journal.FromSqlInterpolated($"""
            SELECT * FROM "IncidentDeliveryResolutions" WHERE "Id" = {id} AND "LeaseToken" = {lease}
                AND "Resolution" = 2 AND "LeaseExpiresAtUtc" > CURRENT_TIMESTAMP FOR UPDATE
            """).SingleOrDefaultAsync(ct);
        if (entry is null) return;
        if (receipt is not null && prepared is not null && action is not null)
        {
            var verified = ReceiverWireValidation.Receipt(Encoding.UTF8.GetBytes(receipt.ExactAcceptedBodyJson), receipt.Location, prepared);
            entry.ReceiptJson = JsonSerializer.Serialize(verified, Json);
            entry.MayHaveCommitted = false;
            entry.Resolution = IncidentDeliveryResolution.Recovered;
            AutomationReferenceProjection.QueueReceipt(db, prepared, verified, action);
        }
        else entry.Resolution = IncidentDeliveryResolution.RetryFailed;
        entry.Code = IncidentDeliveryDiagnostic.SafeCode(code);
        entry.FinishedAtUtc = time.GetUtcNow();
        entry.LeaseToken = null;
        entry.LeaseExpiresAtUtc = null;
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
    }
}

internal sealed class IncidentDeliveryRecoveryWorker(IServiceScopeFactory scopes, TimeProvider time,
    ILogger<IncidentDeliveryRecoveryWorker> log) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(3), time);
        do
        {
            try
            {
                for (var index = 0; index < IncidentDeliveryLimits.MaximumBatch; index++)
                {
                    await using var claimScope = scopes.CreateAsyncScope();
                    var claim = await claimScope.ServiceProvider.GetRequiredService<IncidentDeliveryRecovery>().ClaimAsync(stoppingToken);
                    if (claim is null) break;
                    await ProcessAsync(claim.Value.Id, claim.Value.Token, stoppingToken);
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { return; }
            catch (Exception error)
            { log.LogWarning("Incident delivery recovery storage is unavailable ({ExceptionType}).", error.GetType().Name); }
        }
        while (await timer.WaitForNextTickAsync(stoppingToken));
    }

    private async Task ProcessAsync(long id, Guid lease, CancellationToken stoppingToken)
    {
        using var deadline = new CancellationTokenSource(IncidentDeliveryRecovery.WorkDeadline, time);
        using var operation = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken, deadline.Token);
        try
        {
            await using var scope = scopes.CreateAsyncScope();
            await scope.ServiceProvider.GetRequiredService<IncidentDeliveryRecovery>().ExecuteAsync(id, lease, operation.Token);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { throw; }
        catch (Exception error)
        {
            log.LogWarning("Incident delivery recovery {DeliveryRecoveryId} was interrupted ({ExceptionType}).", id, error.GetType().Name);
            await using var completion = scopes.CreateAsyncScope();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10), time);
            await completion.ServiceProvider.GetRequiredService<IncidentDeliveryRecovery>().FinishInterruptedAsync(id, lease, timeout.Token);
        }
    }
}
