using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace NetRatel.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class QueueSoftwareInventory : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "Attempts",
                table: "SoftwareInventoryScans",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "AvailableAtUtc",
                table: "SoftwareInventoryScans",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "LeaseId",
                table: "SoftwareInventoryScans",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "QueuedAtUtc",
                table: "SoftwareInventoryScans",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<long>(
                name: "StagedBytes",
                table: "SoftwareInventoryScans",
                type: "bigint",
                nullable: false,
                defaultValue: 0L);

            // Ephemeral replica exchange. No user identifiers or raw telemetry history.
            migrationBuilder.Sql("""
                CREATE UNLOGGED TABLE "ClusterReplicaPulses" (
                    "Id" varchar(128) PRIMARY KEY,
                    "Observed" timestamptz NOT NULL DEFAULT statement_timestamp(),
                    "Sample" text NOT NULL CHECK (octet_length("Sample") <= 16384)
                )
                """);

            // Include in-flight uploads from the preceding version in admission budgets.
            migrationBuilder.Sql("""
                UPDATE "SoftwareInventoryScans" s SET "StagedBytes" = (
                  SELECT COALESCE(sum(octet_length(c."PackagesJson")),0)
                  FROM "SoftwareInventoryChunks" c WHERE c."TenantId"=s."TenantId" AND c."AgentId"=s."AgentId"
                  AND c."CollectionId"=s."CollectionId")
                WHERE "Status"='Collecting' AND "ReceivedChunks">0
                """);

            migrationBuilder.CreateIndex(
                name: "IX_SoftwareInventoryScans_Status_AvailableAtUtc_TenantId",
                table: "SoftwareInventoryScans",
                columns: new[] { "Status", "AvailableAtUtc", "TenantId" },
                filter: "\"Status\" IN ('Pending','Collecting','Queued','Finalizing')");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""DROP TABLE "ClusterReplicaPulses" """);
            migrationBuilder.DropIndex(
                name: "IX_SoftwareInventoryScans_Status_AvailableAtUtc_TenantId",
                table: "SoftwareInventoryScans");

            migrationBuilder.DropColumn(
                name: "Attempts",
                table: "SoftwareInventoryScans");

            migrationBuilder.DropColumn(
                name: "AvailableAtUtc",
                table: "SoftwareInventoryScans");

            migrationBuilder.DropColumn(
                name: "LeaseId",
                table: "SoftwareInventoryScans");

            migrationBuilder.DropColumn(
                name: "QueuedAtUtc",
                table: "SoftwareInventoryScans");

            migrationBuilder.DropColumn(
                name: "StagedBytes",
                table: "SoftwareInventoryScans");
        }
    }
}
