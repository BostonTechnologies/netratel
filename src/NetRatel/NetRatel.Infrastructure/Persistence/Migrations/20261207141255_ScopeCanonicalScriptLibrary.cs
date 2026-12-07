using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace NetRatel.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class ScopeCanonicalScriptLibrary : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "TenantId",
                table: "Scripts",
                type: "integer",
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_Scripts_TenantId_Id",
                table: "Scripts",
                columns: new[] { "TenantId", "Id" });

            migrationBuilder.AddForeignKey(
                name: "FK_Scripts_Tenants_TenantId",
                table: "Scripts",
                column: "TenantId",
                principalTable: "Tenants",
                principalColumn: "Id",
                onDelete: ReferentialAction.Restrict);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                DO $$ BEGIN
                    IF EXISTS (SELECT 1 FROM "Scripts" WHERE "TenantId" IS NOT NULL) THEN
                        RAISE EXCEPTION 'Tenant script sources require the scoped Script Library schema.';
                    END IF;
                END $$;
                """);
            migrationBuilder.DropForeignKey(
                name: "FK_Scripts_Tenants_TenantId",
                table: "Scripts");

            migrationBuilder.DropIndex(
                name: "IX_Scripts_TenantId_Id",
                table: "Scripts");

            migrationBuilder.DropColumn(
                name: "TenantId",
                table: "Scripts");
        }
    }
}
