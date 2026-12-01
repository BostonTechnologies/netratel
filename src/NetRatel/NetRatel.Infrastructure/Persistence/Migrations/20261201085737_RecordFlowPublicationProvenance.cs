using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace NetRatel.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class RecordFlowPublicationProvenance : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "SourceDraftIdentity",
                table: "FlowVersions",
                type: "character varying(64)",
                maxLength: 64,
                nullable: true);

            migrationBuilder.AddColumn<long>(
                name: "SourceDraftRevision",
                table: "FlowVersions",
                type: "bigint",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "PublishedDraftIdentity",
                table: "FlowDefinitions",
                type: "character varying(64)",
                maxLength: 64,
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "SourceDraftIdentity",
                table: "FlowVersions");

            migrationBuilder.DropColumn(
                name: "SourceDraftRevision",
                table: "FlowVersions");

            migrationBuilder.DropColumn(
                name: "PublishedDraftIdentity",
                table: "FlowDefinitions");
        }
    }
}
