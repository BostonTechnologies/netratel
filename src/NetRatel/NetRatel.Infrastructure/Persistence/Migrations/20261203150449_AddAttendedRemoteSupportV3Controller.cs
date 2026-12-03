using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace NetRatel.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddAttendedRemoteSupportV3Controller : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "V3ControllerExpiresAtUtc",
                table: "RemoteSupportSessions",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "V3ControllerGranted",
                table: "RemoteSupportSessions",
                type: "boolean",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "V3ControllerId",
                table: "RemoteSupportSessions",
                type: "uuid",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "V3ControllerExpiresAtUtc",
                table: "RemoteSupportSessions");

            migrationBuilder.DropColumn(
                name: "V3ControllerGranted",
                table: "RemoteSupportSessions");

            migrationBuilder.DropColumn(
                name: "V3ControllerId",
                table: "RemoteSupportSessions");
        }
    }
}
