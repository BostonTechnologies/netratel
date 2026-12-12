using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace NetRatel.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddManagedRemoteAccess : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "ManagedAccessPolicyJson",
                table: "Tenants",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<long>(
                name: "V3WindowsMappingRevision",
                table: "RemoteSupportSessions",
                type: "bigint",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "V3WindowsProfileId",
                table: "RemoteSupportSessions",
                type: "uuid",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "ManagedAccessPolicyJson",
                table: "Tenants");

            migrationBuilder.DropColumn(
                name: "V3WindowsMappingRevision",
                table: "RemoteSupportSessions");

            migrationBuilder.DropColumn(
                name: "V3WindowsProfileId",
                table: "RemoteSupportSessions");
        }
    }
}
