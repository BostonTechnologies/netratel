using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace NetRatel.Infrastructure.Identity.Migrations
{
    /// <inheritdoc />
    public partial class AddScopedRolesAndAccessGroups : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_AccessRoles_Name",
                table: "AccessRoles");

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "ArchivedAtUtc",
                table: "AccessRoles",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "TenantId",
                table: "AccessRoles",
                type: "integer",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "AccessGroups",
                columns: table => new
                {
                    Id = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    Name = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    TenantId = table.Column<int>(type: "integer", nullable: false),
                    Revision = table.Column<long>(type: "bigint", nullable: false, defaultValue: 1L)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_AccessGroups", x => x.Id);
                    table.CheckConstraint("CK_AccessGroups_TenantId", "\"TenantId\" > 0");
                });

            migrationBuilder.CreateTable(
                name: "AccessGroupMemberships",
                columns: table => new
                {
                    GroupId = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    PrincipalId = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_AccessGroupMemberships", x => new { x.GroupId, x.PrincipalId });
                    table.ForeignKey(
                        name: "FK_AccessGroupMemberships_AccessGroups_GroupId",
                        column: x => x.GroupId,
                        principalTable: "AccessGroups",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_AccessGroupMemberships_ApplicationPrincipals_PrincipalId",
                        column: x => x.PrincipalId,
                        principalTable: "ApplicationPrincipals",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "AccessGroupRoleAssignments",
                columns: table => new
                {
                    GroupId = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    RoleId = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_AccessGroupRoleAssignments", x => new { x.GroupId, x.RoleId });
                    table.ForeignKey(
                        name: "FK_AccessGroupRoleAssignments_AccessGroups_GroupId",
                        column: x => x.GroupId,
                        principalTable: "AccessGroups",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_AccessGroupRoleAssignments_AccessRoles_RoleId",
                        column: x => x.RoleId,
                        principalTable: "AccessRoles",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_AccessRoles_Name",
                table: "AccessRoles",
                column: "Name",
                unique: true,
                filter: "\"TenantId\" IS NULL");

            migrationBuilder.CreateIndex(
                name: "IX_AccessRoles_TenantId_Name",
                table: "AccessRoles",
                columns: new[] { "TenantId", "Name" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_AccessGroupMemberships_PrincipalId",
                table: "AccessGroupMemberships",
                column: "PrincipalId");

            migrationBuilder.CreateIndex(
                name: "IX_AccessGroupRoleAssignments_RoleId",
                table: "AccessGroupRoleAssignments",
                column: "RoleId");

            migrationBuilder.CreateIndex(
                name: "IX_AccessGroups_TenantId_Name",
                table: "AccessGroups",
                columns: new[] { "TenantId", "Name" },
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                DO $migration$
                BEGIN
                    IF EXISTS (SELECT 1 FROM "AccessRoles" WHERE "TenantId" IS NOT NULL OR "ArchivedAtUtc" IS NOT NULL)
                        OR EXISTS (SELECT 1 FROM "AccessGroups") THEN
                        RAISE EXCEPTION 'The previous schema cannot preserve scoped roles, archived grants or access groups. Restore a pre-upgrade backup to roll back.';
                    END IF;
                END
                $migration$;
                """);

            migrationBuilder.DropTable(
                name: "AccessGroupMemberships");

            migrationBuilder.DropTable(
                name: "AccessGroupRoleAssignments");

            migrationBuilder.DropTable(
                name: "AccessGroups");

            migrationBuilder.DropIndex(
                name: "IX_AccessRoles_Name",
                table: "AccessRoles");

            migrationBuilder.DropIndex(
                name: "IX_AccessRoles_TenantId_Name",
                table: "AccessRoles");

            migrationBuilder.DropColumn(
                name: "ArchivedAtUtc",
                table: "AccessRoles");

            migrationBuilder.DropColumn(
                name: "TenantId",
                table: "AccessRoles");

            migrationBuilder.CreateIndex(
                name: "IX_AccessRoles_Name",
                table: "AccessRoles",
                column: "Name",
                unique: true);
        }
    }
}
