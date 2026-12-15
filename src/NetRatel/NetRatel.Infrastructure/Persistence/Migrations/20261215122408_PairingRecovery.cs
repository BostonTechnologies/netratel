using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace NetRatel.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class PairingRecovery : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "OwnerId",
                table: "PairingConnectAttempts",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "ProtectedResponse",
                table: "PairingConnectAttempts",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "Rejected",
                table: "PairingConnectAttempts",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<string>(
                name: "Outcome",
                table: "PairingCleanup",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "OwnerId",
                table: "PairingCleanup",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<long>(
                name: "PairGeneration",
                table: "PairingCleanup",
                type: "bigint",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "Reason",
                table: "PairingCleanup",
                type: "text",
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_PairingConnectAttempts_OwnerId_ExpiresAtUtc",
                table: "PairingConnectAttempts",
                columns: new[] { "OwnerId", "ExpiresAtUtc" });

            migrationBuilder.CreateIndex(
                name: "IX_PairingConnectAttempts_PairId",
                table: "PairingConnectAttempts",
                column: "PairId");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_PairingConnectAttempts_OwnerId_ExpiresAtUtc",
                table: "PairingConnectAttempts");

            migrationBuilder.DropIndex(
                name: "IX_PairingConnectAttempts_PairId",
                table: "PairingConnectAttempts");

            migrationBuilder.DropColumn(
                name: "OwnerId",
                table: "PairingConnectAttempts");

            migrationBuilder.DropColumn(
                name: "ProtectedResponse",
                table: "PairingConnectAttempts");

            migrationBuilder.DropColumn(
                name: "Rejected",
                table: "PairingConnectAttempts");

            migrationBuilder.DropColumn(
                name: "Outcome",
                table: "PairingCleanup");

            migrationBuilder.DropColumn(
                name: "OwnerId",
                table: "PairingCleanup");

            migrationBuilder.DropColumn(
                name: "PairGeneration",
                table: "PairingCleanup");

            migrationBuilder.DropColumn(
                name: "Reason",
                table: "PairingCleanup");
        }
    }
}
