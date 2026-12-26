using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace NetRatel.Infrastructure.Persistence.Migrations;

[DbContext(typeof(OrchestratorDbContext))]
[Migration("20261226120000_AddGatewayCapabilityLeases")]
public sealed class AddGatewayCapabilityLeases : Migration
{
    // The lease protocol uses atomic SQL, independent of the EF entity model.
    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        CREATE SEQUENCE "GatewayCapabilityGeneration" AS bigint;
        CREATE TABLE "GatewayCapabilityLeases" (
            "TenantId" integer NOT NULL CHECK ("TenantId" > 0),
            "AgentId" uuid NOT NULL REFERENCES "Agents" ("Id") ON DELETE CASCADE,
            "Capability" smallint NOT NULL CHECK ("Capability" IN (1, 2)),
            "ReplicaId" uuid NOT NULL,
            "InstanceId" uuid NOT NULL,
            "RegistrationId" uuid NOT NULL,
            "Generation" bigint NOT NULL CHECK ("Generation" > 0),
            "ConnectionId" uuid NOT NULL,
            "ConnectionEpoch" bigint NOT NULL CHECK ("ConnectionEpoch" > 0),
            "ExpiresAtUtc" timestamptz NOT NULL,
            PRIMARY KEY ("TenantId", "AgentId", "Capability")
        );
        """);

    protected override void Down(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        DROP TABLE "GatewayCapabilityLeases";
        DROP SEQUENCE "GatewayCapabilityGeneration";
        """);
}
