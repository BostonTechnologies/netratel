using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using NetRatel.Application.Operations;
using NetRatel.Infrastructure.Identity.Authorization;
using NetRatel.Infrastructure.Persistence;
using NetRatel.Shared.Connectivity;

namespace NetRatel.Infrastructure.Identity;

public sealed partial class IntegrationCredentialLifecycle
{
    private sealed record ExpiryPlan(string Revision, DateTimeOffset ExpiresAtUtc, string PolicyHash, DateTimeOffset ReviewExpiresAtUtc);

    public async Task<IntegrationExpiryPreview> PreviewExpiryAsync(string owner, string id,
        IntegrationExpiryPreviewRequest request, CancellationToken ct)
    {
        var credential = await FindOwnedAsync(owner, id, ct, locked: false).ConfigureAwait(false)
            ?? throw new KeyNotFoundException("The integration credential is unavailable.");
        var now = clock.GetUtcNow();
        RequireExtension(credential, request.ExpectedRevision, request.ExpiresAtUtc, now);
        var changes = await ExpiryPoliciesAsync(credential, ct).ConfigureAwait(false);
        await RequirePolicyAuthorityAsync(owner, changes, ct).ConfigureAwait(false);
        var plan = new ExpiryPlan(request.ExpectedRevision, request.ExpiresAtUtc, PolicyHash(changes), now.AddMinutes(10));
        return new(credential.ExpiresAtUtc, request.ExpiresAtUtc, changes,
            ExpiryProtector(owner, id).Protect(JsonSerializer.Serialize(plan)));
    }

    public async Task<IntegrationCredentialSummary> ExtendExpiryAsync(string owner, string id, string token, CancellationToken ct)
    {
        var plan = ReadExpiryPlan(owner, id, token);
        await using var tx = await db.Database.BeginTransactionAsync(ct).ConfigureAwait(false);
        var credential = await LockOwnedAsync(owner, id, ct).ConfigureAwait(false);
        var now = clock.GetUtcNow();
        if (plan.ReviewExpiresAtUtc <= now) throw Conflict("credential_expiry_review_expired", "Review the expiry change again.");
        RequireExtension(credential, plan.Revision, plan.ExpiresAtUtc, now);
        application.Database.SetDbConnection(db.Database.GetDbConnection(), contextOwnsConnection: false);
        await using var enlistment = await application.Database.UseTransactionAsync(tx.GetDbTransaction(), ct).ConfigureAwait(false);
        var current = await ExpiryPoliciesAsync(credential, ct).ConfigureAwait(false);
        await RequirePolicyAuthorityAsync(owner, current, ct).ConfigureAwait(false);
        if (plan.PolicyHash != PolicyHash(current))
            throw Conflict("credential_expiry_policy_changed", "An associated policy changed. Review the current deadlines again.");

        var policies = current.Where(change => change.WillExtend).ToArray();
        foreach (var policy in policies)
        {
            var updated = await application.McpOperatorPolicies.Where(row => row.Id == policy.PolicyId && row.Version == policy.Version)
                .ExecuteUpdateAsync(update => update.SetProperty(row => row.ExpiresAtUtc, plan.ExpiresAtUtc)
                    .SetProperty(row => row.Version, row => row.Version + 1), ct).ConfigureAwait(false);
            if (updated != 1) throw Conflict("credential_expiry_policy_changed", "An associated policy changed. Review the current deadlines again.");
            application.McpOperatorPolicyChangeAudits.Add(new()
            {
                Id = Guid.NewGuid(), PolicyId = policy.PolicyId, TenantId = policy.TenantId, Version = policy.Version + 1,
                ActorId = owner, Action = "credential_expiry_extended", OccurredAtUtc = now
            });
        }

        Audit(credential, now, "expiry_extended", new
        {
            PreviousExpiryUtc = credential.ExpiresAtUtc, plan.ExpiresAtUtc, PolicyIds = policies.Select(policy => policy.PolicyId).ToArray()
        });
        credential.ExpiresAtUtc = plan.ExpiresAtUtc;
        await application.SaveChangesAsync(ct).ConfigureAwait(false);
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        await tx.CommitAsync(ct).ConfigureAwait(false);
        return IntegrationCredentialService.Summary(credential);
    }

    private async Task<IntegrationExpiryPolicyChange[]> ExpiryPoliciesAsync(IntegrationCredential credential, CancellationToken ct)
    {
        if (credential.Purpose != IntegrationCredentialPurpose.HttpMcp) return [];
        var setup = await db.IntegrationSetupAttempts.AsNoTracking().Where(attempt => attempt.CredentialId == credential.Id &&
                attempt.OwnerPrincipalId == credential.OwnerPrincipalId && attempt.Acknowledged)
            .Select(attempt => attempt.Id).ToArrayAsync(ct).ConfigureAwait(false);
        var policies = await application.McpOperatorPolicies.AsNoTracking().Where(policy =>
                (policy.IntegrationCredentialId == credential.Id || policy.PrincipalSelectorKind == McpOperatorPrincipalSelectorKind.OAuthClientId &&
                    policy.PrincipalSelectorValue == credential.Id) && (policy.Resource == null || policy.Resource == credential.Resource))
            .OrderBy(policy => policy.TenantId).ThenBy(policy => policy.Id).ToArrayAsync(ct).ConfigureAwait(false);
        return policies.Select(policy => new IntegrationExpiryPolicyChange(policy.Id, policy.TenantId, policy.Name,
            policy.Version, policy.ExpiresAtUtc, policy.ReviewByUtc, FollowsCredential(policy, credential, setup))).ToArray();
    }

    private static bool FollowsCredential(McpOperatorPolicyRecord policy, IntegrationCredential credential, string[] setup) =>
        policy.IntegrationCredentialId == credential.Id && policy.Resource == credential.Resource && policy.ParentPolicyId is null &&
        !policy.IsContainer && policy.LifecycleState == McpOperatorPolicyLifecycleState.Active && policy.DisabledAtUtc is null &&
        policy.Effect == McpOperatorPolicyEffect.Allow && policy.ExpiresAtUtc == credential.ExpiresAtUtc &&
        (setup.Any(id => policy.AuditReference == $"integration-setup:{id}") ||
            credential.PairingRequestId is { } pairing && credential.PairingAcknowledgedAtUtc is not null &&
            policy.AuditReference == $"pairing:{pairing}:base:{policy.TenantId}");

    private static void RequireExtension(IntegrationCredential credential, string revision, DateTimeOffset expiry, DateTimeOffset now)
    {
        RequireActive(credential, now);
        RequireRevision(credential, revision);
        if (IntegrationCredentialService.AbandonedCompromise(credential, now) ||
            credential.RotationAcknowledgedAtUtc is null && credential.RotationDeadlineUtc > now)
            throw Conflict("credential_rotation_pending", "Complete or recover key rotation before extending expiry.");
        if (expiry <= credential.ExpiresAtUtc || !ReviewedMcpAccessExpiry.IsSupported(expiry) || !IntegrationCredentialLifetime.Includes(expiry, now))
            throw Conflict("credential_expiry_invalid", "Choose an exact UTC expiry after the current expiry and within twelve calendar months of server time.");
    }

    private async Task RequirePolicyAuthorityAsync(string owner, IntegrationExpiryPolicyChange[] changes, CancellationToken ct)
    {
        if (changes.Any(change => change.WillExtend) && !await access.AuthorizeAsync(IntegrationCredentialGrantValidator.OwnerPrincipal(owner),
                NetRatelPermissions.McpPolicyAdministration, null, ct).ConfigureAwait(false))
            throw new UnauthorizedAccessException();
    }

    private ExpiryPlan ReadExpiryPlan(string owner, string id, string token)
    {
        if (token is { Length: > 0 and <= 4096 })
        {
            try
            {
                var plan = JsonSerializer.Deserialize<ExpiryPlan>(ExpiryProtector(owner, id).Unprotect(token));
                if (plan is not null) return plan;
            }
            catch (Exception error) when (error is CryptographicException or JsonException)
            { throw Conflict("credential_expiry_review_invalid", "Review the expiry change again."); }
        }
        throw Conflict("credential_expiry_review_invalid", "Review the expiry change again.");
    }

    private IDataProtector ExpiryProtector(string owner, string id) =>
        protection.CreateProtector("NetRatel.IntegrationCredential.Expiry.v1", owner, id);

    private static string PolicyHash(IntegrationExpiryPolicyChange[] changes) =>
        IntegrationCredentialService.Hash(JsonSerializer.Serialize(changes));
}
