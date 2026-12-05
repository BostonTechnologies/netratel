using Microsoft.EntityFrameworkCore;
using NetRatel.Application.Presence;
using NetRatel.Application.RemoteSupport;
using NetRatel.Infrastructure.Persistence;
using NetRatel.Shared.Contracts.RemoteSupport;
using Npgsql;

namespace NetRatel.API.Services.RemoteSupport;

internal sealed record RemoteSupportV3EdgeLocation(Guid Replica, Guid Instance, Guid Lease, RemoteSupportV3Agent Agent);

internal sealed class RemoteSupportV3EdgeDirectory(IServiceScopeFactory scopes, TimeProvider clock)
{
    private const string Assign = """
        INSERT INTO "RemoteSupportV3Edges" ("TenantId", "AgentId", "Replica", "Instance", "Lease", "Connection", "Epoch", "ExpiresAt")
        SELECT @tenant, @agent, @replica, @instance, @lease, @connection, @epoch, statement_timestamp() + interval '15 seconds'
        FROM "Agents" WHERE "TenantId" = @tenant AND "Id" = @agent
        ON CONFLICT ("TenantId", "AgentId") DO UPDATE SET
          "Replica" = excluded."Replica", "Instance" = excluded."Instance", "Lease" = excluded."Lease", "Connection" = excluded."Connection",
          "Epoch" = excluded."Epoch", "ExpiresAt" = excluded."ExpiresAt"
        WHERE "RemoteSupportV3Edges"."ExpiresAt" <= statement_timestamp() OR "RemoteSupportV3Edges"."Epoch" < excluded."Epoch"
        RETURNING extract(epoch FROM "ExpiresAt" - clock_timestamp())::double precision
        """;
    private const string Fence = """
        "TenantId" = @tenant AND "AgentId" = @agent AND "Instance" = @instance AND "Lease" = @lease
        AND "Connection" = @connection AND "Epoch" = @epoch
        """;
    private const string Renew = """
        UPDATE "RemoteSupportV3Edges" SET "ExpiresAt" = statement_timestamp() + interval '15 seconds'
        WHERE "ExpiresAt" > statement_timestamp() AND
        """ + "\n" + Fence + "\n" + """
        RETURNING extract(epoch FROM "ExpiresAt" - clock_timestamp())::double precision
        """;

    public async Task<RemoteSupportV3EdgeLocation?> FindAsync(ClientKey client, CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<OrchestratorDbContext>();
        await db.Database.OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var command = Command(db, """
            SELECT "Replica", "Instance", "Lease", "Connection", "Epoch" FROM "RemoteSupportV3Edges"
            WHERE "TenantId" = @tenant AND "AgentId" = @agent AND "ExpiresAt" > statement_timestamp()
            """, client);
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        return await reader.ReadAsync(ct).ConfigureAwait(false)
            ? new(reader.GetGuid(0), reader.GetGuid(1), reader.GetGuid(2), new(reader.GetGuid(3), reader.GetInt64(4))) : null;
    }

    public async Task<TimeSpan> AcquireAsync(ClientKey client, RemoteSupportV3EdgeLocation edge, bool renew, CancellationToken ct)
    {
        var started = clock.GetTimestamp();
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<OrchestratorDbContext>();
        await db.Database.OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var command = Command(db, renew ? Renew : Assign, client, edge);
        var result = await command.ExecuteScalarAsync(ct).ConfigureAwait(false);
        return result is double seconds ? TimeSpan.FromSeconds(seconds) - clock.GetElapsedTime(started) : TimeSpan.Zero;
    }

    public async Task ReleaseAsync(ClientKey client, RemoteSupportV3EdgeLocation edge, CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<OrchestratorDbContext>();
        await db.Database.OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var command = Command(db, "DELETE FROM \"RemoteSupportV3Edges\" WHERE " + Fence, client, edge);
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    private static NpgsqlCommand Command(OrchestratorDbContext db, string sql, ClientKey client, RemoteSupportV3EdgeLocation? edge = null)
    {
        var command = ((NpgsqlConnection)db.Database.GetDbConnection()).CreateCommand();
        command.CommandText = sql;
        command.CommandTimeout = 2;
        command.Parameters.AddWithValue("tenant", client.TenantId);
        command.Parameters.AddWithValue("agent", client.AgentId);
        if (edge is not null)
        {
            command.Parameters.AddWithValue("replica", edge.Replica);
            command.Parameters.AddWithValue("instance", edge.Instance);
            command.Parameters.AddWithValue("lease", edge.Lease);
            command.Parameters.AddWithValue("connection", edge.Agent.ConnectionId);
            command.Parameters.AddWithValue("epoch", edge.Agent.ConnectionEpoch);
        }
        return command;
    }
}
