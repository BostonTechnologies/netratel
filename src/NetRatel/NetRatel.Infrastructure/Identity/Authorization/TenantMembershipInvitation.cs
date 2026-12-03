namespace NetRatel.Infrastructure.Identity.Authorization;

public sealed class TenantMembershipInvitation
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public required int TenantId { get; init; }
    public required string IssuerPrincipalId { get; init; }
    public required string TokenDigest { get; init; }
    public required string RecipientDigest { get; init; }
    public required DateTimeOffset ExpiresAtUtc { get; init; }
    public DateTimeOffset? RedeemedAtUtc { get; set; }
}
