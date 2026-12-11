using System.Security.Claims;
using System.Security.Cryptography;
using System.Text.Json;
using NetRatel.API.Middleware;
using NetRatel.API.Security.Integration;
using NetRatel.Application.Jobs;
using NetRatel.Application.Operations;
using NetRatel.Infrastructure.Identity;
using NetRatel.Infrastructure.Identity.Authorization;
using NetRatel.Shared.Connectivity;
using NetRatel.Shared.Contracts.Jobs;
using NetRatel.Shared.Operations;

namespace NetRatel.API.Services.Jobs;

// The schedule stores identity references and a reviewed execution digest.
internal sealed record JobScheduleMcpBinding(McpOperatorEnvironment Environment, int TenantId,
    string Subject, string? ClientId, string? AuthorizedParty, string Resource, string Instance, string ServicePrincipal,
    string Operation, Guid PolicyId, long PolicyVersion, string? CredentialId, string? ExternalIssuer,
    string? ExecutionDigest = null);

internal sealed record JobScheduleMcpReview(string Digest, IReadOnlyList<McpJobTargetQuota> Quotas,
    IReadOnlyList<ReviewedJobNodeLimits> NodeLimits);

internal sealed class JobScheduleMcpDenial(string code, string field, string remediation, int status = 403)
    : Exception(remediation)
{
    public string Code { get; } = code;
    public string Field { get; } = field;
    public int Status { get; } = status;
}

public sealed class JobScheduleMcpPolicy(IMcpOperatorAuthorization policies, IIntegrationCredentialCurrentVerifier credentials,
    IApplicationPrincipalResolver principals, IEffectiveAccessService access, McpRecurringOAuthAuthority externalAuthority,
    IJobNodeDirectory directory, McpJobTargetPolicyReader targetPolicies)
{
    internal static JobScheduleMcpBinding Capture(HttpContext http, McpOperatorDecision? decision, string? servicePrincipal)
    {
        if (decision is not { IsAllowed: true, SelectedPolicyVersion: > 0, EffectiveConstraints: not null } ||
            decision.MatchingPolicyIds.Count != 1 || string.IsNullOrWhiteSpace(servicePrincipal) ||
            decision.Request.McpResource is not { } resource || decision.Request.McpInstance is not { } instance ||
            !http.TryGetMcpOperatorDelegation(out var delegation))
            throw new JobScheduleMcpDenial("schedule_policy_required", "authority",
                "Select a delegated MCP policy that permits recurring job execution.");

        var request = decision.Request;
        return new(request.Environment, request.TenantId, request.Principal.Subject, request.Principal.ClientId,
            request.Principal.AuthorizedParty, resource, instance, servicePrincipal, request.Operation,
            decision.MatchingPolicyIds[0], decision.SelectedPolicyVersion.Value, delegation!.IngressCredentialId,
            delegation.Identity.ExternalIssuer);
    }

    internal async Task<JobScheduleMcpReview> ReviewAsync(JobScheduleMcpBinding binding, ClaimsPrincipal saved,
        PinnedJobExecutionSnapshot snapshot, JobResolvedTargetPlan plan, CancellationToken ct)
    {
        if (binding.TenantId != plan.TenantId || binding.Operation is not ("netratel_jobs/schedule_update" or "netratel_jobs/schedule_activate"))
            throw new JobScheduleMcpDenial("schedule_policy_scope_changed", "tenantId", "Reauthorize the schedule in the job's current tenant.");

        var principal = await RequireOperatorAsync(binding, saved, ct);
        var scope = McpOperationAccessScopeNames.Canonical(McpOperationAccessScope.Execute);
        var scopes = new HashSet<string>(StringComparer.Ordinal) { scope };
        var visible = await policies.HasTenantVisibilityAsync(binding.Environment, principal, plan.TenantId, ct);
        var decision = await policies.EvaluateAsync(new(binding.Environment, principal, plan.TenantId, null, null,
            McpOperatorOperationFamily.JobExecution, binding.Operation, scopes, McpOperatorConfirmationClass.RemoteExecution,
            "recurring-job", "recurring-job", McpResource: binding.Resource, McpInstance: binding.Instance,
            Tool: "netratel_jobs", TenantVisible: visible), ct);
        if (!decision.IsAllowed || decision.MatchingPolicyIds.Count != 1 || decision.MatchingPolicyIds[0] != binding.PolicyId ||
            decision.SelectedPolicyVersion != binding.PolicyVersion || decision.EffectiveConstraints is not { } scheduleLimits)
            throw new JobScheduleMcpDenial("schedule_policy_changed", "authority",
                "Review the current recurring-execution policy and reauthorize the schedule.");

        var nodes = plan.HaGroupSelection?.Candidates ?? plan.Nodes;
        var current = await directory.ReadAsync(plan.TenantId, nodes.Select(node => node.AgentId).ToHashSet(), true, ct);
        var permitted = await targetPolicies.AllowedAsync(new McpJobTargetPolicyContext(binding.Environment, principal,
            binding.ServicePrincipal, binding.Resource, binding.Instance, "netratel_job_runs", "start", plan.TenantId,
            scopes, "recurring-job", "recurring-job"), current, ct);
        if (nodes.Count == 0 || permitted.Count != nodes.Count || nodes.Any(node => !permitted.ContainsKey(node.AgentId)))
            throw new JobScheduleMcpDenial("schedule_target_denied", "targets",
                "Review the job's targets and their current execution grants, then reauthorize.");

        var targetCount = plan.HaGroupSelection is not null ? 1 : plan.ExecutionTargetCount;
        RequireTargetBounds(scheduleLimits, targetCount);
        var reviewed = new List<McpAggregateTargetGrant>(nodes.Count);
        var limits = new List<ReviewedJobNodeLimits>(nodes.Count);
        foreach (var node in nodes.OrderBy(node => node.AgentId))
        {
            var targetDecision = permitted[node.AgentId];
            var targetLimits = targetDecision.EffectiveConstraints!;
            RequireTargetBounds(targetLimits, targetCount);
            reviewed.Add(McpAggregateExecutionAuthority.CaptureTargetGrant(node.AgentId, targetDecision));
            var windows = node.OperatingSystem?.Contains("windows", StringComparison.OrdinalIgnoreCase) == true;
            limits.Add(new(node.AgentId, windows, [scheduleLimits, targetLimits]));
        }
        var scheduleGrant = new McpJobTargetQuota(decision.ConstraintsPolicyId ?? binding.PolicyId,
            decision.ConstraintsPolicyVersion ?? binding.PolicyVersion, targetCount, scheduleLimits.MaxConcurrentJobTargets)
        {
            CommandCount = Math.Min(targetCount, plan.ExecutionPolicy.ThreadCount),
            MaximumConcurrentCommands = scheduleLimits.MaxConcurrentCommands
        };
        var quotas = McpAggregateExecutionAuthority.Quotas(plan, reviewed).Append(scheduleGrant)
            .GroupBy(quota => quota.PolicyId).Select(group => group.OrderByDescending(quota => quota.TargetCount).First())
            .OrderBy(quota => quota.PolicyId).ToArray();

        var digest = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new
        {
            Definition = JobScheduleSourcePin.ExecutionDigest(snapshot),
            plan.GroupRevision,
            Targets = nodes.OrderBy(node => node.AgentId).Select(node => new { node.AgentId, node.OperatingSystem, node.ExecutionAccount }),
            Grants = reviewed,
            ScheduleConstraints = McpAggregateExecutionAuthority.ConstraintDigest(scheduleLimits),
            ScheduleQuotaPolicy = decision.ConstraintsPolicyId,
            ScheduleQuotaVersion = decision.ConstraintsPolicyVersion
        })));
        return new(digest, quotas, limits);
    }

    internal async Task<JobScheduleMcpReview> RequireReviewedAsync(JobScheduleMcpBinding binding, ClaimsPrincipal saved,
        PinnedJobExecutionSnapshot snapshot, JobResolvedTargetPlan plan, CancellationToken ct)
    {
        if (binding.ExecutionDigest is null)
            throw ReviewRequired();
        var review = await ReviewAsync(binding, saved, snapshot, plan, ct);
        if (binding.ExecutionDigest != review.Digest) throw ReviewRequired();
        return review;
    }

    private async Task<McpOperatorPrincipal> RequireOperatorAsync(JobScheduleMcpBinding binding, ClaimsPrincipal saved, CancellationToken ct)
    {
        var principalId = saved.FindFirstValue("netratel_principal_id");
        if (binding.CredentialId is { } credentialId)
        {
            var verification = await credentials.CheckCurrentAsync(credentialId, IntegrationCredentialPurpose.HttpMcp, ct);
            if (saved.FindFirstValue(IntegrationCredentialAuthenticationHandler.CredentialIdClaimType) != credentialId ||
                verification.Credential is not { } credential || credential.OwnerPrincipalId != principalId ||
                credential.OwnerPrincipalId != binding.Subject || credential.Resource != binding.Resource)
                throw new JobScheduleMcpDenial("schedule_credential_revoked", "authority",
                    "Reauthorize using a current HTTP MCP integration credential.");

            await RequireApplicationAccessAsync(saved, binding.TenantId, ct);
            const McpOperationAccessScope scope = McpOperationAccessScope.Execute;
            return new(binding.Subject, binding.ClientId, binding.AuthorizedParty, new HashSet<string>(StringComparer.Ordinal),
                McpLocalDelegationPermissionMapper.RolesFor(scope).ToHashSet(StringComparer.Ordinal),
                new HashSet<string>(StringComparer.Ordinal) { McpOperationAccessScopeNames.Canonical(scope) }, binding.ServicePrincipal);
        }

        if (binding.ExternalIssuer is { } issuer)
        {
            var current = await principals.FindExternalAsync(issuer, binding.Subject, ct);
            if (current is not null && current == principalId && await externalAuthority.ReadAsync(binding, ct) is { } operatorPrincipal &&
                McpOperationRoleRequirements.IsSatisfied("netratel_job_runs", "start", operatorPrincipal.Roles) &&
                McpOperationRoleRequirements.IsSatisfied("netratel_jobs", binding.Operation.Split('/')[1], operatorPrincipal.Roles))
            {
                await RequireApplicationAccessAsync(saved, binding.TenantId, ct);
                return operatorPrincipal;
            }
        }
        throw new JobScheduleMcpDenial("schedule_oauth_authority_unavailable", "authority",
            "Reconnect the configuring OAuth client and verify its current roles, groups and scopes.");
    }

    private async Task RequireApplicationAccessAsync(ClaimsPrincipal principal, int tenantId, CancellationToken ct)
    {
        if (!await access.AuthorizeAsync(principal, NetRatelPermissions.JobManagement, tenantId, ct) ||
            !await access.AuthorizeAsync(principal, NetRatelPermissions.ScriptEdit, tenantId, ct))
            throw new JobScheduleMcpDenial("schedule_application_permission_denied", "authority",
                "Restore the configuring account's tenant job and script permissions or reauthorize with an approved account.");
    }

    private static void RequireTargetBounds(McpOperatorConstraints limits, int count)
    {
        if (limits.MaxJobTargetCount is not > 0 || limits.MaxFanOut is not > 0)
            throw new JobScheduleMcpDenial("schedule_target_limits_required", "maxJobTargetCount",
                "Approve both a maximum job target count and a fan-out limit in the recurring execution policy.");
        if (count > limits.MaxJobTargetCount || count > limits.MaxFanOut || limits.MaxTaskTargetCount is <= 0)
            throw new JobScheduleMcpDenial("job_target_limit_exceeded", "targets",
                "Review a target set within the policy's job, task and fan-out limits.", 422);
    }

    private static JobScheduleMcpDenial ReviewRequired() =>
        new("schedule_execution_review_required", "reauthorize",
            "Review the current job, scripts, targets and execution accounts, then explicitly reauthorize the schedule.", 409);
}
