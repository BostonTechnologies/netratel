namespace NetRatel.Infrastructure.Identity.Authorization;

public sealed class IdentityAccessAuditEvent
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public string? ActorPrincipalId { get; init; }
    public required string TargetId { get; init; }
    public int? TenantId { get; init; }
    public required string Action { get; init; }
    public string? Before { get; init; }
    public string? After { get; init; }
    public long Revision { get; init; }
    public required DateTimeOffset OccurredAtUtc { get; init; }
    public string? Reason { get; init; }
}
