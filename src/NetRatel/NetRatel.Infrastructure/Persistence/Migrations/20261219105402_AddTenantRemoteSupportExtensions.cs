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
                name: "RemoteSupportExtensions_AttendedPaste",
                table: "Tenants",
                type: "boolean",
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "RemoteSupportExtensions_AttendedVoice",
                table: "Tenants",
                type: "boolean",
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "RemoteSupportExtensions_ManagedDesktopPaste",
                table: "Tenants",
                type: "boolean",
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "RemoteSupportExtensions_WindowsMicrophone",
                table: "Tenants",
                type: "boolean",
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "RemoteSupportExtensions_WindowsPaste",
                table: "Tenants",
                type: "boolean",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "RemoteSupportExtensions_AttendedPaste",
                table: "Tenants");

            migrationBuilder.DropColumn(
                name: "RemoteSupportExtensions_AttendedVoice",
                table: "Tenants");

            migrationBuilder.DropColumn(
                name: "RemoteSupportExtensions_ManagedDesktopPaste",
                table: "Tenants");

            migrationBuilder.DropColumn(
                name: "RemoteSupportExtensions_WindowsMicrophone",
                table: "Tenants");

            migrationBuilder.DropColumn(
                name: "RemoteSupportExtensions_WindowsPaste",
                table: "Tenants");
        }
    }
}
