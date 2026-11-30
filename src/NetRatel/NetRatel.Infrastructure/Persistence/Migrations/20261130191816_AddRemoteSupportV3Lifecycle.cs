using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace NetRatel.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddRemoteSupportV3Lifecycle : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<long>(
                name: "V3AgentConnectionEpoch",
                table: "RemoteSupportSessions",
                type: "bigint",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "V3AgentConnectionId",
                table: "RemoteSupportSessions",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "V3ConsentDeadlineUtc",
                table: "RemoteSupportSessions",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "V3LogonFingerprint",
                table: "RemoteSupportSessions",
                type: "character varying(64)",
                maxLength: 64,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "V3OperatorLoginSession",
                table: "RemoteSupportSessions",
                type: "character varying(256)",
                maxLength: 256,
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "V3ReconnectDeadlineUtc",
                table: "RemoteSupportSessions",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "V3RequestReason",
                table: "RemoteSupportSessions",
                type: "character varying(256)",
                maxLength: 256,
                nullable: true);

            migrationBuilder.AddColumn<long>(
                name: "V3RouteEpoch",
                table: "RemoteSupportSessions",
                type: "bigint",
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "V3RouteExpiresAtUtc",
                table: "RemoteSupportSessions",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "V3RouteOwner",
                table: "RemoteSupportSessions",
                type: "uuid",
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "UX_RemoteSupportV3_ActiveTarget",
                table: "RemoteSupportSessions",
                columns: new[] { "TenantId", "AgentId", "TargetWindowsSessionId" },
                unique: true,
                filter: "\"ContractVersion\" = 3 AND \"TerminalAtUtc\" IS NULL");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                DO $$
                BEGIN
                    LOCK TABLE "RemoteSupportSessions" IN ACCESS EXCLUSIVE MODE;
                    IF EXISTS (SELECT 1 FROM "RemoteSupportSessions" WHERE "ContractVersion" = 3) THEN
                        RAISE EXCEPTION 'Remote Support V3 history exists. Roll back the application with the additive schema in place.';
                    END IF;
                END
                $$;
                """);

            migrationBuilder.DropIndex(
                name: "UX_RemoteSupportV3_ActiveTarget",
                table: "RemoteSupportSessions");

            migrationBuilder.DropColumn(
                name: "V3AgentConnectionEpoch",
                table: "RemoteSupportSessions");

            migrationBuilder.DropColumn(
                name: "V3AgentConnectionId",
                table: "RemoteSupportSessions");

            migrationBuilder.DropColumn(
                name: "V3ConsentDeadlineUtc",
                table: "RemoteSupportSessions");

            migrationBuilder.DropColumn(
                name: "V3LogonFingerprint",
                table: "RemoteSupportSessions");

            migrationBuilder.DropColumn(
                name: "V3OperatorLoginSession",
                table: "RemoteSupportSessions");

            migrationBuilder.DropColumn(
                name: "V3ReconnectDeadlineUtc",
                table: "RemoteSupportSessions");

            migrationBuilder.DropColumn(
                name: "V3RequestReason",
                table: "RemoteSupportSessions");

            migrationBuilder.DropColumn(
                name: "V3RouteEpoch",
                table: "RemoteSupportSessions");

            migrationBuilder.DropColumn(
                name: "V3RouteExpiresAtUtc",
                table: "RemoteSupportSessions");

            migrationBuilder.DropColumn(
                name: "V3RouteOwner",
                table: "RemoteSupportSessions");
        }
    }
}
