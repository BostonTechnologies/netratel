using Microsoft.EntityFrameworkCore;
using NetRatel.Shared.Contracts.Flows;

namespace NetRatel.Infrastructure.Persistence;

public sealed class IncidentDeliveryResolutionRecord
{
    public long Id { get; set; }
    public int TenantId { get; init; }
    public Guid RunId { get; init; }
    public Guid NodeId { get; init; }
    public Guid OccurrenceId { get; init; }
    public Guid OperationId { get; init; }
    public IncidentDeliveryDecision Decision { get; init; }
    public IncidentDeliveryResolution Resolution { get; set; }
    public string Actor { get; init; } = "";
    public string? IntegrationCredentialId { get; init; }
    public string Reason { get; init; } = "";
    public string PreviewToken { get; init; } = "";
    public DateTimeOffset RequestedAtUtc { get; init; }
    public DateTimeOffset? FinishedAtUtc { get; set; }
    public Guid? ConnectorId { get; init; }
    public long? ConnectorRevision { get; init; }
    public string? PeerJson { get; init; }
    public string? PreparationJson { get; set; }
    public string? ActionJson { get; set; }
    public string? ReceiptJson { get; set; }
    public string Code { get; set; } = "";
    public int PreviousAttempts { get; init; }
    public int PostAttempts { get; set; }
    public DateTimeOffset? LastAttemptUtc { get; set; }
    public bool MayHaveCommitted { get; set; }
    public Guid? LeaseToken { get; set; }
    public Guid? PostLeaseToken { get; set; }
    public DateTimeOffset? LeaseExpiresAtUtc { get; set; }

    internal static void Configure(ModelBuilder builder)
    {
        builder.Entity<IncidentDeliveryResolutionRecord>(entity =>
        {
            entity.ToTable("IncidentDeliveryResolutions");
            entity.HasKey(row => row.Id);
            entity.HasIndex(row => new { row.TenantId, row.RunId, row.NodeId, row.OperationId }).IsUnique();
            entity.HasIndex(row => new { row.TenantId, row.RunId, row.NodeId, row.Id });
            entity.HasIndex(row => new { row.TenantId, row.OccurrenceId, row.Resolution });
            entity.HasIndex(row => new { row.Resolution, row.LeaseExpiresAtUtc, row.Id })
                .HasFilter(""" "Resolution" IN (1, 2) """);
            entity.HasIndex(row => new { row.TenantId, row.RunId, row.NodeId }).IsUnique()
                .HasFilter(""" "Resolution" IN (1, 2) """);
            entity.Property(row => row.Actor).HasMaxLength(256);
            entity.Property(row => row.IntegrationCredentialId).HasMaxLength(256);
            entity.Property(row => row.Reason).HasMaxLength(IncidentDeliveryLimits.MaximumReasonLength);
            entity.Property(row => row.PreviewToken).HasMaxLength(64);
            entity.Property(row => row.Code).HasMaxLength(128);
            entity.Property(row => row.PeerJson).HasColumnType("jsonb");
            entity.Property(row => row.PreparationJson).HasColumnType("jsonb");
            entity.Property(row => row.ActionJson).HasColumnType("jsonb");
            entity.Property(row => row.ReceiptJson).HasColumnType("jsonb");
            entity.HasOne<FlowActionRecord>().WithMany().HasForeignKey(row => new { row.TenantId, row.RunId, row.NodeId })
                .HasPrincipalKey(row => new { row.TenantId, row.RunId, row.NodeId }).OnDelete(DeleteBehavior.Cascade);
        });
    }
}
