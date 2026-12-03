namespace NetRatel.Infrastructure.Identity.Authorization;

/// <summary>Identifies the tenant a principal belongs to. Authority comes from scoped grants.</summary>
public sealed class TenantMembership
{
    public required string PrincipalId { get; init; }
    public required int TenantId { get; init; }
    public DateTimeOffset CreatedAtUtc { get; init; }
    public string? CreatedByPrincipalId { get; init; }
}
