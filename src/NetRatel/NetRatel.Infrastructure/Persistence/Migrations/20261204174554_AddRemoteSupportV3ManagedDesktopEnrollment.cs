using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace NetRatel.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddRemoteSupportV3ManagedDesktopEnrollment : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<Guid>(
                name: "V3ManagedDesktopEnrollmentId",
                table: "RemoteSupportSessions",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "ManagedDesktopEnrollmentJson",
                table: "Agents",
                type: "character varying(1024)",
                maxLength: 1024,
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "V3ManagedDesktopEnrollmentId",
                table: "RemoteSupportSessions");

            migrationBuilder.DropColumn(
                name: "ManagedDesktopEnrollmentJson",
                table: "Agents");
        }
    }
}
