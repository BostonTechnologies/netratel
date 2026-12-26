using NetRatel.Application.Presence;
using NetRatel.Infrastructure.Persistence;

namespace NetRatel.API.Gateway;

internal sealed class GatewayReadinessSnapshot(IReadOnlyList<GatewayCapabilityReadiness> items)
{
    private readonly Dictionary<(ClientKey Client, GatewayCapability Capability), GatewayCapabilityReadiness> _items =
        items.ToDictionary(item => (item.Lease.Owner.Client, item.Lease.Capability));

    public static async Task<GatewayReadinessSnapshot?> ReadAsync(IServiceProvider services,
        IReadOnlyCollection<ClientKey> clients, CancellationToken ct) =>
        services.GetService<IGatewayCapabilityReadinessReader>() is { } reader
            ? new(await reader.ReadAsync(clients, ct).ConfigureAwait(false))
            : null;

    public GatewayTerminalAvailability? Terminal(ClientKey client, ClientPresenceSnapshot? presence)
    {
        var entry = GetCurrent(client, GatewayCapability.Terminal, presence);
        if (entry is null) return null;
        var (lease, metadata) = entry;
        return new GatewayTerminalAvailability(lease.Owner.ConnectionId, checked((ulong)lease.Owner.Epoch), metadata.NegotiatedValues,
            metadata.RegisteredAtUtc, metadata.SupportsIdempotentClose, lease.RegistrationId)
        {
            WindowsSavedAccounts = metadata.WindowsSavedAccounts,
            UnixSavedAccounts = metadata.UnixSavedAccounts
        };
    }

    public GatewayFileGatewayAvailability? File(ClientKey client, ClientPresenceSnapshot? presence)
    {
        var entry = GetCurrent(client, GatewayCapability.File, presence);
        if (entry is null) return null;
        var (lease, metadata) = entry;
        return new GatewayFileGatewayAvailability(lease.Owner.ConnectionId, checked((ulong)lease.Owner.Epoch), metadata.NegotiatedValues,
            metadata.RegisteredAtUtc) { RegistrationId = lease.RegistrationId };
    }

    internal static ClientPresenceSnapshot? CommittedPresence(ClientKey client, ClientPresenceSnapshot? presence) =>
        presence is { IsAuthoritative: true, Source: "postgres-committed-presence" } && presence.Client == client ? presence : null;

    private GatewayCapabilityReadiness? GetCurrent(ClientKey client, GatewayCapability capability, ClientPresenceSnapshot? presence)
    {
        // The independent presence read can advance after the readiness batch.
        // Do not project metadata from the previous connection in that window.
        if (CommittedPresence(client, presence) is not { Status: ClientPresenceStatus.Online, ConnectionEpoch: > 0 } current ||
            !_items.TryGetValue((client, capability), out var item) || current.ConnectionId != item.Lease.Owner.ConnectionId ||
            current.ConnectionEpoch != item.Lease.Owner.Epoch) return null;
        return item;
    }
}
