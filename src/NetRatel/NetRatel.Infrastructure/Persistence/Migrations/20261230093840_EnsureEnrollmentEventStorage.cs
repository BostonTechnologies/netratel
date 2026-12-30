using Microsoft.EntityFrameworkCore.Migrations;

namespace NetRatel.Infrastructure.Persistence.Migrations;

// The original table repair has no migration metadata. Apply its idempotent Up
// under a new ID, including on installations already repaired by the API.
public partial class EnsureEnrollmentEventStorage : EnsureAgentTokenEventsTableExists
{
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        // The preceding release already writes this table. Never erase its history.
    }
}
