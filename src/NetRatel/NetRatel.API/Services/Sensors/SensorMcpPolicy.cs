using System.Security.Claims;
using System.Text.Json;
using Microsoft.Extensions.Options;
using NetRatel.API.Endpoints.Client;
using NetRatel.API.Middleware;
using NetRatel.API.Security.Integration;
using NetRatel.API.Services.Jobs;
using NetRatel.Application.Operations;
using NetRatel.Infrastructure.Identity;
using NetRatel.Infrastructure.Persistence;
using NetRatel.Shared.Connectivity;
using NetRatel.Shared.Operations;

namespace NetRatel.API.Services.Sensors;

public sealed class SensorMcpPolicy(IMcpOperatorAuthorization policies, IIntegrationCredentialCurrentVerifier credentials,
    IApplicationPrincipalResolver principals, IHostEnvironment environment, McpRecurringOAuthAuthority ingress,
    IOptionsMonitor<SensorRuntimeOptions> options, TimeProvider clock,
    McpOperatorDelegationOptions delegationOptions, IConfiguration configuration)
{
    private const string Tool = "netratel_sensors";
    private sealed record Binding(McpOperatorEnvironment Environment, int TenantId, string Subject, string? ClientId,
        string? AuthorizedParty, string Resource, string Instance, string ServicePrincipal, string Operation,
        Guid PolicyId, long PolicyVersion, string? CredentialId, string? Issuer, bool Direct = false,
        DateTimeOffset? TestExpiresAtUtc = null);

    internal string? Captured { get; private set; }

    internal void Capture(HttpContext http, McpOperatorDecision? decision, string? service)
    {
        var delegated = http.TryGetMcpOperatorDelegation(out var delegation);
        if (decision is not { IsAllowed: true, SelectedPolicyVersion: > 0 } || decision.MatchingPolicyIds.Count != 1 ||
            decision.Request.McpResource is not { } resource || decision.Request.McpInstance is not { } instance ||
            decision.Request.Tool != Tool || string.IsNullOrWhiteSpace(service))
            throw new SensorAdmissionException("sensor_delegated_schedule_policy_required");
        var request = decision.Request;
        var credential = delegated ? delegation!.IngressCredentialId : http.User.FindFirstValue(IntegrationCredentialAuthenticationHandler.CredentialIdClaimType);
        var external = delegated ? delegation!.Identity : null;
        if (!delegated && http.User.Identity?.AuthenticationType == "Oidc" &&
            !McpOperatorDelegationIdentityFactory.TryCreate(http.User, out external))
            throw new SensorAdmissionException("sensor_delegated_identity_unavailable");
        var issuer = credential is null ? external?.ExternalIssuer : null;
        var testExpiry = request.Operation == "netratel_sensors/test" ? external?.ExternalExpiresAtUtc : null;
        Captured = JsonSerializer.Serialize(new Binding(request.Environment, request.TenantId, request.Principal.Subject,
            request.Principal.ClientId, request.Principal.AuthorizedParty, resource, instance, service, request.Operation,
            decision.MatchingPolicyIds[0], decision.SelectedPolicyVersion.Value, credential,
            issuer, Direct: !delegated, TestExpiresAtUtc: testExpiry));
    }

    // A different client for the same subject must not redirect a probe under
    // the original client's policy. Changing account or delegation needs a rebind.
    internal static bool SameExecutionIdentity(SensorAuthority saved, SensorAuthority editor)
    {
        if (saved.PrincipalId != editor.PrincipalId || saved.IntegrationCredentialId != editor.IntegrationCredentialId)
            return false;
        if (saved.DelegatedPolicyJson is null || editor.DelegatedPolicyJson is null)
            return saved.DelegatedPolicyJson is null && editor.DelegatedPolicyJson is null;
        try
        {
            var original = JsonSerializer.Deserialize<Binding>(saved.DelegatedPolicyJson);
            var current = JsonSerializer.Deserialize<Binding>(editor.DelegatedPolicyJson);
            return original is not null && current is not null && original with
            {
                Operation = current.Operation, PolicyId = current.PolicyId, PolicyVersion = current.PolicyVersion
            } == current;
        }
        catch (JsonException) { return false; }
    }

    public async Task RequireCurrentAsync(SensorAuthority saved, int tenantId, CancellationToken ct, bool test = false)
    {
        if (saved.DelegatedPolicyJson is not { } encoded)
        {
            // REST API credentials still need the current purpose, pairing, lifetime and owner.
            if (saved.IntegrationCredentialId is { } id)
                await RequireCredentialAsync(saved, id, IntegrationCredentialPurpose.Api, null, ct).ConfigureAwait(false);
            return;
        }
        var binding = Read(encoded, tenantId, test);
        var operation = McpOperatorOperationCatalog.Find(Tool, binding.Operation[(Tool.Length + 1)..])!;
        var scopes = new HashSet<string>(StringComparer.Ordinal) { McpOperationAccessScopeNames.Canonical(operation.RequiredScope) };
        if (binding.Issuer is { } issuer)
        {
            if (binding.CredentialId is not null || saved.IntegrationCredentialId is not null ||
                await principals.FindExternalAsync(issuer, binding.Subject, ct).ConfigureAwait(false) != saved.PrincipalId)
                throw new SensorAdmissionException("sensor_delegated_identity_unavailable");

            var observed = await ingress.ReadSensorAsync(issuer, binding.Subject, binding.ClientId, binding.AuthorizedParty,
                binding.Resource, binding.Instance, binding.ServicePrincipal, ct).ConfigureAwait(false);
            if (test)
            {
                if (binding.TestExpiresAtUtc is not { } expires || expires <= clock.GetUtcNow() || observed?.Principal is not { } caller)
                    throw new SensorAdmissionException("sensor_oauth_authority_unavailable");
                await RequireAllowedAsync(binding, operation, scopes, caller, ct).ConfigureAwait(false);
                return;
            }

            // A signed-in session may narrow a directory grant. It cannot extend the
            // grant, invent membership or substitute for current directory evidence.
            var grant = DirectoryGrant(binding);
            var principal = new McpOperatorPrincipal(binding.Subject, binding.ClientId, binding.AuthorizedParty,
                grant.Groups.ToHashSet(StringComparer.Ordinal), grant.Roles.ToHashSet(StringComparer.Ordinal),
                grant.Scopes.ToHashSet(StringComparer.Ordinal), binding.ServicePrincipal);
            await RequireAllowedAsync(binding, operation, scopes, principal, ct).ConfigureAwait(false);
            if (observed is not null && observed.IssuedAtUtc >= grant.IssuedAtUtc)
            {
                if (observed.Principal is not { } current)
                    throw new SensorAdmissionException("sensor_oauth_authority_unavailable");
                await RequireAllowedAsync(binding, operation, scopes, current, ct).ConfigureAwait(false);
            }
            return;
        }

        if (saved.PrincipalId != binding.Subject || saved.IntegrationCredentialId != binding.CredentialId ||
            binding.ClientId != binding.CredentialId ||
            binding.AuthorizedParty != (binding.Direct ? "netratel-direct-account" : "netratel-local-http-mcp"))
            throw new SensorAdmissionException("sensor_delegated_identity_unavailable");
        if (binding.CredentialId is { } credentialId)
            await RequireCredentialAsync(saved, credentialId, binding.Direct ? IntegrationCredentialPurpose.Api :
                IntegrationCredentialPurpose.HttpMcp, binding.Direct ? null : binding.Resource, ct).ConfigureAwait(false);
        else if (!binding.Direct)
            throw new SensorAdmissionException("sensor_delegated_identity_unavailable");
        var local = new McpOperatorPrincipal(binding.Subject, binding.ClientId, binding.AuthorizedParty,
            new HashSet<string>(StringComparer.Ordinal), McpLocalDelegationPermissionMapper.RolesFor(operation.RequiredScope)
                .ToHashSet(StringComparer.Ordinal), scopes, binding.ServicePrincipal);
        await RequireAllowedAsync(binding, operation, scopes, local, ct).ConfigureAwait(false);
    }

    private Binding Read(string encoded, int tenantId, bool test)
    {
        Binding? binding;
        try { binding = JsonSerializer.Deserialize<Binding>(encoded); }
        catch (JsonException) { throw new SensorAdmissionException("sensor_delegated_schedule_policy_required"); }

        if (binding is null || string.IsNullOrWhiteSpace(binding.Subject) || string.IsNullOrWhiteSpace(binding.Resource) ||
            string.IsNullOrWhiteSpace(binding.ServicePrincipal) || binding.TenantId != tenantId || binding.PolicyId == Guid.Empty || binding.PolicyVersion <= 0 ||
            !McpOperatorRuntimeEnvironment.TryResolve(environment, out var runtime, out var instance) ||
            binding.Environment != runtime || binding.Instance != instance ||
            (!binding.Direct && (!delegationOptions.Enabled || delegationOptions.ServicePrincipal != binding.ServicePrincipal ||
                !McpResourceUri.TryNormalize(binding.Resource, out _) ||
                configuration["Integration:HttpMcp:PublicResourceUri"] is { Length: > 0 } resource &&
                    !McpResourceUri.Equivalent(resource, binding.Resource))) ||
            (binding.Direct && (binding.ServicePrincipal != "netratel-direct-account" || binding.Resource != "netratel-api")) ||
            (test ? binding.Operation != "netratel_sensors/test" : binding.Operation is not
                ("netratel_sensors/create" or "netratel_sensors/update" or "netratel_sensors/resume" or "netratel_sensors/rebind_authority")))
            throw new SensorAdmissionException("sensor_delegated_schedule_policy_required");
        return binding;
    }

    private SensorOidcEntitlement DirectoryGrant(Binding binding)
    {
        var now = clock.GetUtcNow();
        static bool ValidFacts(string[]? facts) =>
            facts is { Length: <= 128 } && facts.All(value => !string.IsNullOrWhiteSpace(value) && value.Length <= 256);
        var entries = options.CurrentValue.OidcEntitlements;
        if (entries is not { Length: <= 1024 })
            throw new SensorAdmissionException("sensor_oauth_authority_unavailable");
        var grants = entries.Where(grant =>
            grant is not null && grant.TenantId == binding.TenantId && grant.Issuer == binding.Issuer && grant.Subject == binding.Subject &&
            grant.ClientId == binding.ClientId && grant.AuthorizedParty == binding.AuthorizedParty &&
            grant.Resource == binding.Resource && grant.Instance == binding.Instance &&
            grant.ServicePrincipal == binding.ServicePrincipal).Take(2).ToArray();
        if (grants is not [var matched] || matched.IssuedAtUtc > now || matched.ExpiresAtUtc <= now ||
            matched.ExpiresAtUtc - matched.IssuedAtUtc > TimeSpan.FromHours(1) ||
            !ValidFacts(matched.Groups) || !ValidFacts(matched.Roles) || !ValidFacts(matched.Scopes))
            throw new SensorAdmissionException("sensor_oauth_authority_unavailable");
        return matched;
    }

    private async Task RequireCredentialAsync(SensorAuthority saved, string credentialId, IntegrationCredentialPurpose purpose,
        string? resource, CancellationToken ct)
    {
        var verification = await credentials.CheckCurrentAsync(credentialId, purpose, ct).ConfigureAwait(false);
        if (verification.Credential is not { } credential || credential.CredentialId != credentialId ||
            credential.OwnerPrincipalId != saved.PrincipalId || (resource is not null && credential.Resource != resource))
            throw new SensorAdmissionException("sensor_delegated_credential_unavailable");
    }

    private async Task RequireAllowedAsync(Binding binding, McpOperatorOperationDescriptor operation,
        HashSet<string> scopes, McpOperatorPrincipal principal, CancellationToken ct)
    {
        var visible = await policies.HasTenantVisibilityAsync(binding.Environment, principal, binding.TenantId, ct).ConfigureAwait(false);
        var decision = await policies.EvaluateAsync(new(binding.Environment, principal, binding.TenantId, null, null,
            operation.OperationFamily, binding.Operation, scopes, operation.ConfirmationClass, "sensor-poll", "sensor-poll",
            McpResource: binding.Resource, McpInstance: binding.Instance, Tool: Tool, TenantVisible: visible), ct).ConfigureAwait(false);
        // Revisions may advance for unrelated changes. A different policy must be reviewed by an explicit rebind.
        if (!decision.IsAllowed || decision.MatchingPolicyIds.Count != 1 || decision.MatchingPolicyIds[0] != binding.PolicyId ||
            decision.SelectedPolicyVersion is null || decision.SelectedPolicyVersion < binding.PolicyVersion)
            throw new SensorAdmissionException("sensor_delegated_schedule_policy_changed");
    }
}
