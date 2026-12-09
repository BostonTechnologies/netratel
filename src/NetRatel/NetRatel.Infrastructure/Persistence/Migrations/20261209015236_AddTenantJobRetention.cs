using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace NetRatel.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddTenantJobRetention : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "JobRetentionPolicies",
                columns: table => new
                {
                    TenantId = table.Column<int>(type: "integer", nullable: false),
                    Revision = table.Column<long>(type: "bigint", nullable: false),
                    Enabled = table.Column<bool>(type: "boolean", nullable: false),
                    OutputDays = table.Column<int>(type: "integer", nullable: true),
                    ObservationDays = table.Column<int>(type: "integer", nullable: true),
                    RunDetailDays = table.Column<int>(type: "integer", nullable: true),
                    UpdatedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    LastSuccessfulPurgeUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    LastAttemptUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    LastOutputLogs = table.Column<int>(type: "integer", nullable: false),
                    LastOutputPayloads = table.Column<int>(type: "integer", nullable: false),
                    LastObservations = table.Column<int>(type: "integer", nullable: false),
                    LastRunDetails = table.Column<int>(type: "integer", nullable: false),
                    LastError = table.Column<string>(type: "character varying(80)", maxLength: 80, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_JobRetentionPolicies", x => x.TenantId);
                    table.ForeignKey(
                        name: "FK_JobRetentionPolicies_Tenants_TenantId",
                        column: x => x.TenantId,
                        principalTable: "Tenants",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "JobRetentionPolicyAudits",
                columns: table => new
                {
                    TenantId = table.Column<int>(type: "integer", nullable: false),
                    Revision = table.Column<long>(type: "bigint", nullable: false),
                    Actor = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false),
                    Reason = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: false),
                    PolicyJson = table.Column<string>(type: "jsonb", nullable: false),
                    ChangedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_JobRetentionPolicyAudits", x => new { x.TenantId, x.Revision });
                });

            migrationBuilder.CreateIndex(
                name: "IX_JobTaskLogs_TenantId_TimestampUtc_Id",
                table: "JobTaskLogs",
                columns: new[] { "TenantId", "TimestampUtc", "Id" });

            migrationBuilder.CreateIndex(
                name: "IX_JobTaskActivities_TenantId_CompletedAtUtc_Id",
                table: "JobTaskActivities",
                columns: new[] { "TenantId", "CompletedAtUtc", "Id" });

            migrationBuilder.CreateIndex(
                name: "IX_JobShadowObservations_TenantId_RecordedAtUtc_Id",
                table: "JobShadowObservations",
                columns: new[] { "TenantId", "RecordedAtUtc", "Id" });

            migrationBuilder.CreateIndex(
                name: "IX_JobRuns_TenantId_CompletedAtUtc_Id",
                table: "JobRuns",
                columns: new[] { "TenantId", "CompletedAtUtc", "Id" });

            migrationBuilder.CreateIndex(
                name: "IX_JobRetentionPolicies_Enabled_TenantId",
                table: "JobRetentionPolicies",
                columns: new[] { "Enabled", "TenantId" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "JobRetentionPolicies");

            migrationBuilder.DropTable(
                name: "JobRetentionPolicyAudits");

            migrationBuilder.DropIndex(
                name: "IX_JobTaskLogs_TenantId_TimestampUtc_Id",
                table: "JobTaskLogs");

            migrationBuilder.DropIndex(
                name: "IX_JobTaskActivities_TenantId_CompletedAtUtc_Id",
                table: "JobTaskActivities");

            migrationBuilder.DropIndex(
                name: "IX_JobShadowObservations_TenantId_RecordedAtUtc_Id",
                table: "JobShadowObservations");

            migrationBuilder.DropIndex(
                name: "IX_JobRuns_TenantId_CompletedAtUtc_Id",
                table: "JobRuns");
        }
    }
}
