using System.Security.Claims;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using NetRatel.API.Services.Monitoring;
using NetRatel.Application.Flows;
using NetRatel.Application.RatelDesk;
using NetRatel.Infrastructure.Flows;
using NetRatel.Infrastructure.Identity.Authorization;
using NetRatel.Infrastructure.Persistence;
using NetRatel.Infrastructure.RatelDesk;
using NetRatel.Shared.Contracts.Flows;
using NetRatel.Shared.SystemPairing;

namespace NetRatel.API.Services.IncidentDeliveries;

public sealed partial class IncidentDeliveryRecovery(OrchestratorDbContext db, IncidentDeliveryQueries queries,
    IRatelDeskConnectorStore connectors, IRatelDeskConnectorAuthorization connectorAccess,
    RatelDeskFlowReceiverAdapter adapter, IRatelDeskReceiverFingerprint fingerprint,
    IServiceProvider services, TimeProvider time)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private DbSet<IncidentDeliveryResolutionRecord> Journal => db.Set<IncidentDeliveryResolutionRecord>();

    public static bool ValidRequest(IncidentDeliveryResolutionRequest? request) =>
        request is { OperationId: var id, Reason: { Length: > 0 and <= IncidentDeliveryLimits.MaximumReasonLength } reason,
            Items: { Count: > 0 and <= IncidentDeliveryLimits.MaximumBatch } items } && id != Guid.Empty &&
        Enum.IsDefined(request.Decision) && !string.IsNullOrWhiteSpace(reason) && !reason.Any(char.IsControl) &&
        items.All(item => item?.Id is { RunId: var run, ActionId: var action } && run != Guid.Empty && action != Guid.Empty &&
            (IsRecovery(request.Decision) || item.CorrectedConnector is null) &&
            (item.CorrectedConnector is null || item.CorrectedConnector is { Id: var connector, Revision: > 0 } && connector != Guid.Empty) &&
            (item.PreviewToken is null || item.PreviewToken is { Length: 64 } token && token.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f'))) &&
        items.Select(item => item.Id).Distinct().Count() == items.Count;

    private static bool IsRecovery(IncidentDeliveryDecision decision) =>
        decision is IncidentDeliveryDecision.Retry or IncidentDeliveryDecision.LateFirstDelivery;

    public async Task<IReadOnlyList<IncidentDeliveryItemOutcome>?> ReviewAsync(int tenant, ClaimsPrincipal user,
        IncidentDeliveryResolutionRequest request, bool confirm, CancellationToken ct)
    {
        var visibility = await queries.GetVisibilityAsync(tenant, user, ct);
        var actor = new FlowExecutionAuthorityDto(user.FindFirst("netratel_principal_id")?.Value ?? "",
            user.FindFirst("netratel_integration_credential_id")?.Value);
        if (!visibility.Resolve || !FlowContractValidation.ValidAuthority(actor)) return null;
        var results = new Dictionary<IncidentDeliveryId, IncidentDeliveryItemOutcome>();
        var clearPlans = new List<Plan>();
        foreach (var item in request.Items)
        {
            ct.ThrowIfCancellationRequested();
            var plan = await ReadPlanAsync(tenant, actor, visibility, request, item, ct);
            if (plan is null)
            {
                results[item.Id] = Outcome(item.Id, false, "delivery-not-found");
                continue;
            }
            if (confirm && await PriorOutcomeAsync(plan, actor, request, item, ct) is { } prior)
            {
                results[item.Id] = prior;
                continue;
            }
            if (plan.Error is not null)
            {
                results[item.Id] = plan.ToOutcome();
                continue;
            }
            if (request.Decision == IncidentDeliveryDecision.DiscardAndClear)
                clearPlans.Add(plan);
            else
            {
                var reviewed = WithToken(plan, actor, request);
                results[item.Id] = confirm ? await ConfirmDeliveryAsync(reviewed, request, item, actor, ct) : reviewed.ToOutcome();
            }
        }
        foreach (var occurrence in clearPlans.GroupBy(plan => plan.Run.OccurrenceId))
        {
            var items = occurrence.ToArray();
            try
            {
                var outcomes = await ReviewClearAsync(tenant, user, actor, request, items, confirm, ct);
                foreach (var outcome in outcomes) results[outcome.Id] = outcome;
            }
            catch (MonitoringApiException error)
            {
                foreach (var plan in items) results[plan.Id] = plan.ToOutcome(error.Code);
            }
        }
        return request.Items.Select(item => results[item.Id]).ToArray();
    }

    private async Task<Plan?> ReadPlanAsync(int tenant, FlowExecutionAuthorityDto actor, IncidentDeliveryQueries.Visibility visibility,
        IncidentDeliveryResolutionRequest request, IncidentDeliverySelection item, CancellationToken ct)
    {
        var action = await db.FlowActions.AsNoTracking().SingleOrDefaultAsync(row =>
            row.TenantId == tenant && row.RunId == item.Id.RunId && row.NodeId == item.Id.ActionId, ct);
        var run = await db.FlowRuns.AsNoTracking().SingleOrDefaultAsync(row => row.TenantId == tenant && row.Id == item.Id.RunId, ct);
        var draft = Parse<FlowIncidentActionDraft>(action?.DraftJson);
        // Execution ingress stores the admission key on the run and the original event ID in the envelope.
        if (action is null || run is null || draft is not { Kind: FlowActionKind.RatelDeskIncident } ||
            draft.TenantId != tenant || draft.RunId != run.Id || draft.ActionNodeId != item.Id.ActionId ||
            draft.Event.OccurrenceId != run.OccurrenceId || (draft.Event.SourceAdmissionKey ?? draft.Event.EventId) != run.EventId ||
            draft.Event.FlowVersionId != run.FlowVersionId ||
            !visibility.CanReadSource(draft.Event.ExecutionEvent?.SourceKind)) return null;
        var receiver = await db.Set<FlowReceiverEvidenceRecord>().AsNoTracking().SingleOrDefaultAsync(row =>
            row.TenantId == tenant && row.RunId == run.Id && row.NodeId == item.Id.ActionId, ct);
        var latest = await Journal.AsNoTracking().Where(row => row.TenantId == tenant && row.RunId == run.Id && row.NodeId == item.Id.ActionId)
            .OrderByDescending(row => row.Id).FirstOrDefaultAsync(ct);
        var originalPrepared = Parse<RatelDeskReceiverPreparationV2>(receiver?.PreparationJson);
        var currentOriginal = await connectors.GetAsync(tenant, draft.ConnectorId, ct);
        var oldMapping = currentOriginal?.Revision == draft.ConnectorRevision ? currentOriginal.Configuration : null;
        var original = new IncidentDeliveryBinding(new(draft.ConnectorId, draft.ConnectorRevision), oldMapping?.Name,
            originalPrepared?.Peer.OrganizationId ?? oldMapping?.OrganizationId,
            originalPrepared?.Peer.CustomerId ?? oldMapping?.CustomerId, draft.SupportGroup);

        var attempts = latest is null ? action.Attempts : latest.PreviousAttempts + latest.PostAttempts;
        var uncertain = action.Status == FlowActionStatus.DeliveryUnknown || receiver?.MayHaveCommitted == true ||
            receiver?.FirstPostAttemptAtUtc is not null || latest?.MayHaveCommitted == true || attempts > 0;
        var plan = new Plan(item.Id, run, action, draft, receiver, latest, original, attempts, uncertain);
        var status = Eligibility(run, action, receiver, latest);
        if (status is not null) return plan with { Error = status };
        if (!IsRecovery(request.Decision)) return plan;
        plan = plan with { ResendUntilUtc = run.CreatedAtUtc + FlowLimits.MaximumRetryAge };
        if (!await connectorAccess.CanExecuteAsync(actor.PrincipalId, actor.IntegrationCredentialId, tenant, ct))
            return plan with { Error = "delivery-authority-denied" };
        if (await Journal.AnyAsync(row => row.TenantId == tenant && row.OccurrenceId == run.OccurrenceId &&
            row.Resolution == IncidentDeliveryResolution.Cleared, ct))
            return plan with { Error = "delivery-resolved" };

        var priorPreparation = Parse<RatelDeskReceiverPreparationV2>(latest?.PreparationJson) ?? originalPrepared;
        var priorAction = Parse<FlowIncidentActionRequest>(latest?.ActionJson) ?? Parse<FlowIncidentActionRequest>(action.PreparedJson);
        var origin = await VerifiedPreparationOriginAsync(run, draft.ActionNodeId, priorPreparation, ct);
        var valid = priorPreparation is not null && priorAction is not null && ValidPreparation(plan, priorPreparation, priorAction, origin);
        if (uncertain && !valid)
            return plan with { Error = "historical-receiver-evidence-unavailable" };

        var now = time.GetUtcNow();
        var late = request.Decision == IncidentDeliveryDecision.LateFirstDelivery;
        var canStartLate = now >= plan.ResendUntilUtc && latest is null && NeverDispatched(action, receiver);
        if (late && !canStartLate) return plan with { Error = "late-first-delivery-unavailable" };
        if (late && !await services.GetRequiredService<IFlowExecutionAuthorityVerifier>().AuthorizeAsync(tenant, draft.Event.Authority, ct))
            return plan with { Error = "delivery-authority-denied" };

        var correctedPin = item.CorrectedConnector ?? original.Connector;
        if (late && correctedPin.Id != draft.ConnectorId)
            return plan with { Error = "late-first-delivery-connection-mismatch" };
        var corrected = correctedPin.Id == draft.ConnectorId ? currentOriginal : await connectors.GetAsync(tenant, correctedPin.Id, ct);
        if (corrected is null || corrected.Revision != correctedPin.Revision)
            return plan with { Error = "connector-revision-unavailable" };
        plan = plan with { Corrected = new(correctedPin, corrected.Configuration.Name, corrected.Configuration.OrganizationId,
            corrected.Configuration.CustomerId, draft.SupportGroup) };
        if (!corrected.Configuration.Enabled) return plan with { Error = "connector-disabled" };
        RatelDeskSemanticPeer peer;
        try
        {
            peer = await adapter.CaptureRecoveryBindingAsync(tenant, correctedPin.Id, correctedPin.Revision, draft.SourceInstanceId, ct);
        }
        catch (Exception error) when (error is UnauthorizedAccessException or PairingException or IOException or InvalidOperationException)
        { return plan with { Error = "receiver-continuity-unverified" }; }
        var reuse = valid && RatelDeskFlowReceiverAdapter.SameRecoveryRoute(priorPreparation!.Peer, peer);
        if (uncertain && !reuse)
            return plan with { Error = "receiver-continuity-unverified" };
        if (late) return plan with { Peer = peer };

        var deadline = reuse ? priorPreparation!.AutomaticReplayUntilUtc : plan.ResendUntilUtc!.Value;
        var canResend = attempts < FlowLimits.MaximumActionAttempts && now < deadline;
        var canLookUp = uncertain && reuse && now < ReceiptLookupUntil(origin, priorPreparation!);
        plan = plan with { ResendUntilUtc = deadline, ReceiptLookupOnly = !canResend && canLookUp };
        if (!canResend && !canLookUp)
            return plan with { Error = canStartLate && correctedPin.Id == draft.ConnectorId
                ? "late-first-delivery-available" : uncertain && reuse ? "receiver-receipt-retention-expired"
                : attempts >= FlowLimits.MaximumActionAttempts ? "delivery-attempt-limit-reached" : "delivery-resend-window-expired" };
        return plan with { Peer = peer, Preparation = reuse ? priorPreparation : null, PreparedAction = reuse ? priorAction : null };
    }

    private static bool NeverDispatched(FlowActionRecord action, FlowReceiverEvidenceRecord? receiver) =>
        action is { Status: FlowActionStatus.Failed, Attempts: 0, LastAttemptAtUtc: null, PreparedJson: null, ReceiptJson: null } &&
        receiver is null;

    private static DateTimeOffset ReceiptLookupUntil(DateTimeOffset origin, RatelDeskReceiverPreparationV2 preparation) =>
        origin.AddSeconds(Math.Min(preparation.Capability.MinimumReceiptRetentionSeconds, ReceiverWireValidation.MinimumRetention));

    private async Task<DateTimeOffset> VerifiedPreparationOriginAsync(FlowRunRecord run, Guid actionId,
        RatelDeskReceiverPreparationV2? preparation, CancellationToken ct)
    {
        if (preparation is null || preparation.OriginalActionCreatedAtUtc <= run.CreatedAtUtc) return run.CreatedAtUtc;
        var lateStart = preparation.OriginalActionCreatedAtUtc;
        var authorized = await Journal.AnyAsync(row => row.TenantId == run.TenantId && row.RunId == run.Id &&
            row.NodeId == actionId && row.Decision == IncidentDeliveryDecision.LateFirstDelivery &&
            row.RequestedAtUtc == lateStart && row.PreparationJson != null, ct);
        return authorized ? lateStart : run.CreatedAtUtc;
    }

    private bool ValidPreparation(Plan plan, RatelDeskReceiverPreparationV2 preparation, FlowIncidentActionRequest action, DateTimeOffset origin)
    {
        if (preparation.ConnectorId == plan.Draft.ConnectorId && preparation.ConnectorRevision == plan.Draft.ConnectorRevision &&
            plan.Receiver is { } original && plan.Latest?.PreparationJson is null &&
            (original.EvidenceFingerprint != preparation.EvidenceFingerprint || original.ReceiverIdempotencyKey != preparation.ReceiverIdempotencyKey ||
                original.ReceiverFingerprint != preparation.ReceiverFingerprint || original.AutomaticReplayUntilUtc != preparation.AutomaticReplayUntilUtc))
            return false;
        return ReceiverPreparedBinding.Valid(preparation, action, plan.Draft with
        { ConnectorId = preparation.ConnectorId, ConnectorRevision = preparation.ConnectorRevision }, origin, fingerprint);
    }

    private static string? Eligibility(FlowRunRecord run, FlowActionRecord action,
        FlowReceiverEvidenceRecord? receiver, IncidentDeliveryResolutionRecord? latest)
    {
        if (action.ReceiptJson is not null || receiver?.FullReceiptJson is not null || latest?.Resolution is
            IncidentDeliveryResolution.Recovered or IncidentDeliveryResolution.Discarded or IncidentDeliveryResolution.Cleared)
            return "delivery-resolved";
        if (run.CompletedAtUtc is not null && run.LeaseToken is null &&
            action.Status is FlowActionStatus.Pending or FlowActionStatus.Dispatching or FlowActionStatus.RetryWaiting)
            return "delivery-parent-terminal";
        if (run.CompletedAtUtc is null || run.LeaseToken is not null ||
            action.Status is not (FlowActionStatus.Failed or FlowActionStatus.DeliveryUnknown) ||
            latest?.Resolution is IncidentDeliveryResolution.Queued or IncidentDeliveryResolution.Processing)
            return "delivery-active";
        return null;
    }

    private async Task<IncidentDeliveryItemOutcome?> PriorOutcomeAsync(Plan plan, FlowExecutionAuthorityDto actor,
        IncidentDeliveryResolutionRequest request, IncidentDeliverySelection item, CancellationToken ct)
    {
        var prior = await Journal.AsNoTracking().SingleOrDefaultAsync(row => row.TenantId == plan.Run.TenantId &&
            row.RunId == plan.Id.RunId && row.NodeId == plan.Id.ActionId && row.OperationId == request.OperationId, ct);
        if (prior is null) return null;
        if (prior.Actor != actor.PrincipalId || prior.IntegrationCredentialId != actor.IntegrationCredentialId ||
            prior.Reason != request.Reason.Trim() || prior.Decision != request.Decision || prior.PreviewToken != item.PreviewToken)
            return plan.ToOutcome("preview-changed");
        return Outcome(plan.Id, true, prior.Code) with { OccurrenceId = plan.Run.OccurrenceId, Resolution = prior.Resolution };
    }

    private async Task<IncidentDeliveryItemOutcome> ConfirmDeliveryAsync(Plan plan, IncidentDeliveryResolutionRequest request,
        IncidentDeliverySelection item, FlowExecutionAuthorityDto actor, CancellationToken ct)
    {
        if (item.PreviewToken != plan.Token) return plan.ToOutcome("preview-changed");
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        await LockOccurrenceAsync(db, plan.Run.TenantId, plan.Run.OccurrenceId, ct);
        if (await PriorOutcomeAsync(plan, actor, request, item, ct) is { } prior) return prior;
        var conflict = await RecheckAsync(db, plan, ct);
        if (conflict is not null) return plan.ToOutcome(conflict);
        if (IsRecovery(request.Decision) &&
            await Journal.AnyAsync(row => row.TenantId == plan.Run.TenantId && row.OccurrenceId == plan.Run.OccurrenceId &&
                row.Resolution == IncidentDeliveryResolution.Cleared, ct))
            return plan.ToOutcome("delivery-resolved");
        var entry = NewEntry(plan, actor, request);
        Journal.Add(entry);
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        return Outcome(plan.Id, true, entry.Code) with { OccurrenceId = plan.Run.OccurrenceId, Resolution = entry.Resolution };
    }

    private IncidentDeliveryResolutionRecord NewEntry(Plan plan, FlowExecutionAuthorityDto actor, IncidentDeliveryResolutionRequest request)
    {
        var now = time.GetUtcNow();
        var retry = IsRecovery(request.Decision);
        var clear = request.Decision == IncidentDeliveryDecision.DiscardAndClear;
        return new()
        {
            TenantId = plan.Run.TenantId, RunId = plan.Id.RunId, NodeId = plan.Id.ActionId, OccurrenceId = plan.Run.OccurrenceId,
            OperationId = request.OperationId, Decision = request.Decision, Actor = actor.PrincipalId, IntegrationCredentialId = actor.IntegrationCredentialId,
            Reason = request.Reason.Trim(), PreviewToken = plan.Token!, RequestedAtUtc = now, FinishedAtUtc = retry ? null : now,
            ConnectorId = plan.Corrected?.Connector.Id, ConnectorRevision = plan.Corrected?.Connector.Revision,
            PeerJson = plan.Peer is null ? null : JsonSerializer.Serialize(plan.Peer, Json),
            ActionJson = plan.PreparedAction is null ? null : JsonSerializer.Serialize(plan.PreparedAction, Json),
            PreparationJson = plan.Preparation is null ? null : JsonSerializer.Serialize(plan.Preparation, Json),
            Resolution = retry ? IncidentDeliveryResolution.Queued : clear ? IncidentDeliveryResolution.Cleared : IncidentDeliveryResolution.Discarded,
            Code = retry ? "retry-queued" : clear ? "alert-cleared" : plan.Uncertain ? "delivery-discarded-unknown" : "delivery-discarded",
            PreviousAttempts = plan.Attempts,
            LastAttemptUtc = plan.Latest?.LastAttemptUtc ?? plan.Action.LastAttemptAtUtc,
            MayHaveCommitted = plan.Uncertain
        };
    }

    private static async Task<string?> RecheckAsync(OrchestratorDbContext context, Plan plan, CancellationToken ct)
    {
        // Whole-flow dispatch always fences the run row. Keep that same boundary for a manual decision.
        var run = await context.FlowRuns.FromSqlInterpolated($"""
            SELECT * FROM "FlowRuns" WHERE "TenantId" = {plan.Run.TenantId} AND "Id" = {plan.Run.Id} FOR UPDATE
            """).AsNoTracking().SingleOrDefaultAsync(ct);
        if (run is null || run.CompletedAtUtc != plan.Run.CompletedAtUtc || run.Fence != plan.Run.Fence || run.LeaseToken is not null)
            return "preview-changed";
        var actionMatches = await context.FlowActions.AnyAsync(row => row.TenantId == run.TenantId && row.RunId == run.Id &&
            row.NodeId == plan.Id.ActionId && row.Status == plan.Action.Status && row.Attempts == plan.Action.Attempts &&
            row.LastAttemptAtUtc == plan.Action.LastAttemptAtUtc && row.PreparedJson == plan.Action.PreparedJson && row.ReceiptJson == null, ct);
        var latest = await context.Set<IncidentDeliveryResolutionRecord>().Where(row => row.TenantId == run.TenantId &&
            row.RunId == run.Id && row.NodeId == plan.Id.ActionId).MaxAsync(row => (long?)row.Id, ct);
        return actionMatches && latest == plan.Latest?.Id ? null : "preview-changed";
    }

    private static Task LockOccurrenceAsync(OrchestratorDbContext context, int tenant, Guid occurrence, CancellationToken ct)
    {
        var key = tenant.ToString(System.Globalization.CultureInfo.InvariantCulture) + ":" + occurrence.ToString("D");
        return context.Database.ExecuteSqlInterpolatedAsync($"SELECT pg_advisory_xact_lock(hashtextextended({key}, {869870L}))", ct);
    }

    private static Plan WithToken(Plan plan, FlowExecutionAuthorityDto actor, IncidentDeliveryResolutionRequest request,
        ClearFence? clear = null) => plan with
    {
        Clear = clear,
        Token = FlowContractValidation.Hash(JsonSerializer.SerializeToUtf8Bytes(new
        {
            plan.Id, plan.Run.Fence, plan.Run.TenantId, plan.Run.CompletedAtUtc, plan.Action.Status,
            plan.Attempts, Latest = plan.Latest?.Id, OriginalEvidence = plan.Receiver?.EvidenceFingerprint,
            Prepared = plan.Preparation?.EvidenceFingerprint, plan.Original, plan.Corrected, plan.Peer, plan.ResendUntilUtc, plan.ReceiptLookupOnly,
            request.OperationId, request.Decision, Reason = request.Reason.Trim(), actor, clear
        }, Json))
    };

    internal static T? Parse<T>(string? json) where T : class => json is null ? null : JsonSerializer.Deserialize<T>(json, Json);

    private static IncidentDeliveryItemOutcome Outcome(IncidentDeliveryId id, bool eligible, string code) =>
        new(id, eligible, code, IncidentDeliveryDiagnostic.Explain(code));

    private sealed record Plan(IncidentDeliveryId Id, FlowRunRecord Run, FlowActionRecord Action, FlowIncidentActionDraft Draft,
        FlowReceiverEvidenceRecord? Receiver, IncidentDeliveryResolutionRecord? Latest, IncidentDeliveryBinding Original,
        int Attempts, bool Uncertain, string? Error = null, IncidentDeliveryBinding? Corrected = null, RatelDeskSemanticPeer? Peer = null,
        RatelDeskReceiverPreparationV2? Preparation = null, FlowIncidentActionRequest? PreparedAction = null, string? Token = null,
        ClearFence? Clear = null, DateTimeOffset? ResendUntilUtc = null, bool ReceiptLookupOnly = false)
    {
        public IncidentDeliveryItemOutcome ToOutcome(string? error = null)
        {
            var code = error ?? Error ?? "review-ready";
            return Outcome(Id, code == "review-ready", code) with
            { Original = Original, Corrected = Corrected, PreviewToken = code == "review-ready" ? Token : null,
                OccurrenceId = Run.OccurrenceId, ActivePublishedVersion = Clear?.PublishedVersion, Resolution = Latest?.Resolution,
                AttemptCount = Attempts, ResendUntilUtc = ResendUntilUtc, ReceiptLookupOnly = ReceiptLookupOnly };
        }
    }
}
