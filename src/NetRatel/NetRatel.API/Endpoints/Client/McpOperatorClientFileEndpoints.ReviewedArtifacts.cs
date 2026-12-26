using NetRatel.API.Gateway;
using NetRatel.Application.Presence;
using NetRatel.Infrastructure.Persistence;

namespace NetRatel.API.Endpoints.Client;

public static partial class McpOperatorClientFileEndpoints
{
    private const string ArtifactPlanPrefix = "a1_";
    private const string ArtifactPlanPurpose = "file-artifact-registration/v1";

    private static async Task<GatewayCapabilityRouteResolution> ResolveArtifactCollectionRouteAsync(HttpContext http,
        McpOperatorFileRouteContext context, Guid? expectedRegistration, CancellationToken cancellationToken)
    {
        if (http.RequestServices.GetService<GatewayCapabilityRouter>() is not { } router) return default;
        var client = new ClientKey(context.TenantId, context.AgentId);
        var route = await router.ResolveAsync(http, client, GatewayCapability.File,
            () => Failure("capability_unavailable", context), cancellationToken, expectedRegistration,
            () => Failure("confirmation_plan_stale", context)).ConfigureAwait(false);
        if (route.Response is not null) return route;
        var sessions = http.RequestServices.GetRequiredService<IAgentFileGatewaySessionRegistry>();
        if (route.Lease is { } owner && sessions is IAgentFileRegistrationBoundReads &&
            sessions.GetAvailability(client) is { } local && local.RegistrationId == owner.RegistrationId &&
            local.ConnectionId == owner.Owner.ConnectionId && local.ConnectionEpoch == (ulong)owner.Owner.Epoch)
            return route;
        return new(Response: Failure(expectedRegistration is null ? "capability_unavailable" : "confirmation_plan_stale", context));
    }
}
