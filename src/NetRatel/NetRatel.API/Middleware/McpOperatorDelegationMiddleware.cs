using NetRatel.Shared.Operations;
using NetRatel.Infrastructure.Identity;
using NetRatel.Infrastructure.Identity.Authorization;
using NetRatel.API.Security.Integration;
using System.Security.Claims;
using Microsoft.Extensions.DependencyInjection;
using NetRatel.Application.Operations;
using Microsoft.EntityFrameworkCore;

namespace NetRatel.API.Middleware;

/// <summary>
/// Verifies a caller-attribution assertion from the isolated MCP host. This is
/// intentionally separate from API authentication: the API still authenticates
/// the MCP service using its own app token, and no external bearer is relayed.
/// New operator endpoints must explicitly require a value from this middleware.
/// </summary>
public sealed class McpOperatorDelegationMiddleware(
    RequestDelegate next,
    McpOperatorDelegationOptions options,
    McpOperatorDelegationTokenService tokens)
{
    public const string HttpContextItemKey = "netratel.mcp.operator.delegation";
    internal static readonly object RestrictedCallerKey = new();

    public async Task InvokeAsync(HttpContext context)
    {
        if (!options.Enabled)
        {
            await next(context);
            return;
        }

        var headers = context.Request.Headers[McpOperatorDelegationOptions.HeaderName];
        if (headers.Count == 0)
        {
            await next(context);
            return;
        }

        if (headers.Count != 1 || !tokens.TryValidate(headers[0], out var delegation))
        {
            await RecordComputerUseRefusalAsync(context, null, "delegated_identity_invalid").ConfigureAwait(false);
            var failure = McpDelegationFailure.ForCode("delegated_identity_invalid")!;
            context.Response.StatusCode = StatusCodes.Status401Unauthorized;
            await context.Response.WriteAsJsonAsync(new
            {
                success = false,
                code = failure.Code,
                layer = failure.Layer,
                failure,
                correlationId = context.TraceIdentifier
            }, context.RequestAborted);
            return;
        }

        if (!await AdmitSignedDelegationAsync(context, delegation!).ConfigureAwait(false)) return;
        context.Items[HttpContextItemKey] = delegation;
        await next(context);
    }

    private static async Task<bool> AdmitSignedDelegationAsync(HttpContext context, McpOperatorDelegation delegation)
    {
        if (!string.IsNullOrWhiteSpace(delegation.IngressCredentialId))
        {
            var currentCredentials = context.RequestServices.GetService<IIntegrationCredentialCurrentVerifier>();
            var access = context.RequestServices.GetService<IEffectiveAccessService>();
            var objectTargets = context.RequestServices.GetService<IMcpOperationObjectTargetResolver>();
            if (await LocalExecutionFailureAsync(delegation, currentCredentials, access, objectTargets, context.RequestAborted).ConfigureAwait(false) is { } failureCode)
            {
                await RecordComputerUseRefusalAsync(context, delegation, failureCode).ConfigureAwait(false);
                var failure = McpDelegationFailure.ForOperation(failureCode, delegation.Tool, delegation.Operation)!;
                context.Response.StatusCode = failureCode == "delegated_identity_invalid" ? StatusCodes.Status401Unauthorized : failure.Layer switch
                {
                    "credential" => StatusCodes.Status401Unauthorized,
                    "input" => StatusCodes.Status400BadRequest,
                    "dependency" => StatusCodes.Status503ServiceUnavailable,
                    _ => StatusCodes.Status403Forbidden
                };
                await context.Response.WriteAsJsonAsync(new
                {
                    success = false,
                    summary = "Local HTTP MCP execution was not admitted.",
                    code = failure.Code, layer = failure.Layer, failure,
                    correlationId = delegation.CorrelationId ?? context.TraceIdentifier
                }, context.RequestAborted);
                return false;
            }
        }
        else if ((delegation.Tool is "netratel_files" or "netratel_connectivity" or "netratel_computer_use" ||
                  delegation.Tool == "netratel_job_runs" && delegation.Operation == "start") &&
            !await IsAuthorizedExternalApplicationExecutionAsync(delegation, context.RequestServices, context.RequestAborted).ConfigureAwait(false))
        {
            await RecordComputerUseRefusalAsync(context, delegation, "application_permission_denied").ConfigureAwait(false);
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            await context.Response.WriteAsJsonAsync(new
            {
                success = false,
                code = delegation.Tool == "netratel_files" ? "delegated_file_permission_denied" : "application_permission_denied",
                layer = "application_permission",
                failure = McpDelegationFailure.ForCode("application_permission_denied"),
                correlationId = delegation.CorrelationId ?? context.TraceIdentifier
            }, context.RequestAborted);
            return false;
        }

        if (delegation.IngressCredentialId is null && await ResolveRestrictedExternalCallerAsync(delegation, context.RequestServices,
            context.RequestAborted).ConfigureAwait(false) is { } restricted)
        {
            var access = context.RequestServices.GetRequiredService<IEffectiveAccessService>();
            var scopedRead = (delegation.Tool, delegation.Operation) == ("netratel_search", "clients") ||
                McpScopedReads.Permission(delegation.Tool, delegation.Operation) is not null;
            if (!scopedRead && (!McpLocalDelegationTargetRequirements.TryGetAuthorizationTenant(delegation, out var tenant) ||
                !await McpLocalDelegationPermissionMapper.AuthorizeAsync(access, restricted, delegation.Tool, delegation.Operation, tenant,
                    context.RequestAborted).ConfigureAwait(false)))
            {
                var failure = McpDelegationFailure.ForOperation("application_permission_denied", delegation.Tool, delegation.Operation)!;
                context.Response.StatusCode = StatusCodes.Status403Forbidden;
                await context.Response.WriteAsJsonAsync(new { success = false, code = failure.Code, layer = failure.Layer, failure,
                    correlationId = delegation.CorrelationId ?? context.TraceIdentifier }, context.RequestAborted).ConfigureAwait(false);
                return false;
            }
            context.Items[RestrictedCallerKey] = restricted;
        }

        return true;
    }

    private static async Task<ClaimsPrincipal?> ResolveRestrictedExternalCallerAsync(McpOperatorDelegation delegation,
        IServiceProvider services, CancellationToken ct)
    {
        if (delegation.Identity.ExternalIssuer is not { Length: > 0 } issuer ||
            services.GetService<NetRatelIdentityDbContext>() is not { } identity ||
            services.GetService<IEffectiveAccessService>() is not { } access) return null;
        var id = await identity.ApplicationPrincipals.AsNoTracking().Where(candidate => candidate.ExternalIssuer == issuer &&
            candidate.ExternalSubject == delegation.Identity.Subject).Select(candidate => candidate.Id).SingleOrDefaultAsync(ct).ConfigureAwait(false);
        if (id is null) return null;
        var actor = new ClaimsPrincipal(new ClaimsIdentity([new("netratel_principal_id", id)], "Oidc"));
        return await access.HasRestrictedGrantsAsync(actor, ct).ConfigureAwait(false) ? actor : null;
    }

    private static async Task RecordComputerUseRefusalAsync(HttpContext context, McpOperatorDelegation? delegation, string code)
    {
        if (context.Request.Path.Value?.Contains("/computer-use", StringComparison.Ordinal) != true ||
            !int.TryParse(context.Request.RouteValues["tenantId"]?.ToString(), out var tenantId) ||
            !Guid.TryParse(context.Request.RouteValues["agentId"]?.ToString(), out var agentId) ||
            context.RequestServices.GetService<IComputerUseSessionStore>() is not { } sessions)
            return;
        var owner = delegation is null
            ? new ComputerUseOwner("unattributed", string.Empty, "unattributed", string.Empty, string.Empty)
            : new ComputerUseOwner(delegation.Identity.Subject, delegation.Identity.ClientId ?? delegation.Identity.Subject,
                delegation.ServicePrincipal, delegation.Resource ?? string.Empty,
                delegation.Instance is { Length: <= 32 } instance ? instance : "invalid_instance");
        await sessions.RecordAuditAsync(new(Guid.NewGuid(), tenantId, agentId, null, null, owner,
            delegation?.Operation is { Length: <= 32 } operation ? operation : "admission", "refused", code, delegation?.CorrelationId ?? context.TraceIdentifier,
            null, null, DateTimeOffset.UtcNow), context.RequestAborted).ConfigureAwait(false);
    }

    private static async Task<string?> LocalExecutionFailureAsync(
        McpOperatorDelegation delegation,
        IIntegrationCredentialCurrentVerifier? currentCredentials,
        IEffectiveAccessService? access,
        IMcpOperationObjectTargetResolver? objectTargets,
        CancellationToken cancellationToken)
    {
        if (currentCredentials is null || access is null)
            return "local_credential_exchange_unavailable";
        var current = await currentCredentials.CheckCurrentAsync(delegation.IngressCredentialId!,
            IntegrationCredentialPurpose.HttpMcp, cancellationToken).ConfigureAwait(false);
        if (current.Credential is not { } credential)
            return current.FailureCode ?? "delegated_identity_invalid";
        if (credential.OwnerPrincipalId != delegation.Identity.Subject ||
            !string.Equals(credential.Resource, delegation.Resource, StringComparison.Ordinal))
            return "local_delegation_binding_mismatch";
        // Existing signed relay clients keep their own application client id.
        // A receipt proof instead binds the exact plan to the exchanged ingress
        // credential identity, so it cannot borrow that compatibility contract.
        if (delegation.ReplayBinding is not null &&
            (credential.CredentialId != delegation.Identity.ClientId || credential.CredentialId != delegation.IngressCredentialId))
            return "local_delegation_binding_mismatch";
        if (!McpLocalDelegationTargetRequirements.TryGetAuthorizationTenant(delegation, out var authorizationTenantId))
            return "local_delegation_target_invalid";
        var target = McpOperationTargetCatalog.Find(delegation.Tool, delegation.Operation);
        if ((target?.Model is McpOperationTargetModel.ObjectDerived && delegation.ObjectTargetResolutionEnabled ||
             target?.Model is McpOperationTargetModel.PolicyReference) &&
            (objectTargets is null || !await objectTargets.MatchesDelegationAsync(delegation, cancellationToken).ConfigureAwait(false)))
            return "local_delegation_binding_mismatch";
        if (delegation.IngressPermission != McpLocalDelegationPermissionMapper.RequiredPermission(delegation.Tool, delegation.Operation))
            return "local_credential_permission_denied";

        var principal = new ClaimsPrincipal(new ClaimsIdentity(
        [
            new Claim("netratel_principal_id", credential.OwnerPrincipalId),
            new Claim("netratel_integration_credential_id", credential.CredentialId),
            new Claim("auth_mode", "integration_credential"),
            new Claim("integration_credential_purpose", "http_mcp")
        ], "McpLocalExecution"));
        return await McpLocalDelegationPermissionMapper.AuthorizeAsync(access, principal, delegation.Tool, delegation.Operation,
            authorizationTenantId, cancellationToken).ConfigureAwait(false) ? null : "local_credential_permission_denied";
    }

    private static async Task<bool> IsAuthorizedExternalApplicationExecutionAsync(McpOperatorDelegation delegation,
        IServiceProvider services, CancellationToken cancellationToken)
    {
        if (delegation.Identity.ExternalIssuer is not { Length: > 0 } issuer ||
            !McpLocalDelegationTargetRequirements.TryGetAuthorizationTenant(delegation, out var tenantId) ||
            (delegation.Tool is "netratel_files" or "netratel_computer_use" && tenantId is not > 0) ||
            services.GetService<IApplicationPrincipalResolver>() is not { } principals ||
            services.GetService<IEffectiveAccessService>() is not { } access)
            return false;
        // Only the signed caller's issuer and subject resolve the account.
        // Neither the relay service token nor OAuth roles supply application grants.
        var identity = new ClaimsIdentity([new Claim("iss", issuer), new Claim("sub", delegation.Identity.Subject)], "Oidc");
        var user = new ClaimsPrincipal(identity);
        var principalId = await principals.ResolveExternalAsync(user, cancellationToken).ConfigureAwait(false);
        if (principalId is null) return false;
        identity.AddClaim(new Claim("netratel_principal_id", principalId));
        return await McpLocalDelegationPermissionMapper.AuthorizeAsync(access, user, delegation.Tool, delegation.Operation,
            tenantId, cancellationToken).ConfigureAwait(false);
    }
}

public static class McpOperatorDelegationHttpContextExtensions
{
    public static bool TryGetMcpOperatorDelegation(this HttpContext context, out McpOperatorDelegation? delegation)
    {
        ArgumentNullException.ThrowIfNull(context);
        delegation = context.Items.TryGetValue(McpOperatorDelegationMiddleware.HttpContextItemKey, out var value)
            ? value as McpOperatorDelegation
            : null;
        return delegation is not null;
    }
}
