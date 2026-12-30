using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace NetRatel.Infrastructure.Persistence.Migrations;

[DbContext(typeof(OrchestratorDbContext))]
[Migration("20261226123000_AddGatewayLogCapability")]
public sealed class AddGatewayLogCapability : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        ALTER TABLE "GatewayCapabilityLeases" DROP CONSTRAINT "GatewayCapabilityLeases_Capability_check";
        ALTER TABLE "GatewayCapabilityLeases" ADD CONSTRAINT "GatewayCapabilityLeases_Capability_check"
            CHECK ("Capability" IN (1, 2, 3));
        """);

    // Rollback requires stopping Log lease writers and removing retained Log fence rows.
    protected override void Down(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        ALTER TABLE "GatewayCapabilityLeases" DROP CONSTRAINT "GatewayCapabilityLeases_Capability_check";
        ALTER TABLE "GatewayCapabilityLeases" ADD CONSTRAINT "GatewayCapabilityLeases_Capability_check"
            CHECK ("Capability" IN (1, 2));
        """);
}
