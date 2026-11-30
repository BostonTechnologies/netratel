using System.Security.Claims;
using System.Text.Json;
using NetRatel.API.Middleware;
using NetRatel.API.Security.Integration;
using NetRatel.Application.Operations;
using NetRatel.Infrastructure.Identity;
using NetRatel.Infrastructure.Persistence;
using NetRatel.Shared.Connectivity;
using NetRatel.Shared.Operations;

namespace NetRatel.API.Services.Sensors;

public sealed class SensorMcpPolicy(IMcpOperatorAuthorization policies, IIntegrationCredentialCurrentVerifier credentials,
    IApplicationPrincipalResolver principals)
{
    private sealed record Binding(McpOperatorEnvironment Environment, int TenantId, string Subject, string? ClientId,
        string? AuthorizedParty, string Resource, string Instance, string ServicePrincipal, string Operation,
        Guid PolicyId, long PolicyVersion, string? CredentialId, string? Issuer);

    internal string? Captured { get; private set; }

    internal void Capture(HttpContext http, McpOperatorDecision? decision, string? service)
    {
        if (!http.TryGetMcpOperatorDelegation(out var delegation)) return;
        if (decision is not { IsAllowed: true, SelectedPolicyVersion: > 0 } || decision.MatchingPolicyIds.Count != 1 ||
            decision.Request.McpResource is not { } resource || decision.Request.McpInstance is not { } instance ||
            string.IsNullOrWhiteSpace(service))
            throw new UnauthorizedAccessException("sensor_delegated_schedule_policy_required");
        var request = decision.Request;
        Captured = JsonSerializer.Serialize(new Binding(request.Environment, request.TenantId, request.Principal.Subject,
            request.Principal.ClientId, request.Principal.AuthorizedParty, resource, instance, service, request.Operation,
            decision.MatchingPolicyIds[0], decision.SelectedPolicyVersion.Value, delegation!.IngressCredentialId, delegation.Identity.ExternalIssuer));
    }

    public async Task RequireCurrentAsync(SensorAuthority configuredBy, int tenantId, CancellationToken ct)
    {
        if (configuredBy.DelegatedPolicyJson is not { } encoded) return;
        var binding = JsonSerializer.Deserialize<Binding>(encoded);
        if (binding is null || binding.TenantId != tenantId || binding.Operation is not
            ("netratel_sensors/create" or "netratel_sensors/update" or "netratel_sensors/resume"))
            throw new UnauthorizedAccessException("sensor_delegated_schedule_policy_required");
        if (binding.CredentialId is { } credentialId)
        {
            var verification = await credentials.CheckCurrentAsync(credentialId, IntegrationCredentialPurpose.HttpMcp, ct).ConfigureAwait(false);
            if (configuredBy.IntegrationCredentialId != credentialId || verification.Credential is not { } credential ||
                credential.OwnerPrincipalId != configuredBy.PrincipalId || credential.OwnerPrincipalId != binding.Subject ||
                credential.Resource != binding.Resource)
                throw new UnauthorizedAccessException("sensor_delegated_credential_unavailable");
        }
        else if (binding.Issuer is { } issuer)
        {
            var current = await principals.ResolveExternalAsync(new ClaimsPrincipal(new ClaimsIdentity(
                [new("iss", issuer), new("sub", binding.Subject)], "Oidc")), ct).ConfigureAwait(false);
            if (current != configuredBy.PrincipalId) throw new UnauthorizedAccessException("sensor_delegated_identity_unavailable");
        }
        else throw new UnauthorizedAccessException("sensor_delegated_identity_unavailable");

        const McpOperationAccessScope scope = McpOperationAccessScope.Write;
        var scopes = new HashSet<string>(StringComparer.Ordinal) { McpOperationAccessScopeNames.Canonical(scope) };
        var scoped = new McpOperatorPrincipal(binding.Subject, binding.ClientId, binding.AuthorizedParty,
            new HashSet<string>(StringComparer.Ordinal), McpLocalDelegationPermissionMapper.RolesFor(scope).ToHashSet(StringComparer.Ordinal),
            scopes, binding.ServicePrincipal);
        var visible = await policies.HasTenantVisibilityAsync(binding.Environment, scoped, tenantId, ct).ConfigureAwait(false);
        var operation = McpOperatorOperationCatalog.Find("netratel_sensors", binding.Operation["netratel_sensors/".Length..])!;
        var decision = await policies.EvaluateAsync(new(binding.Environment, scoped, tenantId, null, null,
            operation.OperationFamily, binding.Operation, scopes, operation.ConfirmationClass, "sensor-poll", "sensor-poll",
            McpResource: binding.Resource, McpInstance: binding.Instance, Tool: "netratel_sensors", TenantVisible: visible), ct).ConfigureAwait(false);
        if (!decision.IsAllowed || decision.MatchingPolicyIds.Count != 1 || decision.MatchingPolicyIds[0] != binding.PolicyId ||
            decision.SelectedPolicyVersion != binding.PolicyVersion)
            throw new UnauthorizedAccessException("sensor_delegated_schedule_policy_changed");
    }
}
