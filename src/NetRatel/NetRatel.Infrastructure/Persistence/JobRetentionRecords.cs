using Microsoft.EntityFrameworkCore;

namespace NetRatel.Infrastructure.Persistence;

internal sealed class JobRetentionPolicyRecord
{
    public int TenantId { get; set; }
    public long Revision { get; set; }
    public bool Enabled { get; set; }
    public int? OutputDays { get; set; }
    public int? ObservationDays { get; set; }
    public int? RunDetailDays { get; set; }
    public DateTimeOffset UpdatedAtUtc { get; set; }
    public DateTimeOffset? LastSuccessfulPurgeUtc { get; set; }
    public DateTimeOffset? LastAttemptUtc { get; set; }
    public int LastOutputLogs { get; set; }
    public int LastOutputPayloads { get; set; }
    public int LastObservations { get; set; }
    public int LastRunDetails { get; set; }
    public string? LastError { get; set; }
}

internal sealed class JobRetentionPolicyAuditRecord
{
    public int TenantId { get; set; }
    public long Revision { get; set; }
    public string Actor { get; set; } = string.Empty;
    public string Reason { get; set; } = string.Empty;
    public string PolicyJson { get; set; } = string.Empty;
    public DateTimeOffset ChangedAtUtc { get; set; }
}

internal static class JobRetentionModelConfiguration
{
    public static void ConfigureJobRetention(this ModelBuilder model)
    {
        model.Entity<JobRetentionPolicyRecord>(entity =>
        {
            entity.ToTable("JobRetentionPolicies");
            entity.HasKey(x => x.TenantId);
            entity.HasOne<Tenant>().WithOne().HasForeignKey<JobRetentionPolicyRecord>(x => x.TenantId)
                .OnDelete(DeleteBehavior.Cascade);
            entity.Property(x => x.Revision).IsConcurrencyToken();
            entity.Property(x => x.LastError).HasMaxLength(80);
            entity.HasIndex(x => new { x.Enabled, x.TenantId });
        });
        model.Entity<JobRetentionPolicyAuditRecord>(entity =>
        {
            entity.ToTable("JobRetentionPolicyAudits");
            entity.HasKey(x => new { x.TenantId, x.Revision });
            entity.Property(x => x.Actor).HasMaxLength(256);
            entity.Property(x => x.Reason).HasMaxLength(512);
            entity.Property(x => x.PolicyJson).HasColumnType("jsonb");
        });
        model.Entity<JobTaskLogRecord>().HasIndex(x => new { x.TenantId, x.TimestampUtc, x.Id });
        model.Entity<JobTaskActivityRecord>().HasIndex(x => new { x.TenantId, x.CompletedAtUtc, x.Id });
        model.Entity<JobShadowObservationRecord>().HasIndex(x => new { x.TenantId, x.RecordedAtUtc, x.Id });
        model.Entity<JobRunRecord>().HasIndex(x => new { x.TenantId, x.CompletedAtUtc, x.Id });
    }
}
