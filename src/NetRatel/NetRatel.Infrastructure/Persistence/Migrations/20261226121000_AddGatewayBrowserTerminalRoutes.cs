using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace NetRatel.Infrastructure.Persistence.Migrations;

[DbContext(typeof(OrchestratorDbContext))]
[Migration("20261226121000_AddGatewayBrowserTerminalRoutes")]
public sealed class AddGatewayBrowserTerminalRoutes : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        CREATE TABLE "GatewayBrowserTerminalRoutes" (
            "SessionId" varchar(32) PRIMARY KEY CHECK ("SessionId" ~ '^[0-9A-Fa-f]{32}$'),
            "TenantId" integer NOT NULL CHECK ("TenantId" > 0),
            "AgentId" uuid NOT NULL REFERENCES "Agents" ("Id") ON DELETE CASCADE,
            "Generation" bigint NOT NULL CHECK ("Generation" > 0),
            "ReplicaId" uuid NOT NULL CHECK ("ReplicaId" <> '00000000-0000-0000-0000-000000000000'),
            "InstanceId" uuid NOT NULL CHECK ("InstanceId" <> '00000000-0000-0000-0000-000000000000'),
            "Shell" varchar(32) NOT NULL CHECK (length(btrim("Shell")) > 0),
            "AccountOwner" varchar(512),
            "CredentialProfileId" uuid,
            "RunAsMode" integer,
            "MappingRevision" bigint
        );
        CREATE INDEX "IX_GatewayBrowserTerminalRoutes_AgentId" ON "GatewayBrowserTerminalRoutes" ("AgentId");
        """);
    protected override void Down(MigrationBuilder migrationBuilder) =>
        migrationBuilder.Sql("DROP TABLE \"GatewayBrowserTerminalRoutes\";");
}
