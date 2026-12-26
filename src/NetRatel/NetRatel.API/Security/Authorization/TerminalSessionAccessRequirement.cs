using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using NetRatel.API.Gateway;
using NetRatel.API.Services.Secrets;
using NetRatel.Application.Presence;
using NetRatel.Infrastructure.Identity.Authorization;
using NetRatel.Infrastructure.Persistence;
using NetRatel.Shared.Contracts.Access;
using Npgsql;

namespace NetRatel.API.Security.Authorization;

public sealed class TerminalSessionAccessRequirement : IAuthorizationRequirement
{
}

/// <summary>
/// Resolves the tenant from the actual terminal session before evaluating the
/// caller's effective TerminalAccess grant. An unknown session has no tenant
/// scope, so tenant-only grants cannot probe opaque session identifiers.
/// </summary>
public sealed class TerminalSessionAccessHandler(
    IAgentTerminalSessionRegistry terminals,
    IEffectiveAccessService access)
    : AuthorizationHandler<TerminalSessionAccessRequirement>
{
    internal static readonly object UnavailableRestoreHandle = new();
    internal static readonly object RestoreLookupMetadata = new();

    protected override async Task HandleRequirementAsync(
        AuthorizationHandlerContext context,
        TerminalSessionAccessRequirement requirement)
    {
        if (context.User.Identity?.IsAuthenticated != true || context.Resource is not HttpContext http)
        {
            return;
        }

        if (!http.Request.RouteValues.TryGetValue("sessionId", out var routeValue) ||
            routeValue is not string sessionId ||
            string.IsNullOrWhiteSpace(sessionId))
        {
            return;
        }

        var router = http.RequestServices.GetService<GatewayCapabilityRouter>();
        GatewayBrowserTerminalRoute? route = null;
        if (router is not null)
        {
            try
            {
                using var lookup = CancellationTokenSource.CreateLinkedTokenSource(http.RequestAborted);
                lookup.CancelAfter(TimeSpan.FromSeconds(3));
                route = await http.RequestServices.GetRequiredService<IGatewayBrowserTerminalDirectory>()
                    .FindAsync(sessionId, lookup.Token).ConfigureAwait(false);
            }
            catch (Exception error) when (!http.RequestAborted.IsCancellationRequested && error is NpgsqlException or TimeoutException or OperationCanceledException)
            {
                http.RequestServices.GetRequiredService<ILogger<TerminalSessionAccessHandler>>()
                    .LogWarning("Browser terminal session lookup failed ({FailureType}).", error.GetType().Name);
                return;
            }
        }

        var remoteSession = router is not null && route is not null && !BrowserTerminalRoutingMiddleware.IsLocal(router, route);
        var session = remoteSession ? null : terminals.Get(sessionId);
        var missingLocalOwner = route is not null && !remoteSession && !BrowserTerminalRoutingMiddleware.Matches(route, session);
        if (missingLocalOwner)
        {
            route = null;
            session = null;
        }
        ClientKey? target = route?.Client ?? (session is null ? null : new ClientKey(session.TenantId, session.AgentId));
        var accountOwner = remoteSession ? route?.AccountOwner : session?.AccountOwner;
        var requestedRunAs = remoteSession ? BrowserTerminalRoutingMiddleware.RunAs(route!) : session?.RequestedRunAs;
        var foreignAccount = accountOwner is { } owner &&
            ExecutionAccountService.PrincipalKey(context.User) != owner;
        if (TryGetRestoreTarget(http, out var restoreTarget, out var shell) &&
            (target != restoreTarget || !string.Equals(route?.Shell ?? session?.ShellType, shell, StringComparison.OrdinalIgnoreCase) || foreignAccount))
        {
            // A caller with access to the expected client receives the same
            // result for an expired, foreign or mismatched handle.
            if (await access.AuthorizeResourceAsync(context.User, NetRatelPermissions.TerminalAccess, restoreTarget.TenantId,
                new(AccessResourceKind.Client, restoreTarget.AgentId), http.RequestAborted).ConfigureAwait(false))
            {
                http.Items[UnavailableRestoreHandle] = true;
                context.Succeed(requirement);
            }
            return;
        }

        if (missingLocalOwner) return;
        if (accountOwner is not null && target is { } accountTarget &&
            (foreignAccount ||
                !await http.RequestServices.GetRequiredService<ExecutionAccountService>()
                    .MayContinueTerminalAsync(context.User, accountTarget, requestedRunAs, http.RequestAborted))) return;
        var permitted = accountOwner is not null && target is { } client
            ? await access.AuthorizeResourceAsync(context.User, NetRatelPermissions.TerminalAccess, client.TenantId,
                new(AccessResourceKind.Client, client.AgentId), http.RequestAborted).ConfigureAwait(false)
            : await access.AuthorizeAsync(context.User, NetRatelPermissions.TerminalAccess, target?.TenantId, http.RequestAborted).ConfigureAwait(false);
        if (permitted)
        {
            if (route is not null) BrowserTerminalRoutingMiddleware.SetAuthorizedRoute(http, route);
            context.Succeed(requirement);
        }
    }

    private static bool TryGetRestoreTarget(HttpContext http, out ClientKey target, out string shell)
    {
        target = default;
        shell = "";
        var query = http.Request.Query;
        if (http.GetEndpoint()?.Metadata.Contains(RestoreLookupMetadata) != true ||
            !HttpMethods.IsGet(http.Request.Method) ||
            !int.TryParse(query["restoreTenantId"].ToString(), out var tenantId) || tenantId <= 0 ||
            !Guid.TryParse(query["restoreAgentId"].ToString(), out var agentId) || agentId == Guid.Empty ||
            query["restoreShell"].ToString() is not { Length: > 0 and <= 32 } selected)
            return false;
        target = new(tenantId, agentId);
        shell = selected;
        return true;
    }
}
