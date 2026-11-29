using System;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

#nullable disable

namespace NetRatel.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddIncidentDeliveryRecovery : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "LastAttemptAtUtc",
                table: "FlowActions",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "IncidentDeliveryResolutions",
                columns: table => new
                {
                    Id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    TenantId = table.Column<int>(type: "integer", nullable: false),
                    RunId = table.Column<Guid>(type: "uuid", nullable: false),
                    NodeId = table.Column<Guid>(type: "uuid", nullable: false),
                    OccurrenceId = table.Column<Guid>(type: "uuid", nullable: false),
                    OperationId = table.Column<Guid>(type: "uuid", nullable: false),
                    Decision = table.Column<int>(type: "integer", nullable: false),
                    Resolution = table.Column<int>(type: "integer", nullable: false),
                    Actor = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false),
                    IntegrationCredentialId = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: true),
                    Reason = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false),
                    PreviewToken = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    RequestedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    FinishedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    ConnectorId = table.Column<Guid>(type: "uuid", nullable: true),
                    ConnectorRevision = table.Column<long>(type: "bigint", nullable: true),
                    PeerJson = table.Column<string>(type: "jsonb", nullable: true),
                    PreparationJson = table.Column<string>(type: "jsonb", nullable: true),
                    ActionJson = table.Column<string>(type: "jsonb", nullable: true),
                    ReceiptJson = table.Column<string>(type: "jsonb", nullable: true),
                    Code = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    PreviousAttempts = table.Column<int>(type: "integer", nullable: false),
                    PostAttempts = table.Column<int>(type: "integer", nullable: false),
                    LastAttemptUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    MayHaveCommitted = table.Column<bool>(type: "boolean", nullable: false),
                    LeaseToken = table.Column<Guid>(type: "uuid", nullable: true),
                    PostLeaseToken = table.Column<Guid>(type: "uuid", nullable: true),
                    LeaseExpiresAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_IncidentDeliveryResolutions", x => x.Id);
                    table.ForeignKey(
                        name: "FK_IncidentDeliveryResolutions_FlowActions_TenantId_RunId_Node~",
                        columns: x => new { x.TenantId, x.RunId, x.NodeId },
                        principalTable: "FlowActions",
                        principalColumns: new[] { "TenantId", "RunId", "NodeId" },
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_FlowRuns_TenantId_OccurrenceId",
                table: "FlowRuns",
                columns: new[] { "TenantId", "OccurrenceId" });

            migrationBuilder.CreateIndex(
                name: "IX_FlowActions_TenantId_Status_RunId_NodeId",
                table: "FlowActions",
                columns: new[] { "TenantId", "Status", "RunId", "NodeId" },
                filter: " \"Status\" IN (3, 5, 6) AND COALESCE(\"DraftJson\" ->> 'kind', '0') = '0' ");

            migrationBuilder.CreateIndex(
                name: "IX_IncidentDeliveryResolutions_Resolution_LeaseExpiresAtUtc_Id",
                table: "IncidentDeliveryResolutions",
                columns: new[] { "Resolution", "LeaseExpiresAtUtc", "Id" },
                filter: " \"Resolution\" IN (1, 2) ");

            migrationBuilder.CreateIndex(
                name: "IX_IncidentDeliveryResolutions_TenantId_OccurrenceId_Resolution",
                table: "IncidentDeliveryResolutions",
                columns: new[] { "TenantId", "OccurrenceId", "Resolution" });

            migrationBuilder.CreateIndex(
                name: "IX_IncidentDeliveryResolutions_TenantId_RunId_NodeId",
                table: "IncidentDeliveryResolutions",
                columns: new[] { "TenantId", "RunId", "NodeId" },
                unique: true,
                filter: " \"Resolution\" IN (1, 2) ");

            migrationBuilder.CreateIndex(
                name: "IX_IncidentDeliveryResolutions_TenantId_RunId_NodeId_Id",
                table: "IncidentDeliveryResolutions",
                columns: new[] { "TenantId", "RunId", "NodeId", "Id" });

            migrationBuilder.CreateIndex(
                name: "IX_IncidentDeliveryResolutions_TenantId_RunId_NodeId_Operation~",
                table: "IncidentDeliveryResolutions",
                columns: new[] { "TenantId", "RunId", "NodeId", "OperationId" },
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "IncidentDeliveryResolutions");

            migrationBuilder.DropIndex(
                name: "IX_FlowRuns_TenantId_OccurrenceId",
                table: "FlowRuns");

            migrationBuilder.DropIndex(
                name: "IX_FlowActions_TenantId_Status_RunId_NodeId",
                table: "FlowActions");

            migrationBuilder.DropColumn(
                name: "LastAttemptAtUtc",
                table: "FlowActions");
        }
    }
}
