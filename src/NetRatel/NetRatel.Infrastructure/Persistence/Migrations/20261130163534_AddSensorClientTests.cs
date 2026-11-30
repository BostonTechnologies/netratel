using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace NetRatel.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddSensorClientTests : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "SensorClientTests",
                columns: table => new
                {
                    TestId = table.Column<Guid>(type: "uuid", nullable: false),
                    TenantId = table.Column<int>(type: "integer", nullable: false),
                    AgentId = table.Column<Guid>(type: "uuid", nullable: false),
                    Kind = table.Column<int>(type: "integer", nullable: false),
                    ProtectedInput = table.Column<string>(type: "text", nullable: false),
                    ExpiresAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    LeaseId = table.Column<Guid>(type: "uuid", nullable: true),
                    ConnectionId = table.Column<Guid>(type: "uuid", nullable: true),
                    ConnectionEpoch = table.Column<long>(type: "bigint", nullable: true),
                    PolicyId = table.Column<Guid>(type: "uuid", nullable: true),
                    PolicyRevision = table.Column<long>(type: "bigint", nullable: true),
                    ResultJson = table.Column<string>(type: "jsonb", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_SensorClientTests", x => x.TestId);
                });

            migrationBuilder.CreateIndex(
                name: "IX_SensorClientTests_ExpiresAtUtc",
                table: "SensorClientTests",
                column: "ExpiresAtUtc");

            migrationBuilder.CreateIndex(
                name: "IX_SensorClientTests_TenantId_AgentId",
                table: "SensorClientTests",
                columns: new[] { "TenantId", "AgentId" },
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "SensorClientTests");
        }
    }
}
