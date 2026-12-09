using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace NetRatel.Infrastructure.Identity.Migrations
{
    /// <inheritdoc />
    public partial class AddAccessResourceScopes : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "ResourceScopeJson",
                table: "PrincipalRoleAssignments",
                type: "text",
                nullable: false,
                defaultValue: "null");

            migrationBuilder.AddColumn<string>(
                name: "ResourceScopeJson",
                table: "AccessRoles",
                type: "text",
                nullable: false,
                defaultValue: "null");

            migrationBuilder.AddColumn<string>(
                name: "ResourceScopeJson",
                table: "AccessGroupRoleAssignments",
                type: "text",
                nullable: false,
                defaultValue: "null");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "ResourceScopeJson",
                table: "PrincipalRoleAssignments");

            migrationBuilder.DropColumn(
                name: "ResourceScopeJson",
                table: "AccessRoles");

            migrationBuilder.DropColumn(
                name: "ResourceScopeJson",
                table: "AccessGroupRoleAssignments");
        }
    }
}
