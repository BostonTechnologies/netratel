using NetRatel.Application.Flows;
using NetRatel.Application.RatelDesk;
using NetRatel.Shared.Contracts.RatelDesk;
using NetRatel.Shared.SystemPairing;

namespace NetRatel.Infrastructure.RatelDesk;

public sealed class RatelDeskSupportGroupService(IRatelDeskConnectorStore connectors,
    IRatelDeskConnectorBindingStore bindings, IRatelDeskConnectorAuthorization authorization,
    IRatelDeskOutboundBindingResolver credentials, IRatelDeskQueueTransport queues, IRatelDeskReceiverTransport receiver,
    IFlowSourceIdentityResolver sourceIdentity)
{
    internal const string CreateScope = "rateldesk.incidents.create";

    public async Task<RatelDeskSupportGroupResult> SearchAsync(int tenantId, Guid connectorId, long? revision,
        FlowExecutionAuthorityDto authority, string? q, string? id, int take, CancellationToken ct)
    {
        if (q?.Length > RatelDeskSupportGroup.MaximumSearchLength || q?.Any(char.IsControl) == true ||
            id is not null && !RatelDeskSupportGroup.ValidId(id) || take is < 1 or > RatelDeskSupportGroup.MaximumResults)
            return new(RatelDeskSupportGroupStatus.InvalidQuery, "queue-query-invalid", []);
        if (!await authorization.CanExecuteAsync(authority.PrincipalId, authority.IntegrationCredentialId, tenantId, ct))
            return new(RatelDeskSupportGroupStatus.Denied, "connector-current-authority-denied", []);
        var connector = await connectors.GetAsync(tenantId, connectorId, ct);
        if (connector is null || revision is not null && connector.Revision != revision)
            return new(RatelDeskSupportGroupStatus.StaleConnector, "connector-revision-unavailable", []);
        if (!connector.Configuration.Enabled)
            return new(RatelDeskSupportGroupStatus.Unavailable, "connector-disabled", []);
        try
        {
            var authentication = await bindings.GetAuthenticationAsync(tenantId, connectorId, ct);
            var peer = await credentials.CaptureAsync(connector, authentication, await sourceIdentity.EnsureAsync(ct), ct);
            var bearer = await credentials.GetBearerAsync(connector, peer, CreateScope, ct);
            var capability = await queues.QueueCapabilitiesAsync(peer, bearer, ct);
            if (id is not null)
            {
                var receiptBearer = await credentials.GetBearerAsync(connector, peer, "rateldesk.incident-receipts.read", ct);
                var presentation = await receiver.CapabilitiesAsync(peer, receiptBearer, ct);
                if (presentation.AutomationPresentation is null)
                    return new(RatelDeskSupportGroupStatus.Unsupported, "incident-presentation-peer-incompatible", []);
            }
            var query = string.IsNullOrWhiteSpace(q) ? null : q.Trim();
            var groups = await queues.SearchQueuesAsync(peer, capability, bearer, query, id, take, ct);
            var code = groups.Count > 0 ? "queue-lookup-verified" : id is not null ? "queue-route-stale" : "queue-configuration-required";
            if (groups.Count == 0 && id is null && query is not null &&
                (await queues.SearchQueuesAsync(peer, capability, bearer, null, null, 1, ct)).Count > 0)
                code = "queue-no-match";
            var administration = await credentials.QueueAdministrationUrlAsync(peer, ct);
            var current = await credentials.CaptureAsync(connector, authentication, peer.SourceInstanceId, ct);
            if (!PairingRatelDeskBindingResolver.Same(peer, current))
                return new(RatelDeskSupportGroupStatus.StaleConnector, "connector-revision-unavailable", []);
            if (!await authorization.CanExecuteAsync(authority.PrincipalId, authority.IntegrationCredentialId, tenantId, ct))
                return new(RatelDeskSupportGroupStatus.Denied, "connector-current-authority-denied", []);
            return new(RatelDeskSupportGroupStatus.Available, code, groups) { AdministrationUrl = administration };
        }
        catch (Exception error) when (ExpectedLookupFailure(error, ct))
        {
            var status = LookupFailure(error);
            return new(status.Status, status.Code, []);
        }
    }

    internal static bool ExpectedLookupFailure(Exception error, CancellationToken caller) =>
        error is RatelDeskReceiverReadException or PairingException or HttpRequestException or IOException or InvalidDataException or
            System.Text.Json.JsonException or ArgumentException or InvalidOperationException or UnauthorizedAccessException ||
        error is OperationCanceledException && !caller.IsCancellationRequested;

    internal static RatelDeskQueueReadiness LookupFailure(Exception error) => error switch
    {
        RatelDeskReceiverReadException { Code: "receiver-queue-capability-unsupported" } rejected =>
            new(RatelDeskSupportGroupStatus.Unsupported, rejected.Code, null),
        RatelDeskReceiverReadException { Code: "receiver-identity-mismatch" } or InvalidDataException { Message: "receiver-binding-unverified" } or
            PairingException { Code: "connection-changed" or "connection-credential-mismatch" or "connection-revoked" or "pair-revoked" } or
            UnauthorizedAccessException { Message: "saved-incident-target-changed" or "captured-connection-no-longer-authorized" or "connection-changed-during-token-acquisition" } =>
            new(RatelDeskSupportGroupStatus.StaleConnector, "receiver-queue-binding-stale", null),
        UnauthorizedAccessException or PairingException { StatusCode: 401 or 403 } or RatelDeskReceiverReadException { HttpStatus: 401 or 403 } =>
            new(RatelDeskSupportGroupStatus.Denied, "receiver-queue-authority-denied", null),
        RatelDeskReceiverReadException { Code: "connector-busy" or "receiver-rate-limited" } busy =>
            new(RatelDeskSupportGroupStatus.Unavailable, busy.Code, null),
        PairingException { StatusCode: 429 } => new(RatelDeskSupportGroupStatus.Unavailable, "receiver-rate-limited", null),
        _ => new(RatelDeskSupportGroupStatus.Unavailable, "receiver-queue-lookup-unavailable", null)
    };

    internal static async Task<RatelDeskQueueReadiness> ProbeAsync(IRatelDeskQueueTransport transport,
        IRatelDeskOutboundBindingResolver credentials, RatelDeskConnectorState connector, RatelDeskSemanticPeer peer,
        TimeProvider clock, CancellationToken ct)
    {
        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(4), clock);
        using var request = CancellationTokenSource.CreateLinkedTokenSource(ct, budget.Token);
        try
        {
            var bearer = await credentials.GetBearerAsync(connector, peer, CreateScope, request.Token);
            var capability = await transport.QueueCapabilitiesAsync(peer, bearer, request.Token);
            var groups = await transport.SearchQueuesAsync(peer, capability, bearer, null, null, 1, request.Token);
            var url = await credentials.QueueAdministrationUrlAsync(peer, request.Token);
            return new(RatelDeskSupportGroupStatus.Available,
                groups.Count == 0 ? "queue-configuration-required" : "queue-lookup-verified", url);
        }
        catch (Exception error) when (ExpectedLookupFailure(error, ct))
        { return LookupFailure(error); }
    }

    internal static async Task<RatelDeskQueueCapability> RequireRouteAsync(IRatelDeskQueueTransport transport,
        RatelDeskSemanticPeer peer, string bearer, string queueId, CancellationToken ct)
    {
        var capability = await transport.QueueCapabilitiesAsync(peer, bearer, ct);
        var groups = await transport.SearchQueuesAsync(peer, capability, bearer, null, queueId, 1, ct);
        if (groups is not [{ Id: var id }] || id != queueId)
            throw new RatelDeskReceiverReadException("queue-not-authorized", 422, null);
        return capability;
    }
}
