using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using NetRatel.Application.Presence;
using Npgsql;
using NpgsqlTypes;

namespace NetRatel.Infrastructure.Persistence;

public sealed record GatewayBrowserTerminalRoute(string SessionId, ClientKey Client, long Generation,
    Guid ReplicaId, Guid InstanceId, string Shell, string? AccountOwner, Guid? CredentialProfileId, int? RunAsMode,
    long? MappingRevision = null);

public interface IGatewayBrowserTerminalDirectory
{
    Task<bool> RegisterAsync(GatewayBrowserTerminalRoute route, CancellationToken cancellationToken);
    Task<GatewayBrowserTerminalRoute?> FindAsync(string sessionId, CancellationToken cancellationToken);
    Task ForgetAsync(GatewayBrowserTerminalRoute route, CancellationToken cancellationToken);
}

// Session IDs are immutable associations, not proof of caller authority or of a live PTY.
// The process retires its mapping with the native session tombstone.
public sealed class GatewayBrowserTerminalDirectory(IServiceScopeFactory scopes) : IGatewayBrowserTerminalDirectory
{
    public async Task<bool> RegisterAsync(GatewayBrowserTerminalRoute route, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(route);
        Validate(route);
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<OrchestratorDbContext>();
        await db.Database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = new NpgsqlCommand("""
            INSERT INTO "GatewayBrowserTerminalRoutes" AS r
                ("SessionId", "TenantId", "AgentId", "Generation", "ReplicaId", "InstanceId", "Shell",
                 "AccountOwner", "CredentialProfileId", "RunAsMode", "MappingRevision")
            SELECT @session, @tenant, @agent, @generation, @replica, @instance, @shell, @account, @credential, @mode, @revision
            FROM "Agents" a WHERE a."Id" = @agent AND a."TenantId" = @tenant AND a."DeletedAtUtc" IS NULL
            ON CONFLICT ("SessionId") DO UPDATE SET "SessionId" = r."SessionId"
            WHERE r."TenantId" = excluded."TenantId" AND r."AgentId" = excluded."AgentId"
                AND r."Generation" = excluded."Generation" AND r."ReplicaId" = excluded."ReplicaId"
                AND r."InstanceId" = excluded."InstanceId" AND r."Shell" = excluded."Shell"
                AND r."AccountOwner" IS NOT DISTINCT FROM excluded."AccountOwner"
                AND r."CredentialProfileId" IS NOT DISTINCT FROM excluded."CredentialProfileId"
                AND r."RunAsMode" IS NOT DISTINCT FROM excluded."RunAsMode"
                AND r."MappingRevision" IS NOT DISTINCT FROM excluded."MappingRevision"
            RETURNING 1
            """, (NpgsqlConnection)db.Database.GetDbConnection()) { CommandTimeout = 2 };
        command.Parameters.AddWithValue("session", route.SessionId);
        command.Parameters.AddWithValue("tenant", route.Client.TenantId);
        command.Parameters.AddWithValue("agent", route.Client.AgentId);
        command.Parameters.AddWithValue("generation", route.Generation);
        command.Parameters.AddWithValue("replica", route.ReplicaId);
        command.Parameters.AddWithValue("instance", route.InstanceId);
        command.Parameters.AddWithValue("shell", route.Shell);
        command.Parameters.AddWithValue("account", NpgsqlDbType.Text, (object?)route.AccountOwner ?? DBNull.Value);
        command.Parameters.AddWithValue("credential", NpgsqlDbType.Uuid, (object?)route.CredentialProfileId ?? DBNull.Value);
        command.Parameters.AddWithValue("mode", NpgsqlDbType.Integer, (object?)route.RunAsMode ?? DBNull.Value);
        command.Parameters.AddWithValue("revision", NpgsqlDbType.Bigint, (object?)route.MappingRevision ?? DBNull.Value);
        return await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is not null;
    }

    public async Task<GatewayBrowserTerminalRoute?> FindAsync(string sessionId, CancellationToken cancellationToken)
    {
        if (!ValidSessionId(sessionId)) return null;
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<OrchestratorDbContext>();
        await db.Database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = new NpgsqlCommand("""
            SELECT r."TenantId", r."AgentId", r."Generation", r."ReplicaId", r."InstanceId", r."Shell",
                   r."AccountOwner", r."CredentialProfileId", r."RunAsMode", r."MappingRevision"
            FROM "GatewayBrowserTerminalRoutes" r
            JOIN "Agents" a ON a."Id" = r."AgentId" AND a."TenantId" = r."TenantId"
            WHERE r."SessionId" = @session AND a."DeletedAtUtc" IS NULL
            """, (NpgsqlConnection)db.Database.GetDbConnection()) { CommandTimeout = 2 };
        command.Parameters.AddWithValue("session", sessionId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) return null;
        return new GatewayBrowserTerminalRoute(sessionId, new ClientKey(reader.GetInt32(0), reader.GetGuid(1)),
            reader.GetInt64(2), reader.GetGuid(3), reader.GetGuid(4), reader.GetString(5),
            reader.IsDBNull(6) ? null : reader.GetString(6), reader.IsDBNull(7) ? null : reader.GetGuid(7),
            reader.IsDBNull(8) ? null : reader.GetInt32(8), reader.IsDBNull(9) ? null : reader.GetInt64(9));
    }

    public async Task ForgetAsync(GatewayBrowserTerminalRoute route, CancellationToken cancellationToken)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<OrchestratorDbContext>();
        await db.Database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = new NpgsqlCommand("""
            DELETE FROM "GatewayBrowserTerminalRoutes"
            WHERE "SessionId" = @session AND "TenantId" = @tenant AND "AgentId" = @agent AND "Generation" = @generation
              AND "ReplicaId" = @replica AND "InstanceId" = @instance
            """, (NpgsqlConnection)db.Database.GetDbConnection()) { CommandTimeout = 2 };
        command.Parameters.AddWithValue("session", route.SessionId);
        command.Parameters.AddWithValue("tenant", route.Client.TenantId);
        command.Parameters.AddWithValue("agent", route.Client.AgentId);
        command.Parameters.AddWithValue("generation", route.Generation);
        command.Parameters.AddWithValue("replica", route.ReplicaId);
        command.Parameters.AddWithValue("instance", route.InstanceId);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private static bool ValidSessionId(string? id) => id is { Length: 32 } && id.All(char.IsAsciiHexDigit);

    private static void Validate(GatewayBrowserTerminalRoute route)
    {
        if (!ValidSessionId(route.SessionId) || route.Client.TenantId <= 0 || route.Client.AgentId == Guid.Empty ||
            route.Generation <= 0 || route.ReplicaId == Guid.Empty || route.InstanceId == Guid.Empty ||
            string.IsNullOrWhiteSpace(route.Shell) || route.Shell.Length > 32 || route.AccountOwner is { Length: > 512 } ||
            route.CredentialProfileId == Guid.Empty)
            throw new ArgumentException("Invalid browser terminal route.", nameof(route));
    }
}
