using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace NetRatel.Infrastructure.Identity.Migrations
{
    /// <inheritdoc />
    public partial class AddTenantMembershipAndRoleRevision : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<long>(
                name: "Revision",
                table: "AccessRoles",
                type: "bigint",
                nullable: false,
                defaultValue: 1L);

            migrationBuilder.CreateTable(
                name: "TenantMemberships",
                columns: table => new
                {
                    PrincipalId = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    TenantId = table.Column<int>(type: "integer", nullable: false),
                    CreatedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    CreatedByPrincipalId = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_TenantMemberships", x => new { x.PrincipalId, x.TenantId });
                    table.CheckConstraint("CK_TenantMemberships_TenantId", "\"TenantId\" > 0");
                    table.ForeignKey(
                        name: "FK_TenantMemberships_ApplicationPrincipals_PrincipalId",
                        column: x => x.PrincipalId,
                        principalTable: "ApplicationPrincipals",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_TenantMemberships_TenantId_PrincipalId",
                table: "TenantMemberships",
                columns: new[] { "TenantId", "PrincipalId" });

            migrationBuilder.Sql("""
                INSERT INTO "TenantMemberships" ("PrincipalId", "TenantId", "CreatedAtUtc")
                SELECT assignment."PrincipalId", assignment."TenantId", MIN(assignment."CreatedAtUtc")
                FROM "PrincipalRoleAssignments" AS assignment
                JOIN "ApplicationPrincipals" AS principal ON principal."Id" = assignment."PrincipalId"
                WHERE assignment."TenantId" > 0
                GROUP BY assignment."PrincipalId", assignment."TenantId"
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "TenantMemberships");

            migrationBuilder.DropColumn(
                name: "Revision",
                table: "AccessRoles");
        }
    }
}
