using Microsoft.EntityFrameworkCore;

namespace NetRatel.Infrastructure.Persistence;

internal static class ClientNameQueries
{
    internal static IQueryable<ClientName> ClientNames(this OrchestratorDbContext db, int tenantId) => db.Database.SqlQuery<ClientName>($"""
        SELECT a."Id" AS "AgentId", NULLIF(btrim(a."FriendlyName"), '') AS "FriendlyName",
               NULLIF(NULLIF(btrim(a."Name"), ''), a."Id"::text) AS "Name",
               CASE WHEN jsonb_typeof(device.info -> 'hostName') = 'string'
                    THEN NULLIF(left(btrim(device.info ->> 'hostName'), 160), '') END AS "HostName"
        FROM "Agents" a
        CROSS JOIN LATERAL (
            SELECT CASE WHEN a."DeviceInfoJson" IS JSON OBJECT THEN a."DeviceInfoJson"::jsonb END AS info
        ) device
        WHERE a."TenantId" = {tenantId}
        """);

    internal sealed record ClientName(Guid AgentId, string? FriendlyName, string? Name, string? HostName);
}
