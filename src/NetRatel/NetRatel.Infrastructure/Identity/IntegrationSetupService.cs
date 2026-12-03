using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using NetRatel.Application.Operations;
using NetRatel.Infrastructure.Identity.Authorization;
using NetRatel.Infrastructure.Persistence;
using NetRatel.Shared.Connectivity;

namespace NetRatel.Infrastructure.Identity;

/// <summary>Credential, exact approved base policies and retry handoff commit in the same database transaction.</summary>
public sealed class IntegrationSetupService(NetRatelIdentityDbContext identity, OrchestratorDbContext application,
    IIntegrationCredentialService credentials, IIntegrationCredentialGrantValidator validator, IEffectiveAccessService access,
    IMcpOperatorPolicyAdministration policies, IDataProtectionProvider protection, TimeProvider? clock = null)
{
    private DateTimeOffset UtcNow => (clock ?? TimeProvider.System).GetUtcNow();

    public async Task ReviewAsync(ClaimsPrincipal principal, IntegrationCredentialCreateRequest request,
        IReadOnlyList<McpIntegrationPolicy> approved, CancellationToken ct,
        McpOperatorEnvironment environment = McpOperatorEnvironment.Production)
    {
        if (principal.FindFirstValue("netratel_principal_id") is not { } owner ||
            !await access.AuthorizeAsync(principal, NetRatelPermissions.McpPolicyAdministration, null, ct).ConfigureAwait(false))
            throw new UnauthorizedAccessException();
        if (request.Purpose != IntegrationCredentialPurpose.HttpMcp)
            throw IntegrationCredentialGrantValidationException.Invalid("purpose", "integration_purpose_invalid");
        if (!McpResourceUri.TryNormalize(request.Resource, out var resource) || request.Resource != resource)
            throw IntegrationCredentialGrantValidationException.Invalid("resource", "integration_resource_invalid");
        if (!ReviewedMcpAccessExpiry.IsSupported(request.ExpiresAtUtc))
            throw IntegrationCredentialGrantValidationException.Invalid("expiresAtUtc", "integration_expiry_invalid");
        await validator.ValidateAsync(IntegrationCredentialGrantValidator.OwnerPrincipal(owner), request, ct).ConfigureAwait(false);
        var scopes = request.Grants.Select(g => g.TenantId).Concat((request.InstancePermissions?.Count ?? 0) > 0 ? [0] : []).Distinct().ToArray();
        ValidatePolicyScopes(scopes, approved);
        foreach (var policy in approved)
        {
            if (policy.ExistingPolicyId is not null || policy.ExpectedVersion is not null)
                throw IntegrationCredentialGrantValidationException.Invalid("policies", "integration_policy_invalid", policy.TenantId);
            var operations = ResolvePolicyOperations(policy, Permissions(request, policy.TenantId), request.ExpiresAtUtc, UtcNow);
            if (policy.TargetSelector is not null)
            {
                var selector = ResolvePolicyTarget(policy);
                try
                {
                    await policies.ValidateDraftAsync(new(policy.Name, environment, policy.Effect, 0,
                        new(McpOperatorPrincipalSelectorKind.OAuthClientId, "integration-setup-review"), selector, null,
                        policy.Families, null, policy.Constraints, policy.ExpiresAtUtc, null) { Operations = operations }, owner, ct)
                        .ConfigureAwait(false);
                }
                catch (ArgumentException)
                {
                    throw IntegrationCredentialGrantValidationException.Invalid("policies", "integration_policy_target_invalid", policy.TenantId);
                }
            }
        }
    }

    public async Task<IntegrationCredentialSecret> CreateAsync(ClaimsPrincipal principal, string requestId,
        IntegrationCredentialCreateRequest request, IReadOnlyList<McpIntegrationPolicy> approved,
        McpOperatorEnvironment environment, CancellationToken ct)
    {
        var owner = principal.FindFirstValue("netratel_principal_id") ?? throw new UnauthorizedAccessException();
        if (!Guid.TryParse(requestId, out var id) || id == Guid.Empty || !Enum.IsDefined(environment))
            throw IntegrationCredentialGrantValidationException.Invalid("credential", "integration_setup_invalid");
        var hash = IntegrationCredentialService.Hash(JsonSerializer.Serialize(new { request, approved, environment }));
        await using var transaction = await identity.Database.BeginTransactionAsync(ct).ConfigureAwait(false);
        await identity.Database.ExecuteSqlInterpolatedAsync($"SELECT pg_advisory_xact_lock(hashtextextended({"integration-setup:" + id.ToString("N")}, 0))", ct).ConfigureAwait(false);
        // Use one transaction for authority, tenant availability, policies and the handoff.
        application.Database.SetDbConnection(identity.Database.GetDbConnection(), contextOwnsConnection: false);
        await using var enlistment = await application.Database.UseTransactionAsync(transaction.GetDbTransaction(), ct).ConfigureAwait(false);
        await ReviewAsync(principal, request, approved, ct, environment).ConfigureAwait(false);
        var existing = await identity.IntegrationSetupAttempts.AsNoTracking().SingleOrDefaultAsync(x => x.Id == id.ToString("N"), ct).ConfigureAwait(false);
        if (existing is not null)
        {
            if (existing.OwnerPrincipalId != owner || existing.RequestHash != hash) throw new InvalidOperationException("The setup request changed. Keep the approved draft or start a new setup.");
            if (existing.Acknowledged || existing.ProtectedDelivery is null || existing.DeliveryExpiresAtUtc <= UtcNow)
                throw new InvalidOperationException("This setup already completed or its secret handoff expired. Inspect the credential list; do not create a duplicate.");
            if (!await identity.IntegrationCredentials.AsNoTracking().AnyAsync(c => c.Id == existing.CredentialId && c.OwnerPrincipalId == owner &&
                c.RevokedAtUtc == null && c.ExpiresAtUtc > UtcNow, ct).ConfigureAwait(false))
                throw new InvalidOperationException("The issued credential is no longer active.");
            var replay = JsonSerializer.Deserialize<IntegrationCredentialSecret>(Protector(existing.Id).Unprotect(existing.ProtectedDelivery))!;
            await transaction.CommitAsync(ct).ConfigureAwait(false);
            return replay;
        }
        var created = await credentials.CreateAsync(owner, request, ct).ConfigureAwait(false);
        foreach (var policy in approved)
        {
            var permissions = Permissions(request, policy.TenantId);
            var selected = ResolvePolicyOperations(policy, permissions, request.ExpiresAtUtc, UtcNow);
            try
            {
                await policies.CreateAsync(new(policy.Name, environment, policy.Effect, 0,
                    new(McpOperatorPrincipalSelectorKind.OAuthClientId, created.CredentialId),
                    ResolvePolicyTarget(policy),
                    null, policy.Families, null, IntegrationAllAccessReconciliation.Stamp(policy.Constraints, permissions), policy.ExpiresAtUtc, null, "integration-setup:" + id.ToString("N"))
                {
                    IntegrationCredentialId = created.CredentialId, Resource = request.Resource,
                    IntegrationReviewApproved = true, Operations = selected
                }, owner, ct).ConfigureAwait(false);
            }
            catch (ArgumentException)
            {
                throw IntegrationCredentialGrantValidationException.Invalid("policies", "integration_policy_invalid", policy.TenantId);
            }
        }
        identity.IntegrationSetupAttempts.Add(new()
        {
            Id = id.ToString("N"), OwnerPrincipalId = owner, CredentialId = created.CredentialId, RequestHash = hash,
            ProtectedDelivery = Protector(id.ToString("N")).Protect(JsonSerializer.Serialize(created)),
            DeliveryExpiresAtUtc = UtcNow.AddMinutes(5)
        });
        await identity.SaveChangesAsync(ct).ConfigureAwait(false);
        await transaction.CommitAsync(ct).ConfigureAwait(false);
        return created;
    }

    private static IReadOnlyList<string> Permissions(IntegrationCredentialCreateRequest request, int tenantId) =>
        tenantId == 0 ? request.InstancePermissions ?? [] : request.Grants.Where(g => g.TenantId == tenantId).Select(g => g.Permission).ToArray();

    internal static McpOperatorTargetSelector ResolvePolicyTarget(McpIntegrationPolicy policy)
    {
        var kind = policy.TenantId == 0 ? McpOperatorTargetSelectorKind.ControlPlane : McpOperatorTargetSelectorKind.Tenant;
        if (policy.TargetSelector is not { } selector) return new(kind, policy.TenantId);
        if (selector.Kind != kind || selector.TenantId != policy.TenantId || selector.AgentId is not null ||
            selector.ClientTag is not null || (policy.TenantId == 0 && (selector.AgentIds is not null || selector.ClientTags is not null)) ||
            selector.AgentIds is { Count: 0 } || selector.ClientTags is { Count: 0 })
            throw IntegrationCredentialGrantValidationException.Invalid("policies", "integration_policy_target_invalid", policy.TenantId);
        return selector;
    }

    public async Task AcknowledgeAsync(string owner, string requestId, CancellationToken ct)
    {
        if (!Guid.TryParse(requestId, out var id)) throw new ArgumentException("Unknown setup request.");
        await using var transaction = await identity.Database.BeginTransactionAsync(ct).ConfigureAwait(false);
        await identity.Database.ExecuteSqlInterpolatedAsync($"SELECT pg_advisory_xact_lock(hashtextextended({"integration-setup:" + id.ToString("N")}, 0))", ct).ConfigureAwait(false);
        var attempt = await identity.IntegrationSetupAttempts.AsNoTracking().SingleOrDefaultAsync(x => x.Id == id.ToString("N") && x.OwnerPrincipalId == owner, ct).ConfigureAwait(false);
        if (attempt is { Acknowledged: false } && attempt.DeliveryExpiresAtUtc <= UtcNow)
            throw new InvalidOperationException("The handoff expired. The unacknowledged credential will be revoked; create a new setup.");
        await identity.IntegrationSetupAttempts.Where(x => x.Id == id.ToString("N") && x.OwnerPrincipalId == owner)
            .ExecuteUpdateAsync(update => update.SetProperty(x => x.ProtectedDelivery, (string?)null).SetProperty(x => x.Acknowledged, true), ct).ConfigureAwait(false);
        await transaction.CommitAsync(ct).ConfigureAwait(false);
    }

    public async Task CleanupAsync(CancellationToken ct)
    {
        var now = UtcNow;
        var expired = await identity.IntegrationSetupAttempts.AsNoTracking().Where(x => !x.Acknowledged && x.DeliveryExpiresAtUtc <= now)
            .Take(100).Select(x => x.Id).ToListAsync(ct).ConfigureAwait(false);
        foreach (var id in expired)
        {
            await using var transaction = await identity.Database.BeginTransactionAsync(ct).ConfigureAwait(false);
            await identity.Database.ExecuteSqlInterpolatedAsync($"SELECT pg_advisory_xact_lock(hashtextextended({"integration-setup:" + id}, 0))", ct).ConfigureAwait(false);
            var attempt = await identity.IntegrationSetupAttempts.SingleAsync(x => x.Id == id, ct).ConfigureAwait(false);
            if (attempt.Acknowledged) { await transaction.CommitAsync(ct).ConfigureAwait(false); continue; }
            await credentials.RevokeAsync(attempt.OwnerPrincipalId, attempt.CredentialId, attempt.OwnerPrincipalId, ct).ConfigureAwait(false);
            attempt.ProtectedDelivery = null; attempt.Acknowledged = true;
            await identity.SaveChangesAsync(ct).ConfigureAwait(false);
            await transaction.CommitAsync(ct).ConfigureAwait(false);
        }
    }

    private IDataProtector Protector(string id) => protection.CreateProtector("NetRatel.IntegrationSetup.Handoff.v1", id);

    public static void ValidateUsableLimits(McpIntegrationPolicy policy)
        => McpIntegrationPolicyCatalog.ValidateUsableLimits(policy);

    internal static void ValidatePolicyScopes(IReadOnlyCollection<int> scopes, IReadOnlyList<McpIntegrationPolicy> plan)
    {
        if (plan.Count != scopes.Count || plan.Any(policy => policy is null) ||
            !plan.Select(policy => policy.TenantId).Order().SequenceEqual(scopes.Order()))
            throw IntegrationCredentialGrantValidationException.Invalid("policies", "integration_policies_required",
                requested: plan.Count, limit: scopes.Count);
    }

    internal static IReadOnlyList<string> ResolvePolicyOperations(McpIntegrationPolicy policy, IEnumerable<string> permissions,
        DateTimeOffset credentialExpiry, DateTimeOffset now)
    {
        if (policy.ExpiresAtUtc <= now || policy.ExpiresAtUtc > credentialExpiry || !ReviewedMcpAccessExpiry.IsSupported(policy.ExpiresAtUtc))
            throw IntegrationCredentialGrantValidationException.Invalid("policies", "integration_policy_expiry_invalid", policy.TenantId);
        var supported = McpIntegrationPolicyCatalog.Supported(policy.TenantId, permissions);
        var availableFamilies = McpIntegrationPolicyCatalog.FamiliesFor(supported);
        var available = McpIntegrationPolicyCatalog.OperationsFor(supported, policy.Families);
        if (string.IsNullOrWhiteSpace(policy.Name) || !Enum.IsDefined(policy.Effect) || policy.Constraints is null ||
            policy.Families == McpOperatorOperationFamily.None || (policy.Families & ~availableFamilies) != 0 ||
            policy.Constraints.AllOperations && policy.Families != availableFamilies ||
            policy.Operations is { } selected && (selected.Count == 0 || selected.Count > available.Count ||
                selected.Distinct(StringComparer.Ordinal).Count() != selected.Count || selected.Any(operation => !available.Contains(operation)) ||
                policy.Constraints.AllOperations && selected.Count != available.Count))
            throw IntegrationCredentialGrantValidationException.Invalid("policies", "integration_policy_invalid", policy.TenantId);
        try
        {
            ValidateUsableLimits(policy);
        }
        catch (ArgumentException)
        {
            throw IntegrationCredentialGrantValidationException.Invalid("policies", "integration_policy_invalid", policy.TenantId);
        }
        return policy.Operations ?? available;
    }
}
