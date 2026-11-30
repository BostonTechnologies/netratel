namespace NetRatel.Infrastructure.Identity;

/// <summary>
/// An opaque automation credential owned by an application principal. Keys
/// are verified using SHA-256 hashes. A rotation delivery is protected until
/// acknowledgement or the end of its bounded recovery window.
/// </summary>
public sealed class IntegrationCredential
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");

    /// <summary>A non-secret lookup identifier displayed to the owner.</summary>
    public string PublicId { get; set; } = string.Empty;

    /// <summary>Non-secret prefix shown in the management UI and audit output.</summary>
    public string TokenPrefix { get; set; } = string.Empty;

    /// <summary>Hex-encoded SHA-256 verifier of the complete bearer secret.</summary>
    public string SecretHash { get; set; } = string.Empty;

    public long KeyGeneration { get; set; } = 1;
    public long LatestKeyGeneration { get; set; } = 1;
    public Guid? RotationRequestId { get; set; }
    public string? RotationExpectedRevision { get; set; }
    public IntegrationKeyRotationMode? RotationMode { get; set; }
    public DateTimeOffset? RotationDeadlineUtc { get; set; }
    public DateTimeOffset? RotationAcknowledgedAtUtc { get; set; }
    public string? PendingSecretHash { get; set; }
    public string? PendingTokenPrefix { get; set; }
    public string? ProtectedRotationDelivery { get; set; }

    public string OwnerPrincipalId { get; set; } = string.Empty;

    public IntegrationCredentialPurpose Purpose { get; set; }

    /// <summary>Reserved for the canonical paired HTTP MCP resource in P08.</summary>
    public string? Resource { get; set; }

    public string Name { get; set; } = string.Empty;

    /// <summary>Non-secret correlation retained after the bounded pairing request is purged.</summary>
    public string? PairingRequestId { get; set; }
    public DateTimeOffset? PairingAcknowledgedAtUtc { get; set; }

    public DateTimeOffset CreatedAtUtc { get; set; } = DateTimeOffset.UtcNow;

    public DateTimeOffset ExpiresAtUtc { get; set; }

    public DateTimeOffset? RevokedAtUtc { get; set; }

    public DateTimeOffset? LastUsedAtUtc { get; set; }

    public string? RevokedByPrincipalId { get; set; }

    public List<IntegrationCredentialGrant> Grants { get; set; } = [];
    public List<IntegrationCredentialInstanceGrant> InstanceGrants { get; set; } = [];
}

/// <summary>A tenant and permission are one grant tuple, never independent sets.</summary>
public sealed class IntegrationCredentialGrant
{
    public string CredentialId { get; set; } = string.Empty;

    public int TenantId { get; set; }

    public string Permission { get; set; } = string.Empty;

    public IntegrationCredential? Credential { get; set; }
}

/// <summary>Explicit non-tenant grant for a catalogued instance-level operation.</summary>
public sealed class IntegrationCredentialInstanceGrant
{
    public string CredentialId { get; set; } = string.Empty;
    public string Permission { get; set; } = string.Empty;
    public IntegrationCredential? Credential { get; set; }
}
