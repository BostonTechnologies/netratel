using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using NetRatel.API.Gateway;
using NetRatel.API.Services.Secrets;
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
        if (session?.AccountOwner is { } owner &&
            (ExecutionAccountService.PrincipalKey(context.User) != owner ||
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
}
