using System.Text.Json.Serialization;
using NetRatel.Shared.Connectivity;

// Kept in the original namespace for source and assembly-forwarding compatibility.
namespace NetRatel.Infrastructure.Identity;

/// <summary>Credential trust boundaries are intentionally purpose-separated.</summary>
public enum IntegrationCredentialPurpose
{
    Api = 0,
    HttpMcp = 1
}

public sealed record IntegrationCredentialGrantRequest(int TenantId, string Permission);

public sealed record IntegrationCredentialOwner(string PrincipalId, string? DisplayName, string? Email,
    string? Issuer, string? Subject)
{
    public string Label => DisplayName ?? Email ?? Subject ?? PrincipalId;
}

public sealed record IntegrationCredentialBlockedScope(int TenantId, IReadOnlyList<string> MissingPermissions);

public enum IntegrationKeyRotationMode { Planned, Compromise }

public sealed record IntegrationKeyRotationState(Guid RequestId, IntegrationKeyRotationMode Mode,
    long ReplacementGeneration, DateTimeOffset HandoffExpiresAtUtc, DateTimeOffset? AcknowledgedAtUtc, string? ExpectedRevision = null);

public sealed record IntegrationKeyRotationRequest(Guid RequestId, string ExpectedRevision, IntegrationKeyRotationMode Mode);

public sealed record IntegrationKeyRotationAcknowledgement(string ExpectedRevision);

public sealed record IntegrationExpiryPreviewRequest(
    [property: JsonConverter(typeof(ReviewedMcpAccessExpiryJsonConverter))] DateTimeOffset ExpiresAtUtc, string ExpectedRevision);

public sealed record IntegrationExpiryConfirmation(string PlanToken);

public sealed record IntegrationExpiryPolicyChange(Guid PolicyId, int TenantId, string Name, long Version,
    DateTimeOffset? ExpiresAtUtc, DateTimeOffset? ReviewByUtc, bool WillExtend);

public sealed record IntegrationExpiryPreview(DateTimeOffset CurrentExpiryUtc, DateTimeOffset ExpiresAtUtc,
    IReadOnlyList<IntegrationExpiryPolicyChange> Policies, string PlanToken);

public sealed record IntegrationCredentialSummary(
    string Id,
    string PublicId,
    string TokenPrefix,
    string Name,
    IntegrationCredentialPurpose Purpose,
    string? Resource,
    DateTimeOffset CreatedAtUtc,
    DateTimeOffset ExpiresAtUtc,
    DateTimeOffset? RevokedAtUtc,
    DateTimeOffset? LastUsedAtUtc,
    IReadOnlyList<IntegrationCredentialGrantRequest> Grants)
{
    public IReadOnlyList<string> InstancePermissions { get; init; } = [];
    public long KeyGeneration { get; init; } = 1;
    public string? LifecycleRevision { get; init; }
    public IntegrationKeyRotationState? Rotation { get; init; }
}
