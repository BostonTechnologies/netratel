using Microsoft.EntityFrameworkCore;
using NetRatel.Shared.Contracts.Sensors;

namespace NetRatel.Infrastructure.Persistence;

public sealed partial class SensorStore
{
    public async Task<bool> AnnounceClientAsync(int tenantId, Guid agentId, long epoch, Guid connectionId,
        uint supportedKinds, string version, CancellationToken ct)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(ct).ConfigureAwait(false);
        var now = await ScheduleTimeAsync(ct).ConfigureAwait(false);
        if (!await HoldClientOwnerAsync(tenantId, agentId, epoch, connectionId, now, exclusive: false, ct).ConfigureAwait(false))
            return false;
        var recent = now.AddSeconds(-20);
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO "SensorClientCapabilities"
              ("TenantId", "AgentId", "ConnectionEpoch", "ConnectionId", "SupportedKinds", "ClientVersion", "AdvertisedAtUtc")
            VALUES ({tenantId}, {agentId}, {epoch}, {connectionId}, {(long)supportedKinds}, {version}, {now})
            ON CONFLICT ("TenantId", "AgentId") DO UPDATE SET
              "ConnectionEpoch" = EXCLUDED."ConnectionEpoch", "ConnectionId" = EXCLUDED."ConnectionId",
              "SupportedKinds" = EXCLUDED."SupportedKinds", "ClientVersion" = EXCLUDED."ClientVersion",
              "AdvertisedAtUtc" = EXCLUDED."AdvertisedAtUtc"
            WHERE "SensorClientCapabilities"."ConnectionEpoch" < EXCLUDED."ConnectionEpoch"
              OR ("SensorClientCapabilities"."ConnectionEpoch" = EXCLUDED."ConnectionEpoch"
                AND "SensorClientCapabilities"."ConnectionId" = EXCLUDED."ConnectionId"
                AND "SensorClientCapabilities"."AdvertisedAtUtc" <= {recent})
            """, ct).ConfigureAwait(false);
        await transaction.CommitAsync(ct).ConfigureAwait(false);
        return true;
    }

    public Task<bool> HasEnabledClientSensorAsync(int tenantId, Guid agentId, CancellationToken ct) =>
        ActiveDefinitions(tenantId).AnyAsync(row => row.Enabled && row.SourceKind == SensorSourceKind.Client && row.AgentId == agentId, ct);

    public Task<bool> SupportsClientSensorAsync(int tenantId, Guid agentId, SensorKind kind, CancellationToken ct)
    {
        var capability = (long)SensorLimits.Capability(kind);
        return db.SensorClientCapabilities.AsNoTracking().AnyAsync(row =>
            row.TenantId == tenantId && row.AgentId == agentId && (row.SupportedKinds & capability) != 0, ct);
    }

    public async Task<SensorClientOption[]> ClientsAsync(int tenantId, string? search, int limit, CancellationToken ct)
    {
        RequireTenant(tenantId);
        if (search?.Length > 128 || limit is < 1 or > SensorLimits.MaximumListSize)
            throw new NetRatel.Shared.Sensors.SensorValidationException("sensor_invalid_client_search");
        var now = await ScheduleTimeAsync(ct).ConfigureAwait(false);
        var agents = db.Agents.AsNoTracking().Where(agent => agent.TenantId == tenantId && agent.DeletedAtUtc == null &&
            agent.RevokedAtUtc == null && agent.IsEnabled && agent.SupersededAtUtc == null);
        var names = ClientNames(tenantId);
        var directory = from agent in agents
                        join name in names on agent.Id equals name.AgentId
                        select new { Agent = agent, Identity = name };
        if (Guid.TryParse(search, out var selected))
            directory = directory.Where(row => row.Agent.Id == selected);
        else if (!string.IsNullOrWhiteSpace(search))
        {
            var pattern = "%" + EscapeLike(search.Trim()) + "%";
            directory = directory.Where(row =>
                row.Identity.FriendlyName != null && EF.Functions.ILike(row.Identity.FriendlyName, pattern, "\\") ||
                row.Identity.Name != null && EF.Functions.ILike(row.Identity.Name, pattern, "\\") ||
                row.Identity.HostName != null && EF.Functions.ILike(row.Identity.HostName, pattern, "\\"));
        }

        var options = from client in directory
            let agent = client.Agent
            join capabilities in db.SensorClientCapabilities.AsNoTracking() on new { agent.TenantId, AgentId = agent.Id }
                equals new { capabilities.TenantId, capabilities.AgentId } into known
            from capability in known.DefaultIfEmpty()
            join connections in db.ClientConnectionOwners.AsNoTracking() on new { agent.TenantId, AgentId = agent.Id }
                equals new { connections.TenantId, connections.AgentId } into connected
            from connection in connected.DefaultIfEmpty()
            let available = capability != null && connection != null && connection.Active && connection.AcceptanceGuardAtUtc != null && connection.PresenceExpiresAtUtc > now &&
                connection.AuthenticationExpiresAtUtc > now && connection.ConnectionEpoch == capability.ConnectionEpoch &&
                connection.ConnectionId == capability.ConnectionId
            let name = client.Identity.FriendlyName ?? client.Identity.Name ?? client.Identity.HostName
            orderby available descending, name, agent.Id
            select new
            {
                agent.Id, Name = name, client.Identity.HostName, agent.LastSeenUtc, Available = available,
                Version = capability == null ? null : capability.ClientVersion,
                Supported = capability == null ? 0L : capability.SupportedKinds
            };
        var rows = await options.Take(limit).ToArrayAsync(ct).ConfigureAwait(false);
        return rows.Select(row => new SensorClientOption(row.Id, row.Name ?? "Client " + row.Id.ToString("N")[..8],
            row.Version, row.LastSeenUtc, row.Available, checked((uint)row.Supported)) { HostName = row.HostName }).ToArray();
    }

    private IQueryable<SensorClientName> ClientNames(int tenantId) => db.Database.SqlQuery<SensorClientName>($"""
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

    private sealed record SensorClientName(Guid AgentId, string? FriendlyName, string? Name, string? HostName);

    public async Task<bool> BindClientPolicyAsync(SensorPollLease lease, SensorTargetPolicyDefinition policy, CancellationToken ct)
    {
        var now = await ScheduleTimeAsync(ct).ConfigureAwait(false);
        return await OpenPolls(lease.TenantId, lease.SensorId).Where(poll => poll.PollId == lease.PollId &&
            poll.LeaseId == lease.LeaseId && poll.ClientConnectionId == lease.ClientConnectionId &&
            poll.ClientConnectionEpoch == lease.ClientEpoch && poll.DefinitionRevision == lease.Revision && poll.DeadlineUtc > now &&
            poll.ClientPolicyId == null).ExecuteUpdateAsync(set => set.SetProperty(poll => poll.ClientPolicyId, policy.PolicyId)
                .SetProperty(poll => poll.ClientPolicyRevision, policy.Revision), ct).ConfigureAwait(false) == 1;
    }

    public async Task<SensorPollLease?> ReadClientLeaseAsync(int tenantId, Guid agentId, long epoch, Guid connectionId,
        Guid sensorId, Guid pollId, long revision, Guid leaseId, CancellationToken ct)
    {
        var row = await OpenPolls(tenantId, sensorId).AsNoTracking().SingleOrDefaultAsync(poll =>
            poll.SourceKind == SensorSourceKind.Client && poll.AgentId == agentId && poll.ClientConnectionEpoch == epoch &&
            poll.ClientConnectionId == connectionId && poll.PollId == pollId && poll.DefinitionRevision == revision &&
            poll.LeaseId == leaseId && poll.ClientPolicyId != null, ct).ConfigureAwait(false);
        return row is null ? null : Lease(row);
    }

    public Task<bool> ClientPolicyMatchesAsync(SensorPollLease lease, SensorTargetPolicyDefinition policy, CancellationToken ct) =>
        OpenPolls(lease.TenantId, lease.SensorId).AsNoTracking().AnyAsync(poll => poll.PollId == lease.PollId && poll.LeaseId == lease.LeaseId &&
            poll.ClientPolicyId == policy.PolicyId && poll.ClientPolicyRevision == policy.Revision, ct);

    private async Task<bool> HoldClientOwnerAsync(int tenantId, Guid agentId, long epoch, Guid connectionId, DateTimeOffset now,
        bool exclusive, CancellationToken ct)
    {
        FormattableString query = exclusive
            ? (FormattableString)$"""
                SELECT "ConnectionEpoch" AS "Value" FROM "ClientConnectionOwners"
                WHERE "TenantId" = {tenantId} AND "AgentId" = {agentId} AND "ConnectionEpoch" = {epoch}
                  AND "ConnectionId" = {connectionId} AND "Active" AND "AcceptanceGuardAtUtc" IS NOT NULL
                  AND "PresenceExpiresAtUtc" > {now} AND "AuthenticationExpiresAtUtc" > {now} FOR UPDATE
                """
            : (FormattableString)$"""
                SELECT "ConnectionEpoch" AS "Value" FROM "ClientConnectionOwners"
                WHERE "TenantId" = {tenantId} AND "AgentId" = {agentId} AND "ConnectionEpoch" = {epoch}
                  AND "ConnectionId" = {connectionId} AND "Active" AND "AcceptanceGuardAtUtc" IS NOT NULL
                  AND "PresenceExpiresAtUtc" > {now} AND "AuthenticationExpiresAtUtc" > {now} FOR SHARE
                """;
        return (await db.Database.SqlQuery<long>(query).ToArrayAsync(ct).ConfigureAwait(false)).Length == 1;
    }
}
