using Microsoft.EntityFrameworkCore;

namespace NetRatel.Infrastructure.Persistence;

public sealed class IncidentReportRecord
{
    public int TenantId { get; init; }
    public Guid Id { get; init; }
    public string Name { get; set; } = "";
    public string DraftJson { get; set; } = "";
    public string SourceKind { get; init; } = "";
    public long Version { get; set; }
    public int PublishedRevision { get; set; }
    public string? PublishedPin { get; set; }
    public bool Retired { get; set; }
    public string ModifiedBy { get; set; } = "";
    public DateTimeOffset ModifiedAtUtc { get; set; }

    internal static void Configure(ModelBuilder model)
    {
        model.Entity<IncidentReportRecord>(report =>
        {
            report.ToTable("IncidentReports");
            report.HasKey(x => new { x.TenantId, x.Id });
            report.Property(x => x.Version).IsConcurrencyToken();
            report.Property(x => x.Name).HasMaxLength(120);
            report.Property(x => x.SourceKind).HasMaxLength(16);
        });
        model.Entity<IncidentReportRevisionRecord>(revision =>
        {
            revision.ToTable("IncidentReportRevisions");
            revision.HasKey(x => new { x.TenantId, x.Id, x.Revision });
            revision.HasOne<IncidentReportRecord>().WithMany()
                .HasForeignKey(x => new { x.TenantId, x.Id }).OnDelete(DeleteBehavior.Restrict);
        });
    }
}

public sealed class IncidentReportRevisionRecord
{
    public int TenantId { get; init; }
    public Guid Id { get; init; }
    public int Revision { get; init; }
    public string Name { get; init; } = "";
    public string DefinitionJson { get; init; } = "";
    public string PinJson { get; init; } = "";
    public DateTimeOffset PublishedAtUtc { get; init; }
    public string PublishedBy { get; init; } = "";
}
