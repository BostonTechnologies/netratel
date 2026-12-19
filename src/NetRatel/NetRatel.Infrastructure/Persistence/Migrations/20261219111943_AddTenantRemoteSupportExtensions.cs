using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace NetRatel.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddTenantRemoteSupportExtensions : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<bool>(
                name: "RemoteSupportAttendedPaste",
                table: "Tenants",
                type: "boolean",
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "RemoteSupportAttendedVoice",
                table: "Tenants",
                type: "boolean",
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "RemoteSupportManagedDesktopPaste",
                table: "Tenants",
                type: "boolean",
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "RemoteSupportWindowsMicrophone",
                table: "Tenants",
                type: "boolean",
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "RemoteSupportWindowsPaste",
                table: "Tenants",
                type: "boolean",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "RemoteSupportAttendedPaste",
                table: "Tenants");

            migrationBuilder.DropColumn(
                name: "RemoteSupportAttendedVoice",
                table: "Tenants");

            migrationBuilder.DropColumn(
                name: "RemoteSupportManagedDesktopPaste",
                table: "Tenants");

            migrationBuilder.DropColumn(
                name: "RemoteSupportWindowsMicrophone",
                table: "Tenants");

            migrationBuilder.DropColumn(
                name: "RemoteSupportWindowsPaste",
                table: "Tenants");
        }
    }
}
