using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace NetRatel.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddRatelDeskReadinessReconciliation : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "LastReadinessCode",
                table: "RatelDeskConnectors",
                type: "character varying(96)",
                maxLength: 96,
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "LastReadinessSuccessAtUtc",
                table: "RatelDeskConnectors",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "NextReadinessCheckAtUtc",
                table: "RatelDeskConnectors",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "ReadinessFailures",
                table: "RatelDeskConnectors",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.CreateIndex(
                name: "IX_RatelDeskConnectors_NextReadinessCheckAtUtc_TenantId_Id",
                table: "RatelDeskConnectors",
                columns: new[] { "NextReadinessCheckAtUtc", "TenantId", "Id" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_RatelDeskConnectors_NextReadinessCheckAtUtc_TenantId_Id",
                table: "RatelDeskConnectors");

            migrationBuilder.DropColumn(
                name: "LastReadinessCode",
                table: "RatelDeskConnectors");

            migrationBuilder.DropColumn(
                name: "LastReadinessSuccessAtUtc",
                table: "RatelDeskConnectors");

            migrationBuilder.DropColumn(
                name: "NextReadinessCheckAtUtc",
                table: "RatelDeskConnectors");

            migrationBuilder.DropColumn(
                name: "ReadinessFailures",
                table: "RatelDeskConnectors");
        }
    }
}
