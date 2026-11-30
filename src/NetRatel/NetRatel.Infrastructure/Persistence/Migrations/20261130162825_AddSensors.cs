using System;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

#nullable disable

namespace NetRatel.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddSensors : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "SensorAudits",
                columns: table => new
                {
                    AuditId = table.Column<Guid>(type: "uuid", nullable: false),
                    TenantId = table.Column<int>(type: "integer", nullable: false),
                    ResourceId = table.Column<Guid>(type: "uuid", nullable: false),
                    Revision = table.Column<long>(type: "bigint", nullable: false),
                    Operation = table.Column<string>(type: "character varying(48)", maxLength: 48, nullable: false),
                    PrincipalId = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false),
                    OccurredAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    Enabled = table.Column<bool>(type: "boolean", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_SensorAudits", x => x.AuditId);
                });

            migrationBuilder.CreateTable(
                name: "SensorClientCapabilities",
                columns: table => new
                {
                    TenantId = table.Column<int>(type: "integer", nullable: false),
                    AgentId = table.Column<Guid>(type: "uuid", nullable: false),
                    ConnectionEpoch = table.Column<long>(type: "bigint", nullable: false),
                    ConnectionId = table.Column<Guid>(type: "uuid", nullable: false),
                    SupportedKinds = table.Column<long>(type: "bigint", nullable: false),
                    ClientVersion = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    AdvertisedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_SensorClientCapabilities", x => new { x.TenantId, x.AgentId });
                });

            migrationBuilder.CreateTable(
                name: "Sensors",
                columns: table => new
                {
                    TenantId = table.Column<int>(type: "integer", nullable: false),
                    SensorId = table.Column<Guid>(type: "uuid", nullable: false),
                    Revision = table.Column<long>(type: "bigint", nullable: false),
                    SchemaVersion = table.Column<int>(type: "integer", nullable: false),
                    Kind = table.Column<int>(type: "integer", nullable: false),
                    SourceKind = table.Column<int>(type: "integer", nullable: false),
                    AgentId = table.Column<Guid>(type: "uuid", nullable: true),
                    Name = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    TargetLabel = table.Column<string>(type: "character varying(288)", maxLength: 288, nullable: false),
                    Tags = table.Column<string[]>(type: "text[]", nullable: false),
                    Enabled = table.Column<bool>(type: "boolean", nullable: false),
                    SettingsJson = table.Column<string>(type: "jsonb", nullable: false),
                    PrincipalId = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false),
                    IntegrationCredentialId = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                    DelegatedPolicyJson = table.Column<string>(type: "jsonb", nullable: true),
                    CreatedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    UpdatedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    RetiredAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    NextSlotUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    ManualRequestedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    LastManualAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_Sensors", x => new { x.TenantId, x.SensorId });
                    table.CheckConstraint("CK_Sensors_Retirement", " \"RetiredAtUtc\" IS NULL OR NOT \"Enabled\" ");
                    table.CheckConstraint("CK_Sensors_Revision", " \"Revision\" > 0 AND \"SchemaVersion\" > 0 ");
                    table.CheckConstraint("CK_Sensors_Source", "(\"SourceKind\" = 1 AND \"AgentId\" IS NULL) OR\n(\"SourceKind\" = 2 AND \"AgentId\" IS NOT NULL AND \"AgentId\" <> '00000000-0000-0000-0000-000000000000')");
                });

            migrationBuilder.CreateTable(
                name: "SensorScheduleGaps",
                columns: table => new
                {
                    GapId = table.Column<Guid>(type: "uuid", nullable: false),
                    TenantId = table.Column<int>(type: "integer", nullable: false),
                    SensorId = table.Column<Guid>(type: "uuid", nullable: false),
                    Revision = table.Column<long>(type: "bigint", nullable: false),
                    FirstSlotUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    LastSlotUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    IntervalSeconds = table.Column<int>(type: "integer", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_SensorScheduleGaps", x => x.GapId);
                    table.CheckConstraint("CK_SensorScheduleGaps_Interval", " \"IntervalSeconds\" > 0 AND \"FirstSlotUtc\" <= \"LastSlotUtc\" ");
                });

            migrationBuilder.CreateTable(
                name: "SensorTargetPolicies",
                columns: table => new
                {
                    TenantId = table.Column<int>(type: "integer", nullable: false),
                    PolicyId = table.Column<Guid>(type: "uuid", nullable: false),
                    Revision = table.Column<long>(type: "bigint", nullable: false),
                    SourceKind = table.Column<int>(type: "integer", nullable: false),
                    AgentId = table.Column<Guid>(type: "uuid", nullable: true),
                    Protocol = table.Column<int>(type: "integer", nullable: false),
                    Host = table.Column<string>(type: "character varying(253)", maxLength: 253, nullable: false),
                    Port = table.Column<int>(type: "integer", nullable: false),
                    ApprovalJson = table.Column<string>(type: "jsonb", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_SensorTargetPolicies", x => new { x.TenantId, x.PolicyId });
                    table.CheckConstraint("CK_SensorTargetPolicies_Source", "(\"SourceKind\" = 1 AND \"AgentId\" IS NULL) OR\n(\"SourceKind\" = 2 AND \"AgentId\" IS NOT NULL AND \"AgentId\" <> '00000000-0000-0000-0000-000000000000')");
                });

            migrationBuilder.CreateTable(
                name: "SensorLatest",
                columns: table => new
                {
                    TenantId = table.Column<int>(type: "integer", nullable: false),
                    SensorId = table.Column<Guid>(type: "uuid", nullable: false),
                    PollId = table.Column<Guid>(type: "uuid", nullable: false),
                    DefinitionRevision = table.Column<long>(type: "bigint", nullable: false),
                    ReceivedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    FreshUntilUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    Outcome = table.Column<int>(type: "integer", nullable: false),
                    LastKnownOutcome = table.Column<int>(type: "integer", nullable: true),
                    LastKnownAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    ResultJson = table.Column<string>(type: "jsonb", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_SensorLatest", x => new { x.TenantId, x.SensorId });
                    table.ForeignKey(
                        name: "FK_SensorLatest_Sensors_TenantId_SensorId",
                        columns: x => new { x.TenantId, x.SensorId },
                        principalTable: "Sensors",
                        principalColumns: new[] { "TenantId", "SensorId" },
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "SensorPolls",
                columns: table => new
                {
                    TenantId = table.Column<int>(type: "integer", nullable: false),
                    SensorId = table.Column<Guid>(type: "uuid", nullable: false),
                    PollId = table.Column<Guid>(type: "uuid", nullable: false),
                    Ordinal = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityAlwaysColumn),
                    DefinitionRevision = table.Column<long>(type: "bigint", nullable: false),
                    SourceKind = table.Column<int>(type: "integer", nullable: false),
                    AgentId = table.Column<Guid>(type: "uuid", nullable: true),
                    Trigger = table.Column<int>(type: "integer", nullable: false),
                    TargetLabel = table.Column<string>(type: "character varying(288)", maxLength: 288, nullable: false),
                    SlotUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    AdmittedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    DeadlineUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    LeaseId = table.Column<Guid>(type: "uuid", nullable: false),
                    ClientConnectionEpoch = table.Column<long>(type: "bigint", nullable: true),
                    ClientConnectionId = table.Column<Guid>(type: "uuid", nullable: true),
                    ClientPolicyId = table.Column<Guid>(type: "uuid", nullable: true),
                    ClientPolicyRevision = table.Column<long>(type: "bigint", nullable: true),
                    CompletedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    ObservedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    Outcome = table.Column<int>(type: "integer", nullable: true),
                    TotalMilliseconds = table.Column<double>(type: "double precision", nullable: true),
                    ResultJson = table.Column<string>(type: "jsonb", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_SensorPolls", x => new { x.TenantId, x.SensorId, x.PollId });
                    table.CheckConstraint("CK_SensorPolls_Deadline", " \"DeadlineUtc\" > \"AdmittedAtUtc\" ");
                    table.CheckConstraint("CK_SensorPolls_Result", "(\"CompletedAtUtc\" IS NULL AND \"ObservedAtUtc\" IS NULL AND \"Outcome\" IS NULL AND \"ResultJson\" IS NULL) OR\n(\"CompletedAtUtc\" IS NOT NULL AND \"ObservedAtUtc\" IS NOT NULL AND \"Outcome\" IS NOT NULL AND \"ResultJson\" IS NOT NULL)");
                    table.CheckConstraint("CK_SensorPolls_Source", "(\"SourceKind\" = 1 AND \"AgentId\" IS NULL) OR\n(\"SourceKind\" = 2 AND \"AgentId\" IS NOT NULL AND \"AgentId\" <> '00000000-0000-0000-0000-000000000000')");
                    table.ForeignKey(
                        name: "FK_SensorPolls_Sensors_TenantId_SensorId",
                        columns: x => new { x.TenantId, x.SensorId },
                        principalTable: "Sensors",
                        principalColumns: new[] { "TenantId", "SensorId" },
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_SensorAudits_OccurredAtUtc",
                table: "SensorAudits",
                column: "OccurredAtUtc");

            migrationBuilder.CreateIndex(
                name: "IX_SensorAudits_TenantId_OccurredAtUtc",
                table: "SensorAudits",
                columns: new[] { "TenantId", "OccurredAtUtc" });

            migrationBuilder.CreateIndex(
                name: "IX_SensorAudits_TenantId_ResourceId_OccurredAtUtc",
                table: "SensorAudits",
                columns: new[] { "TenantId", "ResourceId", "OccurredAtUtc" });

            migrationBuilder.CreateIndex(
                name: "IX_SensorClientCapabilities_AdvertisedAtUtc",
                table: "SensorClientCapabilities",
                column: "AdvertisedAtUtc");

            migrationBuilder.CreateIndex(
                name: "IX_SensorPolls_CompletedAtUtc",
                table: "SensorPolls",
                column: "CompletedAtUtc",
                filter: " \"CompletedAtUtc\" IS NOT NULL ");

            migrationBuilder.CreateIndex(
                name: "IX_SensorPolls_DeadlineUtc",
                table: "SensorPolls",
                column: "DeadlineUtc",
                filter: " \"CompletedAtUtc\" IS NULL ");

            migrationBuilder.CreateIndex(
                name: "IX_SensorPolls_TenantId_AgentId_AdmittedAtUtc",
                table: "SensorPolls",
                columns: new[] { "TenantId", "AgentId", "AdmittedAtUtc" },
                filter: " \"CompletedAtUtc\" IS NULL AND \"SourceKind\" = 2 ");

            migrationBuilder.CreateIndex(
                name: "IX_SensorPolls_TenantId_SensorId",
                table: "SensorPolls",
                columns: new[] { "TenantId", "SensorId" },
                unique: true,
                filter: " \"CompletedAtUtc\" IS NULL ");

            migrationBuilder.CreateIndex(
                name: "IX_SensorPolls_TenantId_SensorId_Ordinal",
                table: "SensorPolls",
                columns: new[] { "TenantId", "SensorId", "Ordinal" },
                filter: " \"CompletedAtUtc\" IS NOT NULL ");

            migrationBuilder.CreateIndex(
                name: "IX_SensorPolls_TenantId_SensorId_SlotUtc",
                table: "SensorPolls",
                columns: new[] { "TenantId", "SensorId", "SlotUtc" },
                filter: " \"CompletedAtUtc\" IS NOT NULL ");

            migrationBuilder.CreateIndex(
                name: "IX_SensorPolls_TenantId_SensorId_Trigger_SlotUtc",
                table: "SensorPolls",
                columns: new[] { "TenantId", "SensorId", "Trigger", "SlotUtc" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_Sensors_ManualRequestedAtUtc",
                table: "Sensors",
                column: "ManualRequestedAtUtc",
                filter: " \"ManualRequestedAtUtc\" IS NOT NULL ");

            migrationBuilder.CreateIndex(
                name: "IX_Sensors_NextSlotUtc_TenantId_SensorId",
                table: "Sensors",
                columns: new[] { "NextSlotUtc", "TenantId", "SensorId" },
                filter: " \"Enabled\" AND \"RetiredAtUtc\" IS NULL ");

            migrationBuilder.CreateIndex(
                name: "IX_Sensors_RetiredAtUtc",
                table: "Sensors",
                column: "RetiredAtUtc",
                filter: " \"RetiredAtUtc\" IS NOT NULL ");

            migrationBuilder.CreateIndex(
                name: "IX_Sensors_TenantId_Name_SensorId",
                table: "Sensors",
                columns: new[] { "TenantId", "Name", "SensorId" },
                filter: " \"RetiredAtUtc\" IS NULL ");

            migrationBuilder.CreateIndex(
                name: "IX_SensorScheduleGaps_LastSlotUtc",
                table: "SensorScheduleGaps",
                column: "LastSlotUtc");

            migrationBuilder.CreateIndex(
                name: "IX_SensorScheduleGaps_TenantId_SensorId_LastSlotUtc",
                table: "SensorScheduleGaps",
                columns: new[] { "TenantId", "SensorId", "LastSlotUtc" });

            migrationBuilder.CreateIndex(
                name: "IX_SensorTargetPolicies_TenantId_SourceKind_AgentId_Protocol_H~",
                table: "SensorTargetPolicies",
                columns: new[] { "TenantId", "SourceKind", "AgentId", "Protocol", "Host", "Port" },
                unique: true)
                .Annotation("Npgsql:NullsDistinct", false);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "SensorAudits");

            migrationBuilder.DropTable(
                name: "SensorClientCapabilities");

            migrationBuilder.DropTable(
                name: "SensorLatest");

            migrationBuilder.DropTable(
                name: "SensorPolls");

            migrationBuilder.DropTable(
                name: "SensorScheduleGaps");

            migrationBuilder.DropTable(
                name: "SensorTargetPolicies");

            migrationBuilder.DropTable(
                name: "Sensors");
        }
    }
}
