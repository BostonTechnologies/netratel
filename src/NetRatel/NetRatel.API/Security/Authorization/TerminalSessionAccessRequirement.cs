using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using NetRatel.API.Gateway;
using NetRatel.API.Services.Secrets;
using NetRatel.Application.Presence;
using NetRatel.Infrastructure.Identity.Authorization;
using NetRatel.Shared.Contracts.Access;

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

        var session = terminals.Get(sessionId);
        var foreignAccount = session?.AccountOwner is { } owner &&
            ExecutionAccountService.PrincipalKey(context.User) != owner;
        if (TryGetRestoreTarget(http, out var restoreTarget, out var shell) &&
            (session is null || new ClientKey(session.TenantId, session.AgentId) != restoreTarget ||
             !string.Equals(session.ShellType, shell, StringComparison.OrdinalIgnoreCase) || foreignAccount))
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

        if (session?.AccountOwner is not null &&
            (foreignAccount ||
                !await http.RequestServices.GetRequiredService<ExecutionAccountService>()
                    .MayContinueTerminalAsync(context.User, new(session.TenantId, session.AgentId), session.RequestedRunAs, http.RequestAborted))) return;
        var permitted = session?.AccountOwner is not null
            ? await access.AuthorizeResourceAsync(context.User, NetRatelPermissions.TerminalAccess, session.TenantId,
                new(AccessResourceKind.Client, session.AgentId), http.RequestAborted).ConfigureAwait(false)
            : await access.AuthorizeAsync(context.User, NetRatelPermissions.TerminalAccess, session?.TenantId, http.RequestAborted).ConfigureAwait(false);
        if (permitted)
        {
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
