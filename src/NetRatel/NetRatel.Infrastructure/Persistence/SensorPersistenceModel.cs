using Microsoft.EntityFrameworkCore;

namespace NetRatel.Infrastructure.Persistence;

internal static class SensorPersistenceModel
{
    private const string ExactSource = """
        ("SourceKind" = 1 AND "AgentId" IS NULL) OR
        ("SourceKind" = 2 AND "AgentId" IS NOT NULL AND "AgentId" <> '00000000-0000-0000-0000-000000000000')
        """;

    public static void Configure(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<SensorDefinitionRecord>(entity =>
        {
            entity.ToTable("Sensors", table =>
            {
                table.HasCheckConstraint("CK_Sensors_Source", ExactSource);
                table.HasCheckConstraint("CK_Sensors_Revision", """ "Revision" > 0 AND "SchemaVersion" > 0 """);
                table.HasCheckConstraint("CK_Sensors_Retirement", """ "RetiredAtUtc" IS NULL OR NOT "Enabled" """);
            });
            entity.HasKey(row => new { row.TenantId, row.SensorId });
            entity.Property(row => row.Revision).IsConcurrencyToken();
            entity.Property(row => row.SettingsJson).HasColumnType("jsonb");
            entity.Property(row => row.DelegatedPolicyJson).HasColumnType("jsonb");
            entity.Property(row => row.Name).HasMaxLength(128);
            entity.Property(row => row.TargetLabel).HasMaxLength(288);
            entity.Property(row => row.PrincipalId).HasMaxLength(256);
            entity.Property(row => row.IntegrationCredentialId).HasMaxLength(128);
            entity.Property(row => row.FlowPrincipalId).HasMaxLength(256);
            entity.Property(row => row.FlowCredentialId).HasMaxLength(128);
            entity.HasIndex(row => new { row.TenantId, row.Name, row.SensorId }).HasFilter(""" "RetiredAtUtc" IS NULL """);
            entity.HasIndex(row => row.RetiredAtUtc).HasFilter(""" "RetiredAtUtc" IS NOT NULL """);
            entity.HasIndex(row => new { row.NextSlotUtc, row.TenantId, row.SensorId })
                .HasFilter(""" "Enabled" AND "RetiredAtUtc" IS NULL """);
            entity.HasIndex(row => row.ManualRequestedAtUtc).HasFilter(""" "ManualRequestedAtUtc" IS NOT NULL """);
        });

        modelBuilder.Entity<SensorTargetPolicyRecord>(entity =>
        {
            entity.ToTable("SensorTargetPolicies", table => table.HasCheckConstraint("CK_SensorTargetPolicies_Source", ExactSource));
            entity.HasKey(row => new { row.TenantId, row.PolicyId });
            entity.Property(row => row.Revision).IsConcurrencyToken();
            entity.Property(row => row.Host).HasMaxLength(253);
            entity.Property(row => row.ApprovalJson).HasColumnType("jsonb");
            entity.HasIndex(row => new { row.TenantId, row.SourceKind, row.AgentId, row.Protocol, row.Host, row.Port })
                .IsUnique().AreNullsDistinct(false);
        });

        modelBuilder.Entity<SensorPollRecord>(entity =>
        {
            entity.ToTable("SensorPolls", table =>
            {
                table.HasCheckConstraint("CK_SensorPolls_Source", ExactSource);
                table.HasCheckConstraint("CK_SensorPolls_Deadline", """ "DeadlineUtc" > "AdmittedAtUtc" """);
                table.HasCheckConstraint("CK_SensorPolls_Result", """
                    ("CompletedAtUtc" IS NULL AND "ObservedAtUtc" IS NULL AND "Outcome" IS NULL AND "ResultJson" IS NULL) OR
                    ("CompletedAtUtc" IS NOT NULL AND "ObservedAtUtc" IS NOT NULL AND "Outcome" IS NOT NULL AND "ResultJson" IS NOT NULL)
                    """);
            });
            entity.HasKey(row => new { row.TenantId, row.SensorId, row.PollId });
            entity.Property(row => row.Ordinal).UseIdentityAlwaysColumn();
            entity.Property(row => row.ResultJson).HasColumnType("jsonb");
            entity.Property(row => row.TargetLabel).HasMaxLength(288);
            entity.HasIndex(row => new { row.TenantId, row.SensorId, row.Trigger, row.SlotUtc }).IsUnique();
            entity.HasIndex(row => new { row.TenantId, row.SensorId }).IsUnique().HasFilter(""" "CompletedAtUtc" IS NULL """);
            entity.HasIndex(row => new { row.TenantId, row.SensorId, row.Ordinal }).HasFilter(""" "CompletedAtUtc" IS NOT NULL """);
            entity.HasIndex(row => new { row.TenantId, row.SensorId, row.SlotUtc }).HasFilter(""" "CompletedAtUtc" IS NOT NULL """);
            entity.HasIndex(row => row.CompletedAtUtc).HasFilter(""" "CompletedAtUtc" IS NOT NULL """);
            entity.HasIndex(row => row.DeadlineUtc).HasFilter(""" "CompletedAtUtc" IS NULL """);
            entity.HasIndex(row => new { row.TenantId, row.AgentId, row.AdmittedAtUtc })
                .HasFilter(""" "CompletedAtUtc" IS NULL AND "SourceKind" = 2 """);
            entity.HasOne<SensorDefinitionRecord>().WithMany().HasForeignKey(row => new { row.TenantId, row.SensorId })
                .OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<SensorLatestRecord>(entity =>
        {
            entity.ToTable("SensorLatest");
            entity.HasKey(row => new { row.TenantId, row.SensorId });
            entity.Property(row => row.ResultJson).HasColumnType("jsonb");
            entity.HasOne<SensorDefinitionRecord>().WithOne().HasForeignKey<SensorLatestRecord>(row => new { row.TenantId, row.SensorId })
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<SensorScheduleGapRecord>(entity =>
        {
            entity.ToTable("SensorScheduleGaps", table => table.HasCheckConstraint("CK_SensorScheduleGaps_Interval",
                """ "IntervalSeconds" > 0 AND "FirstSlotUtc" <= "LastSlotUtc" """));
            entity.HasKey(row => row.GapId);
            entity.HasIndex(row => new { row.TenantId, row.SensorId, row.LastSlotUtc });
            entity.HasIndex(row => row.LastSlotUtc);
        });

        modelBuilder.Entity<SensorClientCapabilityRecord>(entity =>
        {
            entity.ToTable("SensorClientCapabilities");
            entity.HasKey(row => new { row.TenantId, row.AgentId });
            entity.Property(row => row.ClientVersion).HasMaxLength(64);
            entity.HasIndex(row => row.AdvertisedAtUtc);
        });

        modelBuilder.Entity<SensorClientTestRecord>(entity =>
        {
            entity.ToTable("SensorClientTests");
            entity.HasKey(row => row.TestId);
            entity.HasIndex(row => new { row.TenantId, row.AgentId }).IsUnique();
            entity.HasIndex(row => row.ExpiresAtUtc);
            entity.Property(row => row.ResultJson).HasColumnType("jsonb");
        });

        modelBuilder.Entity<SensorAuditRecord>(entity =>
        {
            entity.ToTable("SensorAudits");
            entity.HasKey(row => row.AuditId);
            entity.Property(row => row.Operation).HasMaxLength(48);
            entity.Property(row => row.PrincipalId).HasMaxLength(256);
            entity.HasIndex(row => new { row.TenantId, row.ResourceId, row.OccurredAtUtc });
            entity.HasIndex(row => new { row.TenantId, row.OccurredAtUtc });
            entity.HasIndex(row => row.OccurredAtUtc);
        });
    }
}
