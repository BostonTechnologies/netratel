using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using NetRatel.Infrastructure.Identity.Authorization;
using NetRatel.Infrastructure.Persistence;

namespace NetRatel.Infrastructure.Identity;

public sealed record IntegrationKeyRotationDelivery(IntegrationCredentialSecret Key, string ConfirmationRevision,
    long Generation, DateTimeOffset HandoffExpiresAtUtc);

public sealed class IntegrationCredentialLifecycleException(string code, string message) : InvalidOperationException(message)
{
    public string Code { get; } = code;
}

public sealed partial class IntegrationCredentialLifecycle(NetRatelIdentityDbContext db, OrchestratorDbContext application,
    IDataProtectionProvider protection, TimeProvider clock, IEffectiveAccessService access)
{
    private static readonly TimeSpan HandoffLifetime = TimeSpan.FromMinutes(5);

    public async Task<IntegrationKeyRotationDelivery> RotateAsync(string owner, string id,
        IntegrationKeyRotationRequest request, CancellationToken ct)
    {
        if (request.RequestId == Guid.Empty || !Enum.IsDefined(request.Mode) || !IsRevision(request.ExpectedRevision))
            throw Conflict("credential_rotation_invalid", "Review the credential and submit a new rotation request.");
        await using var tx = await db.Database.BeginTransactionAsync(ct).ConfigureAwait(false);
        var credential = await LockOwnedAsync(owner, id, ct).ConfigureAwait(false);
        var now = clock.GetUtcNow();
        RequireActive(credential, now);
        if (credential.RotationRequestId == request.RequestId)
        {
            if (credential.RotationMode != request.Mode || credential.RotationExpectedRevision != request.ExpectedRevision ||
                credential.RotationDeadlineUtc <= now || credential.ProtectedRotationDelivery is not { } delivery)
                throw Conflict("credential_rotation_closed", "This key handoff is closed or differs from the original rotation request.");
            IntegrationKeyRotationDelivery replay;
            try
            {
                replay = JsonSerializer.Deserialize<IntegrationKeyRotationDelivery>(Protector(credential, request.RequestId).Unprotect(delivery))
                    ?? throw new CryptographicException();
            }
            catch (Exception error) when (error is CryptographicException or JsonException)
            { throw Conflict("credential_rotation_delivery_unavailable", "The protected key handoff is unavailable. Check the credential's rotation state."); }
            RequireRevision(credential, replay.ConfirmationRevision);
            await tx.CommitAsync(ct).ConfigureAwait(false);
            return replay;
        }
        RequireRevision(credential, request.ExpectedRevision);
        if (request.Mode == IntegrationKeyRotationMode.Planned && credential.RotationAcknowledgedAtUtc is null && credential.RotationDeadlineUtc > now)
            throw Conflict("credential_rotation_pending", "Complete the current rotation or wait for its handoff to expire.");
        if (IntegrationCredentialService.AbandonedCompromise(credential, now) && request.Mode != IntegrationKeyRotationMode.Compromise)
            throw Conflict("credential_rotation_replacement_required", "Issue a new compromise replacement for the invalidated key.");
        if (credential.PairingRequestId is not null && credential.PairingAcknowledgedAtUtc is null ||
            await db.IntegrationSetupAttempts.AnyAsync(attempt => attempt.CredentialId == credential.Id && !attempt.Acknowledged, ct).ConfigureAwait(false))
            throw Conflict("credential_initial_handoff_pending", "Acknowledge the original key delivery before rotating it.");

        var deadline = new DateTimeOffset(now.Add(HandoffLifetime).UtcTicks / TimeSpan.TicksPerMicrosecond * TimeSpan.TicksPerMicrosecond, TimeSpan.Zero);
        if (deadline > credential.ExpiresAtUtc) deadline = credential.ExpiresAtUtc;
        var secret = IntegrationCredentialService.GenerateSecret();
        var prefix = IntegrationCredentialService.PublicPrefix(secret);
        var hash = IntegrationCredentialService.Hash(secret);
        if (credential.ProtectedRotationDelivery is not null)
            ExpireHandoff(credential, now, credential.RotationDeadlineUtc > now ? "rotation_handoff_superseded" : "rotation_handoff_expired");
        credential.RotationRequestId = request.RequestId;
        credential.RotationExpectedRevision = request.ExpectedRevision;
        credential.RotationMode = request.Mode;
        credential.RotationDeadlineUtc = deadline;
        credential.RotationAcknowledgedAtUtc = null;
        credential.LatestKeyGeneration = checked(credential.LatestKeyGeneration + 1);
        if (request.Mode == IntegrationKeyRotationMode.Compromise)
        {
            credential.SecretHash = hash;
            credential.TokenPrefix = prefix;
            credential.KeyGeneration = credential.LatestKeyGeneration;
            Audit(credential, now, "rotation_invalidated", new { credential.KeyGeneration, request.RequestId });
        }
        else
        {
            credential.PendingSecretHash = hash;
            credential.PendingTokenPrefix = prefix;
        }

        var replacement = new IntegrationKeyRotationDelivery(new(id, credential.PublicId, prefix, secret, credential.ExpiresAtUtc),
            IntegrationCredentialService.Summary(credential).LifecycleRevision!, credential.LatestKeyGeneration, deadline);
        credential.ProtectedRotationDelivery = Protector(credential, request.RequestId).Protect(JsonSerializer.Serialize(replacement));
        Audit(credential, now, "rotation_issued", new { request.RequestId, request.Mode, replacement.Generation, Deadline = deadline });
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        await tx.CommitAsync(ct).ConfigureAwait(false);
        return replacement;
    }

    public async Task AcknowledgeRotationAsync(string owner, string id, Guid requestId, string expectedRevision, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct).ConfigureAwait(false);
        var credential = await LockOwnedAsync(owner, id, ct).ConfigureAwait(false);
        var now = clock.GetUtcNow();
        RequireActive(credential, now);
        if (requestId == Guid.Empty || credential.RotationRequestId != requestId || !IsRevision(expectedRevision))
            throw Conflict("credential_rotation_changed", "Reload the current rotation before acknowledging it.");
        if (credential.RotationAcknowledgedAtUtc is not null) return;
        RequireRevision(credential, expectedRevision);
        if (credential.RotationDeadlineUtc <= now || credential.ProtectedRotationDelivery is null)
            throw Conflict("credential_rotation_closed", "The key handoff expired. Review the credential before requesting a replacement.");

        if (credential.RotationMode == IntegrationKeyRotationMode.Planned)
        {
            var retired = credential.KeyGeneration;
            credential.SecretHash = credential.PendingSecretHash ?? throw Conflict("credential_rotation_closed", "The replacement key is unavailable.");
            credential.TokenPrefix = credential.PendingTokenPrefix!;
            credential.KeyGeneration = credential.LatestKeyGeneration;
            Audit(credential, now, "rotation_retired", new { Generation = retired, RequestId = requestId });
        }
        credential.RotationAcknowledgedAtUtc = now;
        ClearHandoff(credential);
        Audit(credential, now, "rotation_acknowledged", new { credential.KeyGeneration, RequestId = requestId });
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        await tx.CommitAsync(ct).ConfigureAwait(false);
    }

    public async Task CleanupRotationsAsync(CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        var expired = await db.IntegrationCredentials.AsNoTracking().Where(row => row.ProtectedRotationDelivery != null &&
            row.RotationDeadlineUtc <= now).Select(row => new { row.Id, row.OwnerPrincipalId }).Take(100).ToArrayAsync(ct).ConfigureAwait(false);
        foreach (var row in expired)
        {
            await using var tx = await db.Database.BeginTransactionAsync(ct).ConfigureAwait(false);
            var credential = await FindOwnedAsync(row.OwnerPrincipalId, row.Id, ct, locked: true).ConfigureAwait(false);
            if (credential is null || credential.ProtectedRotationDelivery is null || credential.RotationDeadlineUtc > now) continue;
            ExpireHandoff(credential, now);
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
            await tx.CommitAsync(ct).ConfigureAwait(false);
        }
    }

    private async Task<IntegrationCredential> LockOwnedAsync(string owner, string id, CancellationToken ct) =>
        await FindOwnedAsync(owner, id, ct, locked: true).ConfigureAwait(false)
        ?? throw new KeyNotFoundException("The integration credential is unavailable.");

    private async Task<IntegrationCredential?> FindOwnedAsync(string owner, string id, CancellationToken ct, bool locked)
    {
        var owned = db.IntegrationCredentials.Where(row => row.Id == id && row.OwnerPrincipalId == owner);
        if (locked && await owned.ExecuteUpdateAsync(update => update.SetProperty(row => row.KeyGeneration, row => row.KeyGeneration), ct).ConfigureAwait(false) == 0)
            return null;
        return await (locked ? owned : owned.AsNoTracking()).Include(row => row.Grants).Include(row => row.InstanceGrants)
            .AsSplitQuery().SingleOrDefaultAsync(ct).ConfigureAwait(false);
    }

    private static void RequireActive(IntegrationCredential credential, DateTimeOffset now)
    {
        if (credential.RevokedAtUtc is not null || credential.ExpiresAtUtc <= now)
            throw Conflict("credential_inactive", "The integration credential is expired or revoked.");
    }

    private static bool IsRevision(string? revision) => revision is { Length: 64 } && revision.All(Uri.IsHexDigit);

    private static void RequireRevision(IntegrationCredential credential, string expectedRevision)
    {
        if (IntegrationCredentialService.Summary(credential).LifecycleRevision != expectedRevision)
            throw Conflict("credential_revision_changed", "The credential changed. Reload its current state and review again.");
    }

    private void ExpireHandoff(IntegrationCredential credential, DateTimeOffset now, string action = "rotation_handoff_expired")
    {
        ClearHandoff(credential);
        Audit(credential, now, action, new { credential.LatestKeyGeneration, credential.RotationRequestId });
    }

    private static void ClearHandoff(IntegrationCredential credential) =>
        credential.PendingSecretHash = credential.PendingTokenPrefix = credential.ProtectedRotationDelivery = null;

    private void Audit(IntegrationCredential credential, DateTimeOffset now, string action, object details) =>
        db.IntegrationCredentialLifecycleEvents.Add(new()
        {
            CredentialId = credential.Id, OwnerPrincipalId = credential.OwnerPrincipalId,
            ActorPrincipalId = credential.OwnerPrincipalId, Action = action, OccurredAtUtc = now,
            DetailsJson = JsonSerializer.Serialize(details)
        });

    private IDataProtector Protector(IntegrationCredential credential, Guid request) => protection.CreateProtector(
        "NetRatel.IntegrationCredential.Rotation.v1", credential.OwnerPrincipalId, credential.Id, request.ToString("N"));

    private static IntegrationCredentialLifecycleException Conflict(string code, string message) => new(code, message);
}
