using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace NetRatel.Infrastructure.Persistence.Migrations;

[DbContext(typeof(OrchestratorDbContext))]
[Migration("20261205120000_AddRemoteSupportV3RelayEdges")]
public sealed class AddRemoteSupportV3RelayEdges : Migration
{
    // The relay directory is written through atomic SQL leases and is independent of the EF model.
    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        CREATE TABLE "RemoteSupportV3Edges" (
            "TenantId" integer NOT NULL,
            "AgentId" uuid NOT NULL REFERENCES "Agents" ("Id") ON DELETE CASCADE,
            "Replica" uuid NOT NULL,
            "Instance" uuid NOT NULL,
            "Lease" uuid NOT NULL,
            "Connection" uuid NOT NULL,
            "Epoch" bigint NOT NULL CHECK ("Epoch" > 0),
            "ExpiresAt" timestamptz NOT NULL,
            PRIMARY KEY ("TenantId", "AgentId")
        );
        """);

    protected override void Down(MigrationBuilder migrationBuilder) =>
        migrationBuilder.Sql("""DROP TABLE "RemoteSupportV3Edges";""");
}
