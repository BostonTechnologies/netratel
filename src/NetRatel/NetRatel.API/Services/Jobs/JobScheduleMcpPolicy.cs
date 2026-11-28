using System.Security.Claims;
using NetRatel.API.Middleware;
using NetRatel.API.Security.Integration;
using NetRatel.Application.Jobs;
using NetRatel.Application.Operations;
using NetRatel.Infrastructure.Identity;
using NetRatel.Shared.Connectivity;
using NetRatel.Shared.Contracts.Jobs;
using NetRatel.Shared.Operations;

namespace NetRatel.API.Services.Jobs;

// Durable identity and the explicit tenant policy that authorized scheduling.
// OAuth claims and MCP assertions are never stored as future authority.
internal sealed record JobScheduleMcpBinding(McpOperatorEnvironment Environment, int TenantId,
    string Subject, string? ClientId, string? AuthorizedParty, string Resource, string Instance, string ServicePrincipal,
    string Operation, Guid PolicyId, long PolicyVersion, string? CredentialId, string? ExternalIssuer);

public sealed class JobScheduleMcpPolicy(IMcpOperatorAuthorization policies, IIntegrationCredentialCurrentVerifier credentials,
    IApplicationPrincipalResolver principals)
{
    internal static JobScheduleMcpBinding Capture(HttpContext http, McpOperatorDecision? decision, string? servicePrincipal)
    {
        if (decision is not { IsAllowed: true, SelectedPolicyVersion: > 0 } || decision.MatchingPolicyIds.Count != 1 ||
            string.IsNullOrWhiteSpace(servicePrincipal) || decision.Request.McpResource is not { } resource ||
            decision.Request.McpInstance is not { } instance || !http.TryGetMcpOperatorDelegation(out var delegation))
            throw new ExecutionAdmissionDeniedException("A current delegated recurring-execution policy is required.");

        RequireCompatibleConstraints(decision.EffectiveConstraints);
        var request = decision.Request;
        return new(request.Environment, request.TenantId, request.Principal.Subject, request.Principal.ClientId,
            request.Principal.AuthorizedParty, resource, instance, servicePrincipal, request.Operation,
            decision.MatchingPolicyIds[0], decision.SelectedPolicyVersion.Value, delegation!.IngressCredentialId,
            delegation.Identity.ExternalIssuer);
    }

    internal async Task RequireAllowedAsync(JobScheduleMcpBinding binding, ClaimsPrincipal saved, int tenantId,
        JobResolvedTargetPlan? plan, CancellationToken ct)
    {
        if (binding.TenantId != tenantId || binding.Operation is not ("netratel_jobs/schedule_update" or "netratel_jobs/schedule_activate"))
            throw new ExecutionAdmissionDeniedException("The recurring-execution policy is unavailable in the job's tenant.");
        var principalId = saved.FindFirstValue("netratel_principal_id");
        if (binding.CredentialId is { } credentialId)
        {
            var verification = await credentials.CheckCurrentAsync(credentialId, IntegrationCredentialPurpose.HttpMcp, ct);
            if (saved.FindFirstValue(IntegrationCredentialAuthenticationHandler.CredentialIdClaimType) != credentialId ||
                verification.Credential is not { } credential || credential.OwnerPrincipalId != principalId ||
                credential.OwnerPrincipalId != binding.Subject || credential.Resource != binding.Resource)
                throw new ExecutionAdmissionDeniedException("The configuring HTTP MCP credential is no longer current.");
        }
        else if (binding.ExternalIssuer is { } issuer)
        {
            var current = await principals.ResolveExternalAsync(new ClaimsPrincipal(new ClaimsIdentity(
                [new("iss", issuer), new("sub", binding.Subject)], "Oidc")), ct);
            if (current is null || current != principalId)
                throw new ExecutionAdmissionDeniedException("The configuring delegated identity is no longer current.");
        }
        else throw new ExecutionAdmissionDeniedException("The configuring delegated identity is unavailable.");

        const McpOperationAccessScope scope = McpOperationAccessScope.Execute;
        var scopes = new HashSet<string>(StringComparer.Ordinal) { McpOperationAccessScopeNames.Canonical(scope) };
        var principal = new McpOperatorPrincipal(binding.Subject, binding.ClientId, binding.AuthorizedParty,
            new HashSet<string>(StringComparer.Ordinal), McpLocalDelegationPermissionMapper.RolesFor(scope).ToHashSet(StringComparer.Ordinal),
            scopes, binding.ServicePrincipal);
        var visible = await policies.HasTenantVisibilityAsync(binding.Environment, principal, tenantId, ct);
        var decision = await policies.EvaluateAsync(new(binding.Environment, principal, tenantId, null, null,
            McpOperatorOperationFamily.JobExecution, binding.Operation, scopes, McpOperatorConfirmationClass.RemoteExecution,
            "recurring-job", "recurring-job", McpResource: binding.Resource, McpInstance: binding.Instance,
            Tool: "netratel_jobs", TenantVisible: visible), ct);
        if (!decision.IsAllowed || decision.MatchingPolicyIds.Count != 1 || decision.MatchingPolicyIds[0] != binding.PolicyId ||
            decision.SelectedPolicyVersion != binding.PolicyVersion)
            throw new ExecutionAdmissionDeniedException("The recurring-execution policy changed. Reauthorize the schedule.");
        var constraints = RequireCompatibleConstraints(decision.EffectiveConstraints);
        if (plan is not null &&
            (constraints.MaxJobTargetCount is { } count && plan.ExecutionTargetCount > count ||
             constraints.MaxFanOut is { } fanOut && plan.ExecutionTargetCount > fanOut))
            throw new ExecutionAdmissionDeniedException("The current job exceeds the recurring-execution target limit.");
    }

    private static McpOperatorConstraints RequireCompatibleConstraints(McpOperatorConstraints? constraints)
    {
        if (constraints is null || constraints.MaxConcurrentJobTargets is < int.MaxValue ||
            constraints.AllowedShells is { Count: > 0 } || constraints.WorkingDirectories is { Count: > 0 } ||
            constraints.MaxScriptBytes is not null || constraints.MaxCommandDurationSeconds is not null ||
            constraints.MaxConcurrentCommands is not null || constraints.MaxOutputBytes is not null)
            throw new ExecutionAdmissionDeniedException("This policy requires per-execution controls and cannot authorize unattended schedules.");
        return constraints;
    }
}
