using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace NetRatel.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddMcpRecurringJobAdmission : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "CommandCount",
                table: "McpJobTargetReservations",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.CreateTable(
                name: "McpRecurringOAuthAuthorities",
                columns: table => new
                {
                    IdentityKey = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    IssuedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    ExpiresAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    ClaimsJson = table.Column<string>(type: "character varying(65536)", maxLength: 65536, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_McpRecurringOAuthAuthorities", x => x.IdentityKey);
                });

            migrationBuilder.CreateTable(
                name: "McpScheduledJobReservations",
                columns: table => new
                {
                    ParentRunId = table.Column<long>(type: "bigint", nullable: false),
                    PolicyId = table.Column<Guid>(type: "uuid", nullable: false),
                    TargetCount = table.Column<int>(type: "integer", nullable: false),
                    CommandCount = table.Column<int>(type: "integer", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_McpScheduledJobReservations", x => new { x.ParentRunId, x.PolicyId });
                    table.ForeignKey(
                        name: "FK_McpScheduledJobReservations_JobRuns_ParentRunId",
                        column: x => x.ParentRunId,
                        principalTable: "JobRuns",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_McpScheduledJobReservations_McpOperatorPolicies_PolicyId",
                        column: x => x.PolicyId,
                        principalTable: "McpOperatorPolicies",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_McpRecurringOAuthAuthorities_ExpiresAtUtc",
                table: "McpRecurringOAuthAuthorities",
                column: "ExpiresAtUtc");

            migrationBuilder.CreateIndex(
                name: "IX_McpScheduledJobReservations_PolicyId",
                table: "McpScheduledJobReservations",
                column: "PolicyId");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "McpRecurringOAuthAuthorities");

            migrationBuilder.DropTable(
                name: "McpScheduledJobReservations");

            migrationBuilder.DropColumn(
                name: "CommandCount",
                table: "McpJobTargetReservations");
        }
    }
}
