using NetRatel.API.Security.Authorization;
using NetRatel.Application.Presence;
using NetRatel.Infrastructure.Persistence;
using NetRatel.Shared.Contracts.Secrets;
using Npgsql;

namespace NetRatel.API.Gateway;

internal static class BrowserTerminalRoutingMiddleware
{
    private static readonly object TrustedSession = new();
    private static readonly TimeSpan DirectoryBudget = TimeSpan.FromSeconds(3);

    internal static bool IsLocal(GatewayCapabilityRouter router, GatewayBrowserTerminalRoute route) =>
        router.ReplicaId == route.ReplicaId && router.InstanceId == route.InstanceId;

    internal static void SetAuthorizedRoute(HttpContext http, GatewayBrowserTerminalRoute route) => http.Items[TrustedSession] = route;

    internal static ExecutionIdentitySetting? RunAs(GatewayBrowserTerminalRoute route) => route.RunAsMode is { } mode
        ? new ExecutionIdentitySetting((ExecutionIdentityMode)mode, route.CredentialProfileId) { BoundMappingRevision = route.MappingRevision }
        : null;

    internal static bool Matches(GatewayBrowserTerminalRoute route, GatewayTerminalSession? session) =>
        session is not null && session.SessionId == route.SessionId && route.Generation > 0 &&
        session.Generation == (ulong)route.Generation && new ClientKey(session.TenantId, session.AgentId) == route.Client &&
        string.Equals(session.ShellType, route.Shell, StringComparison.OrdinalIgnoreCase) && session.AccountOwner == route.AccountOwner &&
        session.RequestedRunAs?.CredentialProfileId == route.CredentialProfileId && (int?)session.RequestedRunAs?.Mode == route.RunAsMode &&
        session.RequestedRunAs?.BoundMappingRevision == route.MappingRevision;

    internal static async Task InvokeAsync(HttpContext http, RequestDelegate next)
    {
        var router = http.RequestServices.GetService<GatewayCapabilityRouter>();
        if (router is null || http.GetEndpoint()?.Metadata.GetMetadata<GatewayBrowserTerminalRouteMetadata>() is null ||
            !http.Request.RouteValues.ContainsKey("sessionId"))
        {
            await next(http).ConfigureAwait(false);
            return;
        }

        if (!router.IsPrivateIngress(http) && http.WebSockets.IsWebSocketRequest &&
            http.User.HasClaim("auth_mode", "local") && http.Request.Headers.TryGetValue("Origin", out var origin) &&
            (origin.Count != 1 || !Uri.TryCreate(origin[0], UriKind.Absolute, out var requested) ||
             !Uri.TryCreate($"{http.Request.Scheme}://{http.Request.Host}", UriKind.Absolute, out var actual) ||
             !string.Equals(requested.AbsoluteUri, actual.AbsoluteUri, StringComparison.OrdinalIgnoreCase)))
        {
            http.Response.StatusCode = StatusCodes.Status403Forbidden;
            return;
        }


        if (http.Items.TryGetValue(TrustedSession, out var trusted) && trusted is GatewayBrowserTerminalRoute session &&
            !http.Items.ContainsKey(TerminalSessionAccessHandler.UnavailableRestoreHandle))
        {
            var route = await router.ResolveBrowserSessionAsync(http, session, () => Results.NotFound(), http.RequestAborted).ConfigureAwait(false);
            if (route.Response is { } response)
            {
                await response.ExecuteAsync(http).ConfigureAwait(false);
                return;
            }
        }
        else if (router.IsPrivateIngress(http))
        {
            http.Response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }

        await next(http).ConfigureAwait(false);
    }

    internal static async Task RegisterAsync(HttpContext http, GatewayCapabilityRouter router, IAgentTerminalSessionRegistry terminals,
        GatewayTerminalSession session, CancellationToken ct)
    {
        var route = new GatewayBrowserTerminalRoute(session.SessionId, new ClientKey(session.TenantId, session.AgentId),
            checked((long)session.Generation), router.ReplicaId, router.InstanceId, session.ShellType, session.AccountOwner,
            session.RequestedRunAs?.CredentialProfileId, (int?)session.RequestedRunAs?.Mode, session.RequestedRunAs?.BoundMappingRevision);
        try
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
            deadline.CancelAfter(DirectoryBudget);
            var directory = http.RequestServices.GetRequiredService<IGatewayBrowserTerminalDirectory>();
            if (await directory.RegisterAsync(route, deadline.Token).ConfigureAwait(false))
            {
                if (terminals is not AgentTerminalSessionRegistry native || native.TrackBrowserRoute(route)) return;
                await directory.ForgetAsync(route, deadline.Token).ConfigureAwait(false);
            }
        }
        catch (Exception error) when (!ct.IsCancellationRequested && error is NpgsqlException or TimeoutException or OperationCanceledException)
        {
            http.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger(nameof(BrowserTerminalRoutingMiddleware))
                .LogWarning("Browser terminal registration could not be saved ({FailureType}).", error.GetType().Name);
        }

        throw new TerminalGatewayActionException("terminal_transport_unavailable", "The terminal session could not be registered for browser routing.");
    }
}
