using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace NetRatel.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddRemoteSupportSessionLimits : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "RemoteSupportConsentTimeoutSeconds",
                table: "Tenants",
                type: "integer",
                nullable: false,
                defaultValue: 120);

            migrationBuilder.AddColumn<int>(
                name: "RemoteSupportMaximumSessionMinutes",
                table: "Tenants",
                type: "integer",
                nullable: false,
                defaultValue: 30);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "RemoteSupportConsentTimeoutSeconds",
                table: "Tenants");

            migrationBuilder.DropColumn(
                name: "RemoteSupportMaximumSessionMinutes",
                table: "Tenants");
        }
    }
}
