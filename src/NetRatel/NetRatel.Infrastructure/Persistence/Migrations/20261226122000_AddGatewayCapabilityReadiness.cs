using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace NetRatel.Infrastructure.Persistence.Migrations;

[DbContext(typeof(OrchestratorDbContext))]
[Migration("20261226122000_AddGatewayCapabilityReadiness")]
public sealed class AddGatewayCapabilityReadiness : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        ALTER TABLE "GatewayCapabilityLeases"
            ADD COLUMN "ReadinessGeneration" bigint,
            ADD COLUMN "RegisteredAtUtc" timestamptz,
            ADD COLUMN "NegotiatedValues" text[],
            ADD COLUMN "SupportsIdempotentClose" boolean NOT NULL DEFAULT false,
            ADD COLUMN "WindowsSavedAccounts" boolean NOT NULL DEFAULT false,
            ADD COLUMN "UnixSavedAccounts" boolean NOT NULL DEFAULT false;
        """);

    protected override void Down(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        ALTER TABLE "GatewayCapabilityLeases"
            DROP COLUMN "ReadinessGeneration", DROP COLUMN "RegisteredAtUtc", DROP COLUMN "NegotiatedValues",
            DROP COLUMN "SupportsIdempotentClose", DROP COLUMN "WindowsSavedAccounts", DROP COLUMN "UnixSavedAccounts";
        """);
}
