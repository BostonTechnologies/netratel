using Microsoft.EntityFrameworkCore;
using NetRatel.Shared.Contracts.Jobs;

namespace NetRatel.Infrastructure.Persistence;

public sealed class JobScheduleOccurrenceRecord
{
    public long JobId { get; set; }
    public long Revision { get; set; }
    public DateTimeOffset ScheduledAtUtc { get; set; }
    public int TenantId { get; set; }
    public JobScheduleOutcome Outcome { get; set; }
    public Guid? LeaseToken { get; set; }
    public DateTimeOffset? LeaseUntilUtc { get; set; }
    public DateTimeOffset ClaimedAtUtc { get; set; }
    public DateTimeOffset? ResolvedAtUtc { get; set; }
    public DateTimeOffset? AdmittedAtUtc { get; set; }
    public DateTimeOffset? MissedThroughUtc { get; set; }
    public long? ParentRunId { get; set; }
    public string? Reason { get; set; }

    public JobScheduleOccurrenceDto ToDto() => new(Revision, ScheduledAtUtc, Outcome, Reason,
        AdmittedAtUtc, MissedThroughUtc, ParentRunId is { } parent ? checked((ulong)parent) : null);
}

internal static class JobScheduleModelConfiguration
{
    internal static void ConfigureJobScheduleModel(this ModelBuilder model)
    {
        model.Entity<JobDefinition>(entity =>
        {
            entity.HasIndex(job => new { job.NextScheduledAtUtc, job.Id })
                .HasFilter("""
                    "ScheduleActivation" = 2 AND "DeletedAtUtc" IS NULL AND "NextScheduledAtUtc" IS NOT NULL
                    """);
            entity.Property(job => job.LastScheduleOccurrenceJson).HasColumnType("jsonb");
            entity.ToTable("Jobs", table => table.HasCheckConstraint("CK_Jobs_ScheduleCursor", """
                (("ScheduleActivation" = 2) = ("NextScheduledAtUtc" IS NOT NULL))
                AND ("ScheduleActivation" <> 2 OR ("ScheduleRevision" > 0 AND "TenantId" IS NOT NULL AND "TenantId" > 0))
                """));
        });
        model.Entity<JobScheduleOccurrenceRecord>(entity =>
        {
            entity.ToTable("JobScheduleOccurrences", table =>
            {
                table.HasCheckConstraint("CK_JobScheduleOccurrences_Lease", """
                    ("Outcome" = 0 AND "LeaseToken" IS NOT NULL AND "LeaseUntilUtc" IS NOT NULL AND "ResolvedAtUtc" IS NULL)
                    OR ("Outcome" <> 0 AND "LeaseToken" IS NULL AND "LeaseUntilUtc" IS NULL AND "ResolvedAtUtc" IS NOT NULL)
                    """);
                table.HasCheckConstraint("CK_JobScheduleOccurrences_Admission", """
                    ("Outcome" = 1 AND "ParentRunId" IS NOT NULL AND "AdmittedAtUtc" IS NOT NULL)
                    OR ("Outcome" <> 1 AND "ParentRunId" IS NULL AND "AdmittedAtUtc" IS NULL)
                    """);
            });
            entity.HasKey(row => new { row.JobId, row.Revision, row.ScheduledAtUtc });
            entity.HasIndex(row => new { row.JobId, row.TenantId, row.ScheduledAtUtc });
            entity.HasIndex(row => new { row.LeaseUntilUtc, row.JobId }).HasFilter("\"Outcome\" = 0");
            entity.HasIndex(row => row.ResolvedAtUtc).HasFilter("\"ResolvedAtUtc\" IS NOT NULL");
            entity.HasIndex(row => row.ParentRunId).IsUnique();
            entity.Property(row => row.Reason).HasMaxLength(128);
            entity.HasOne<JobDefinition>().WithMany().HasForeignKey(row => row.JobId).OnDelete(DeleteBehavior.Restrict);
            entity.HasOne<JobRunRecord>().WithMany().HasForeignKey(row => row.ParentRunId).OnDelete(DeleteBehavior.Restrict);
        });
        model.Entity<JobRunRecord>(entity => entity.HasIndex(run => new { run.JobId, run.Status })
            .HasFilter("""
                "IsAggregate" AND ("StartedBy" = 'scheduler:cron' OR "StartedBy" = 'hangfire:schedule')
                """));
    }
}
