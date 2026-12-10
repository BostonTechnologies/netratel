using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace NetRatel.Infrastructure.Identity.Migrations
{
    /// <inheritdoc />
    public partial class AddAssignmentScopeModes : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "FollowRoleApprovedBy",
                table: "PrincipalRoleAssignments",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<long>(
                name: "Revision",
                table: "PrincipalRoleAssignments",
                type: "bigint",
                nullable: false,
                defaultValue: 1L);

            migrationBuilder.AddColumn<string>(
                name: "FollowRoleApprovedBy",
                table: "AccessGroupRoleAssignments",
                type: "text",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "FollowRoleApprovedBy",
                table: "PrincipalRoleAssignments");

            migrationBuilder.DropColumn(
                name: "Revision",
                table: "PrincipalRoleAssignments");

            migrationBuilder.DropColumn(
                name: "FollowRoleApprovedBy",
                table: "AccessGroupRoleAssignments");
        }
    }
}
