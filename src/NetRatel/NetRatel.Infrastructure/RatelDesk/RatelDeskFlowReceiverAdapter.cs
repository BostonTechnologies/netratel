using Microsoft.Extensions.DependencyInjection;
using NetRatel.Application.Flows;
using NetRatel.Application.RatelDesk;
using NetRatel.Shared.SystemPairing;
using NetRatel.Shared.Contracts.RatelDesk;

namespace NetRatel.Infrastructure.RatelDesk;

public sealed class RatelDeskFlowReceiverAdapter(IRatelDeskConnectorStore connectors,
    IRatelDeskConnectorBindingStore bindings, IRatelDeskConnectorAuthorization authorization,
    IRatelDeskOutboundBindingResolver credentials, IRatelDeskReceiverTransport receiver,
    ReceiverPreparationBuilder builder, IFlowReceiverEvidenceStore evidenceStore, TimeProvider clock,
    IServiceScopeFactory? presentationScopes = null, IRatelDeskQueueTransport? queues = null)
    : IFlowReceiverDispatcher
{
    public Task<FlowReceiverPreparationResult> PrepareReceiverAsync(FlowIncidentActionDraft draft,
        DateTimeOffset originalCreatedAtUtc, CancellationToken ct) =>
        PrepareReceiverAsync(draft, originalCreatedAtUtc, draft.Event.Authority, ct);

    public async Task<FlowReceiverPreparationResult> PrepareReceiverAsync(FlowIncidentActionDraft draft,
        DateTimeOffset originalCreatedAtUtc, FlowExecutionAuthorityDto authority, CancellationToken ct)
    {
        var invalidStage = "receiver-preparation-invalid";
        try
        {
            if (!FlowContractValidation.ValidEnvelope(draft.Event) || draft.TenantId != draft.Event.TenantId ||
                !await authorization.CanExecuteAsync(authority.PrincipalId, authority.IntegrationCredentialId, draft.TenantId, ct))
                return new(FlowIncidentPreparationStatus.Denied, Code: "connector-current-authority-denied");
            var connector = await CurrentConnector(draft.TenantId, draft.ConnectorId, draft.ConnectorRevision, ct);
            var authentication = await bindings.GetAuthenticationAsync(draft.TenantId, draft.ConnectorId, ct);
            var peer = await credentials.CaptureAsync(connector, authentication, draft.SourceInstanceId, ct);
            var readBearer = await credentials.GetBearerAsync(connector, peer, "rateldesk.incident-receipts.read", ct);
            var capability = await receiver.CapabilitiesAsync(peer, readBearer, ct);
            var targetBearer = await credentials.GetBearerAsync(connector, peer, "rateldesk.incident-targets.read", ct);
            await receiver.ValidateTargetsAsync(peer, capability, targetBearer, ct);
            invalidStage = "receiver-queue-check-invalid";
            var queueCapability = draft.SupportGroup is { } selected
                ? await RatelDeskSupportGroupService.RequireRouteAsync(QueueTransport(), peer,
                    await credentials.GetBearerAsync(connector, peer, RatelDeskSupportGroupService.CreateScope, ct), selected.Id, ct)
                : null;
            // Reuse the historical stable description mapping exactly, rather than regenerate
            // old work from current labels/Flow versions. See captured RatelDeskFlowConnector.
            invalidStage = "invalid-incident-payload";
            var description = FlowIncidentSourcePresentation.Description(draft);
            var priority = FlowIncidentSourcePresentation.Priority(draft, connector.Configuration.Priorities);
            var body = RatelDeskPayload.Create(connector.Configuration, draft.Fields.Title, description, priority);
            var action = new FlowIncidentActionRequest(draft.TenantId, draft.RunId, draft.ActionNodeId,
                draft.ConnectorId, draft.ConnectorRevision, draft.SourceInstanceId, draft.IdempotencyKey, draft.Event,
                new(body.Title, body.Description, body.Priority),
                new(body.OrganizationId, body.CustomerId, body.AssignedToId, body.CategoryIds), true, "")
            { AssignedSupportGroupId = draft.SupportGroup?.Id };
            var presentation = draft.IncidentPresentation;
            if (queueCapability is not null && presentation is null)
            {
                presentation = capability.AutomationPresentation?.Standard;
                if (presentation is null)
                    return new(FlowIncidentPreparationStatus.Invalid, Code: "incident-presentation-peer-incompatible");
            }
            if (presentation is not null)
            {
                invalidStage = "receiver-presentation-invalid";
                if (presentationScopes is null) return new(FlowIncidentPreparationStatus.Unavailable, Code: "incident-presentation-unavailable");
                // Resolve new presentation dependencies only for explicitly opted-in actions. Legacy adapters retain their original dependency path.
                await using var presentationScope = presentationScopes.CreateAsyncScope();
                var source = presentationScope.ServiceProvider.GetRequiredService<AutomationIncidentContextBuilder>();
                var templates = presentationScope.ServiceProvider.GetRequiredService<RatelDeskIncidentTemplateClient>();
                if (presentation.Mode == AutomationTrace.Contracts.AuthoredIncidentContract.Mode)
                {
                    var library = presentationScope.ServiceProvider.GetRequiredService<IncidentReportLibrary>();
                    var definition = await library.ResolveAsync(draft.TenantId, presentation, false, ct);
                    var (context, reportEvidence) = await source.BuildAuthoredAsync(draft, priority, ct);
                    var prepared = await templates.RenderAndCheckAsync(connector, peer, presentation, context, definition, reportEvidence,
                        draft.SupportGroup?.Id, priority, ct);
                    action = action with { PresentationPayload = prepared.Trace, AuthoredReport = prepared.Report };
                }
                else
                {
                    var context = await source.BuildAsync(draft, ct);
                    _ = await templates.CheckAsync(connector, peer, capability, new(presentation, context), ct);
                    action = action with { PresentationPayload = new(AutomationTrace.Contracts.AutomationTraceContract.IncidentVersion,
                        new(peer.OrganizationId, peer.CustomerId, peer.AssignedToId, peer.CategoryIds, priority), presentation, context) };
                }
            }
            invalidStage = "receiver-payload-binding-invalid";
            action = action with { SemanticFingerprint = FlowContractValidation.Fingerprint(action) };
            if (!FlowContractValidation.ValidPrepared(action, draft))
                return new(FlowIncidentPreparationStatus.Invalid, Code: "invalid-incident-payload");
            var evidence = builder.Build(draft, action, peer, capability, originalCreatedAtUtc, null, queueCapability);
            return new(FlowIncidentPreparationStatus.Ready, action, evidence, "receiver-idempotency-verified");
        }
        catch (ConnectorAvailabilityException error)
        { return new(FlowIncidentPreparationStatus.Unavailable, Code: error.Message); }
        catch (UnauthorizedAccessException)
        { return new(FlowIncidentPreparationStatus.Denied, Code: "connector-current-authority-denied"); }
        catch (RatelDeskReceiverReadException error)
        {
            if (error.Code is "queue-not-authorized" or "receiver-queue-capability-unsupported")
                return new(FlowIncidentPreparationStatus.Invalid, Code: error.Code);
            if (error.HttpStatus is 401 or 403)
                return new(FlowIncidentPreparationStatus.Denied, Code: "receiver-current-authority-denied");
            if (error.HttpStatus is 400 or 409 or 422)
                return new(FlowIncidentPreparationStatus.Invalid, Code: "receiver-current-target-rejected");
            return new(FlowIncidentPreparationStatus.Unavailable, Code: "receiver-preparation-unavailable",
                RetryAfter: error.RetryAfter ?? TimeSpan.FromSeconds(5));
        }
        catch (PairingException error)
        {
            return error.StatusCode is 401 or 403 or 409 or 422
                ? new(FlowIncidentPreparationStatus.Denied, Code: "receiver-current-profile-denied")
                : new(FlowIncidentPreparationStatus.Unavailable, Code: "receiver-current-profile-unavailable", RetryAfter: TimeSpan.FromSeconds(5));
        }
        catch (Exception error) when (error is HttpRequestException or IOException or OperationCanceledException && !ct.IsCancellationRequested)
        { return new(FlowIncidentPreparationStatus.Unavailable, Code: "receiver-preparation-interrupted", RetryAfter: TimeSpan.FromSeconds(5)); }
        catch (KeyNotFoundException)
        { return new(FlowIncidentPreparationStatus.Invalid, Code: "incident-presentation-selection-stale"); }
        catch (InvalidOperationException error) when (error.Message == "incident-presentation-upgrade-rateldesk-v4")
        { return new(FlowIncidentPreparationStatus.Invalid, Code: error.Message); }
        catch (InvalidOperationException error) when (error.Message == "managed-origin-context-unavailable")
        { return new(FlowIncidentPreparationStatus.Invalid, Code: "managed-origin-context-unavailable"); }
        catch (Exception error) when (error is ArgumentException or InvalidOperationException or System.Text.Json.JsonException or InvalidDataException)
        { return new(FlowIncidentPreparationStatus.Invalid, Code: invalidStage); }
    }

    public Task<RatelDeskReceiverObservation> DispatchReceiverAsync(FlowRunLease lease, Guid nodeId,
        RatelDeskDispatchEvidence evidence, Func<CancellationToken, Task<FlowDispatchDecision>> recheckFlowGuard, CancellationToken ct) =>
        DispatchAsync(evidence, evidence.Prepared.ConnectorId, evidence.Prepared.ConnectorRevision, evidence.Prepared.Peer,
            lease.Event.Authority, recheckFlowGuard, token => evidenceStore.MarkPostAttemptAsync(lease, nodeId, token), ct);

    public async Task<RatelDeskSemanticPeer> CaptureRecoveryBindingAsync(int tenantId, Guid id, long revision, Guid source, CancellationToken ct)
    {
        var current = await CurrentConnector(tenantId, id, revision, ct);
        var authentication = await bindings.GetAuthenticationAsync(tenantId, id, ct);
        return await credentials.CaptureAsync(current, authentication, source, ct);
    }

    public static bool SameRecoveryRoute(RatelDeskSemanticPeer original, RatelDeskSemanticPeer current) =>
        PairingRatelDeskBindingResolver.Same(original with { LinkRevision = current.LinkRevision, GrantHash = current.GrantHash }, current);

    public Task<RatelDeskReceiverObservation> RecoverAsync(RatelDeskDispatchEvidence evidence, Guid id, long revision,
        RatelDeskSemanticPeer reviewedPeer, FlowExecutionAuthorityDto authority, bool receiptOnly,
        Func<CancellationToken, Task<FlowDispatchDecision>> recheckFlowGuard,
        Func<CancellationToken, Task<bool>> markAttempt, CancellationToken ct)
    {
        if (!SameRecoveryRoute(evidence.Prepared.Peer, reviewedPeer))
            return Task.FromResult(new RatelDeskReceiverObservation(RatelDeskReceiverObservationKind.AuthenticationRejected,
                "receiver-continuity-unverified"));
        return DispatchAsync(evidence, id, revision, reviewedPeer, authority, recheckFlowGuard, markAttempt, ct, receiptOnly);
    }

    private async Task<RatelDeskReceiverObservation> DispatchAsync(RatelDeskDispatchEvidence evidence,
        Guid connectorId, long connectorRevision, RatelDeskSemanticPeer peer, FlowExecutionAuthorityDto authority,
        Func<CancellationToken, Task<FlowDispatchDecision>> recheckFlowGuard, Func<CancellationToken, Task<bool>> markAttempt,
        CancellationToken ct, bool receiptOnly = false)
    {
        var prepared = evidence.Prepared;
        if (ReceiverPreparationBuilder.EvidenceHash(prepared) != prepared.EvidenceFingerprint)
            return new(RatelDeskReceiverObservationKind.Unavailable, "persisted-receiver-evidence-invalid");
        var current = await CurrentConnector(peer.LocalTenantId, connectorId, connectorRevision, ct);
        if (!await authorization.CanExecuteAsync(authority.PrincipalId, authority.IntegrationCredentialId, peer.LocalTenantId, ct))
            return new(RatelDeskReceiverObservationKind.AuthenticationRejected, "connector-current-authority-denied");
        var authored = prepared.PresentationContract == AutomationTrace.Contracts.AuthoredIncidentContract.Version;
        var readScope = authored ? ReceiverWireValidation.AuthoredReceiptScopes : "rateldesk.incident-receipts.read";
        var readBearer = await credentials.GetBearerAsync(current, peer, readScope, ct);
        if (evidence.MayHaveCommitted)
        {
            var lookup = await receiver.LookupAsync(prepared, readBearer, ct);
            // A read can outlive a tenant/owner grant or a semantic binding. Re-authorize
            // that captured peer after the await before accepting its committed receipt.
            current = await CurrentConnector(peer.LocalTenantId, connectorId, connectorRevision, ct);
            if (!await authorization.CanExecuteAsync(authority.PrincipalId, authority.IntegrationCredentialId, peer.LocalTenantId, ct))
                return new(RatelDeskReceiverObservationKind.AuthenticationRejected, "connector-current-authority-denied");
            await credentials.VerifyCredentialAsync(current, peer, readScope, ct);
            if (lookup.Kind != RatelDeskReceiverObservationKind.Missing) return lookup;
        }
        if (receiptOnly) return new(RatelDeskReceiverObservationKind.Missing, "receiver-receipt-missing");
        if (clock.GetUtcNow() >= prepared.AutomaticReplayUntilUtc ||
            evidence.Attempts >= NetRatel.Shared.Contracts.Flows.FlowLimits.MaximumActionAttempts)
            return new(RatelDeskReceiverObservationKind.Gone, "automatic-replay-horizon-exhausted");
        var capability = await receiver.CapabilitiesAsync(prepared.Peer, readBearer, ct);
        // Original evidence is not rewritten. Fresh observations must support its exact endpoints.
        if (capability.Endpoints != prepared.Capability.Endpoints ||
            capability.SourceNamespaceId != prepared.Peer.SourceNamespaceId ||
            capability.SourceInstanceId != prepared.Peer.SourceInstanceId ||
            capability.ReceiverInstanceId != prepared.Peer.ReceiverInstanceId)
            return new(RatelDeskReceiverObservationKind.Unavailable, "receiver-capability-drift");
        // Existing committed receipt was already checked above; this creation-time
        // validation cannot prevent authorized receipt reconciliation after category changes.
        var targetBearer = await credentials.GetBearerAsync(current, peer, "rateldesk.incident-targets.read", ct);
        await receiver.ValidateTargetsAsync(prepared.Peer, capability, targetBearer, ct);
        var gate = await recheckFlowGuard(ct);
        if (!gate.Allowed) return new(RatelDeskReceiverObservationKind.AuthenticationRejected, gate.Code);
        // Async target probes may have raced disable/rotation/mapping update.
        current = await CurrentConnector(peer.LocalTenantId, connectorId, connectorRevision, ct);
        var createScope = CreateScope(prepared);
        var createBearer = await credentials.GetBearerAsync(current, peer, createScope, ct);
        if (authored)
        {
            if (presentationScopes is null)
                return new(RatelDeskReceiverObservationKind.Unavailable, "incident-presentation-unavailable");
            await using var scope = presentationScopes.CreateAsyncScope();
            try
            {
                await scope.ServiceProvider.GetRequiredService<RatelDeskIncidentTemplateClient>()
                    .VerifyAuthoredAsync(prepared.Peer, createBearer, ct);
            }
            catch (InvalidOperationException error) when (error.Message == "incident-presentation-upgrade-rateldesk-v4")
            { return new(RatelDeskReceiverObservationKind.PayloadRejected, error.Message); }
        }
        if (prepared.AssignedSupportGroupId is { } group)
        {
            try
            {
                var currentQueue = await RatelDeskSupportGroupService.RequireRouteAsync(QueueTransport(), prepared.Peer, createBearer, group, ct);
                if (currentQueue != prepared.QueueCapability)
                    return new(RatelDeskReceiverObservationKind.Unavailable, "receiver-queue-capability-drift");
            }
            catch (RatelDeskReceiverReadException error) when (error.Code is "queue-not-authorized" or "receiver-queue-capability-unsupported")
            { return new(RatelDeskReceiverObservationKind.PayloadRejected, error.Code); }
            catch (RatelDeskReceiverReadException error) when (error.HttpStatus is 401 or 403)
            { return new(RatelDeskReceiverObservationKind.AuthenticationRejected, "receiver-queue-authority-denied"); }
        }
        gate = await recheckFlowGuard(ct);
        if (!gate.Allowed) return new(RatelDeskReceiverObservationKind.AuthenticationRejected, gate.Code);
        if (clock.GetUtcNow() >= prepared.AutomaticReplayUntilUtc)
            return new(RatelDeskReceiverObservationKind.Gone, "automatic-replay-horizon-exhausted");
        if (!await markAttempt(ct))
            return new(RatelDeskReceiverObservationKind.Unavailable, "action-lease-lost");
        // Persisted MayHaveCommitted and the exact POST-attempt count precede HTTP. A last
        // awaited local gate can still stop the send; it cannot clear durable uncertainty.
        gate = await recheckFlowGuard(ct);
        if (!gate.Allowed) return new(RatelDeskReceiverObservationKind.AuthenticationRejected, gate.Code);
        current = await CurrentConnector(peer.LocalTenantId, connectorId, connectorRevision, ct);
        if (!await authorization.CanExecuteAsync(authority.PrincipalId, authority.IntegrationCredentialId, peer.LocalTenantId, ct))
            return new(RatelDeskReceiverObservationKind.AuthenticationRejected, "connector-current-authority-denied");
        createBearer = await credentials.GetBearerAsync(current, peer, createScope, ct);
        gate = await recheckFlowGuard(ct);
        if (!gate.Allowed) return new(RatelDeskReceiverObservationKind.AuthenticationRejected, gate.Code);
        ct.ThrowIfCancellationRequested();
        if (clock.GetUtcNow() >= prepared.AutomaticReplayUntilUtc)
            return new(RatelDeskReceiverObservationKind.Gone, "automatic-replay-horizon-exhausted");
        return await receiver.CreateAsync(prepared, createBearer, ct);
    }

    private IRatelDeskQueueTransport QueueTransport() =>
        queues ?? throw new RatelDeskReceiverReadException("receiver-queue-capability-unsupported", 404, null);

    private static string CreateScope(RatelDeskReceiverPreparationV2 prepared)
    {
        if (prepared.PresentationContract == AutomationTrace.Contracts.AuthoredIncidentContract.Version)
            return ReceiverWireValidation.AuthoredCreateScopes;
        const string create = "rateldesk.incidents.create";
        // Custom rendering consumes both explicitly approved capabilities. Read the
        // frozen selection; credential acquisition still rechecks the current mapping.
        return prepared.PresentationContract is not null &&
            ReceiverWireValidation.PreparedPresentation(prepared)?.Presentation.Mode == "template"
            ? create + " rateldesk.incident-templates.read" : create;
    }

    private sealed class ConnectorAvailabilityException(string code) : UnauthorizedAccessException(code);

    private async Task<RatelDeskConnectorState> CurrentConnector(int tenant, Guid id, long revision, CancellationToken ct)
    {
        var connector = await connectors.GetAsync(tenant, id, ct);
        if (connector is null || connector.Revision != revision)
            throw new ConnectorAvailabilityException("connector-revision-unavailable");
        if (!connector.Configuration.Enabled)
            throw new ConnectorAvailabilityException("connector-disabled");
        if (!await authorization.CanExecuteAsync(connector.OwnerPrincipalId, null, tenant, ct))
            throw new ConnectorAvailabilityException("connector-owner-authority-denied");
        return connector;
    }
}
