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
            var groups = await queues.SearchQueuesAsync(peer, capability, bearer, q, id, take, ct);
            var current = await credentials.CaptureAsync(connector, authentication, peer.SourceInstanceId, ct);
            if (!PairingRatelDeskBindingResolver.Same(peer, current) ||
                !await authorization.CanExecuteAsync(authority.PrincipalId, authority.IntegrationCredentialId, tenantId, ct))
                return new(RatelDeskSupportGroupStatus.Denied, "connector-current-authority-denied", []);
            return new(RatelDeskSupportGroupStatus.Available, "queue-lookup-verified", groups);
        }
        catch (RatelDeskReceiverReadException error) when (error.Code == "receiver-queue-capability-unsupported")
        { return new(RatelDeskSupportGroupStatus.Unsupported, error.Code, []); }
        catch (Exception error) when (error is UnauthorizedAccessException or PairingException { StatusCode: 401 or 403 } or
            RatelDeskReceiverReadException { HttpStatus: 401 or 403 })
        { return new(RatelDeskSupportGroupStatus.Denied, "receiver-queue-authority-denied", []); }
        catch (RatelDeskReceiverReadException error) when (error.Code is "connector-busy" or "receiver-rate-limited")
        { return new(RatelDeskSupportGroupStatus.Unavailable, error.Code, []); }
        catch (PairingException error) when (error.StatusCode == 429)
        { return new(RatelDeskSupportGroupStatus.Unavailable, "receiver-rate-limited", []); }
        catch (Exception error) when (error is RatelDeskReceiverReadException or PairingException or
            HttpRequestException or IOException or InvalidDataException or System.Text.Json.JsonException or ArgumentException or
            InvalidOperationException or OperationCanceledException && !ct.IsCancellationRequested)
        { return new(RatelDeskSupportGroupStatus.Unavailable, "receiver-queue-lookup-unavailable", []); }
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
