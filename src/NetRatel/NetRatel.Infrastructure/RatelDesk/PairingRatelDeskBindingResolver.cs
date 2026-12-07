using NetRatel.Application.RatelDesk;
using NetRatel.Infrastructure.SystemPairing;
using NetRatel.Shared.SystemPairing;
using System.Text.Json;
namespace NetRatel.Infrastructure.RatelDesk;
public sealed class PairingRatelDeskBindingResolver(IRatelDeskConnectorStore connectors,
    IRatelDeskConnectorAuthorization authorization, PairingBusinessProfileService profiles,
    IFlowSourceIdentityResolver flowIdentity) : IRatelDeskOutboundBindingResolver
{
    public async Task<RatelDeskSemanticPeer> CaptureAsync(RatelDeskConnectorState connector,
        RatelDeskConnectorAuthentication authentication, Guid source, CancellationToken ct)
    {
        await CurrentAsync(connector, ct);
        if (authentication.Mode != RatelDeskAuthenticationMode.PairedSystem || !Guid.TryParseExact(authentication.ManagedLinkId, "D", out var mappingId) || mappingId != connector.Id)
            throw new UnauthorizedAccessException("paired-connection-required");
        var profile = await profiles.ResolveAsync(connector.TenantId, mappingId.ToString("D"), "rateldesk.incidents.create", ct);
        if (source != await flowIdentity.EnsureAsync(ct) || profile.Credential.SourceInstanceId != source.ToString("D") || profile.Mapping.RatelDeskOrganizationId != connector.Configuration.OrganizationId || profile.Mapping.RatelDeskCustomerId != connector.Configuration.CustomerId || profile.Peer.ApiOrigin != connector.Configuration.Origin)
            throw new UnauthorizedAccessException("saved-incident-target-changed");
        if (!Guid.TryParseExact(profile.Peer.ReceiverInstanceId, "D", out var receiver) || receiver == Guid.Empty || receiver.ToString("D") != profile.Peer.ReceiverInstanceId)
            throw new UnauthorizedAccessException("signed-receiver-identity-unavailable");
        return new(RatelDeskAuthenticationMode.PairedSystem, connector.TenantId, connector.Id, mappingId.ToString("D"), profile.Revision,
            profile.AuthorityHash, receiver.ToString("D"), profile.Mapping.RatelDeskOrganizationId, profile.Peer.ApiOrigin,
            profile.Credential.Issuer, profile.Credential.Audience, profile.Credential.TokenEndpoint, profile.Credential.ClientId,
            "netratel_to_rateldesk", source, mappingId, connector.Configuration.OrganizationId, connector.Configuration.CustomerId,
            connector.Configuration.AssignedToId, connector.Configuration.CategoryIds.Select(x => x.ToString("D")).Order(StringComparer.Ordinal).ToArray())
        {
            SemanticGrantHash = SemanticGrant(profile.Mapping, profile.Peer.InstallationId, profile.PairAdministratorId,
                profile.AdministratorId, profile.Credential)
        };
    }
    public Task<string> GetBearerAsync(RatelDeskConnectorState connector, RatelDeskSemanticPeer captured, string scope, CancellationToken ct) =>
        ResolveBearerAsync(connector, captured, scope, ct, reuseReceiverToken: true);

    public Task VerifyCredentialAsync(RatelDeskConnectorState connector, RatelDeskSemanticPeer captured, string scope, CancellationToken ct) =>
        ResolveBearerAsync(connector, captured, scope, ct, reuseReceiverToken: false);

    public async Task<string?> QueueAdministrationUrlAsync(RatelDeskSemanticPeer captured, CancellationToken ct)
    {
        var profile = await profiles.ResolveAsync(captured.LocalTenantId, captured.LinkId!, RatelDeskSupportGroupService.CreateScope, ct);
        if (profile.Revision != captured.LinkRevision || profile.AuthorityHash != captured.GrantHash ||
            profile.MappingId != captured.SourceNamespaceId || profile.Credential.ClientId != captured.ClientId ||
            profile.Peer.ApiOrigin != captured.ApiBaseUrl)
            throw new UnauthorizedAccessException("captured-connection-no-longer-authorized");
        var origin = PairingTransport.Origin(profile.Peer.WebOrigin);
        return $"{origin}/admin/integration?tab=connections&queueMapping={profile.MappingId:D}";
    }

    private async Task<string> ResolveBearerAsync(RatelDeskConnectorState connector, RatelDeskSemanticPeer captured,
        string scope, CancellationToken ct, bool reuseReceiverToken)
    {
        var current = await CaptureAsync(connector, connector.Authentication!, captured.SourceInstanceId, ct);
        if (!SameApprovedRoute(current, captured)) throw new UnauthorizedAccessException("captured-connection-no-longer-authorized");
        var profile = await profiles.ResolveAsync(connector.TenantId, captured.LinkId!, scope, ct);
        if (profile.Revision != current.LinkRevision || profile.AuthorityHash != current.GrantHash || profile.Credential.ClientId != current.ClientId)
            throw new UnauthorizedAccessException("connection-changed-during-token-acquisition");
        // Resolve the live profile before and after reuse. The receiver authenticates
        // its current grant and credential revision on every protected request.
        var bearer = await profiles.GetAccessTokenAsync(profile, scope, ct, reuseReceiverToken);
        var after = await CaptureAsync(connector, connector.Authentication!, captured.SourceInstanceId, ct);
        if (!Same(after, current)) throw new UnauthorizedAccessException("connection-changed-during-token-acquisition");
        return bearer;
    }
    public static bool Same(RatelDeskSemanticPeer a, RatelDeskSemanticPeer b) => JsonSerializer.Serialize(a) == JsonSerializer.Serialize(b);

    public static bool SameApprovedRoute(RatelDeskSemanticPeer original, RatelDeskSemanticPeer current)
    {
        if (original.SemanticGrantHash is null || current.SemanticGrantHash is null)
            return Same(original with { SemanticGrantHash = null }, current with { SemanticGrantHash = null });
        return Same(original with { LinkRevision = current.LinkRevision, GrantHash = current.GrantHash, ClientId = current.ClientId }, current);
    }

    internal static string SemanticGrant(PairingMapping mapping, string peerInstallationId, string? pairAdministrator,
        string administrator, PairingBusinessCredential credential) => PairingService.Hash(JsonSerializer.Serialize(new
    {
        Mapping = mapping with { Name = "" }, peerInstallationId, pairAdministrator, administrator,
        credential.Issuer, credential.Audience, credential.TokenEndpoint, credential.SourceInstanceId, credential.SourceNamespaceId,
        Scopes = credential.Scopes.Order(StringComparer.Ordinal)
    }, PairingTransport.Json));
    private async Task CurrentAsync(RatelDeskConnectorState expected, CancellationToken ct)
    {
        var current = await connectors.GetAsync(expected.TenantId, expected.Id, ct);
        if (current is null || !current.Configuration.Enabled || current.Revision != expected.Revision || current.OwnerPrincipalId != expected.OwnerPrincipalId || current.Authentication != expected.Authentication || !await authorization.CanExecuteAsync(current.OwnerPrincipalId, null, current.TenantId, ct))
            throw new UnauthorizedAccessException("connector-current-owner-or-revision-denied");
    }
}
