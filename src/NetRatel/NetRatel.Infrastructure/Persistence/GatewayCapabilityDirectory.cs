using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using NetRatel.Application.Presence;
using Npgsql;

namespace NetRatel.Infrastructure.Persistence;

public enum GatewayCapability : short
{
    Terminal = 1,
    File = 2
}

public sealed record GatewayCapabilityLease(
    OwnerKey Owner,
    GatewayCapability Capability,
    Guid ReplicaId,
    Guid InstanceId,
    Guid RegistrationId,
    long Generation);

public interface IGatewayCapabilityEnqueueFence
{
    Task<TResult?> EnqueueOnCurrentAsync<TResult>(GatewayCapabilityLease lease,
        Func<CancellationToken, Task<TResult>> enqueue, CancellationToken cancellationToken) where TResult : class;
}

public sealed class GatewayCapabilityDirectory(IServiceScopeFactory scopes, TimeProvider clock) : IGatewayCapabilityEnqueueFence
{
    private const string LeaseKey = """
        l."TenantId" = @tenant AND l."AgentId" = @agent AND l."Capability" = @capability
        """;

    private const string RegistrationFence = """
        l."ReplicaId" = @replica AND l."InstanceId" = @instance AND l."RegistrationId" = @registration
        AND l."Generation" = @generation AND l."ConnectionId" = @connection AND l."ConnectionEpoch" = @epoch
        """;

    private const string RemainingLease = """
         RETURNING EXTRACT(EPOCH FROM ("ExpiresAtUtc" - clock_timestamp()))::double precision
        """;

    private const string Publish = """
        INSERT INTO "GatewayCapabilityLeases" AS l ("TenantId", "AgentId", "Capability", "ReplicaId",
            "InstanceId", "RegistrationId", "Generation", "ConnectionId", "ConnectionEpoch", "ExpiresAtUtc")
        VALUES (@tenant, @agent, @capability, @replica, @instance, @registration, @generation, @connection, @epoch,
            LEAST(@authorityUntil, clock_timestamp() + interval '30 seconds'))
        ON CONFLICT ("TenantId", "AgentId", "Capability") DO UPDATE SET
            "ReplicaId" = excluded."ReplicaId", "InstanceId" = excluded."InstanceId",
            "RegistrationId" = excluded."RegistrationId", "Generation" = excluded."Generation",
            "ConnectionId" = excluded."ConnectionId", "ConnectionEpoch" = excluded."ConnectionEpoch",
            "ExpiresAtUtc" = LEAST(@authorityUntil, clock_timestamp() + interval '30 seconds')
        WHERE l."ConnectionEpoch" < excluded."ConnectionEpoch"
            OR (l."ConnectionEpoch" = excluded."ConnectionEpoch" AND l."ConnectionId" = excluded."ConnectionId"
                AND l."Generation" < excluded."Generation")
        """ + RemainingLease;

    private const string Renew = """
        UPDATE "GatewayCapabilityLeases" AS l
        SET "ExpiresAtUtc" = LEAST(@authorityUntil, clock_timestamp() + interval '30 seconds')
        WHERE l."ExpiresAtUtc" > GREATEST(@now, clock_timestamp()) AND
        """ + "\n" + LeaseKey + " AND " + RegistrationFence + RemainingLease;

    public async Task<long> ReserveGenerationAsync(CancellationToken cancellationToken)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<OrchestratorDbContext>();
        await db.Database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = Command(db, """SELECT nextval('"GatewayCapabilityGeneration"')""");
        return (long)(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false))!;
    }

    public async Task<GatewayCapabilityLease?> FindAsync(ClientKey client, GatewayCapability capability,
        CancellationToken cancellationToken)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<OrchestratorDbContext>();
        await db.Database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = Command(db, """
            SELECT l."ReplicaId", l."InstanceId", l."RegistrationId", l."Generation",
                l."ConnectionId", l."ConnectionEpoch"
            FROM "GatewayCapabilityLeases" l
            JOIN "ClientConnectionOwners" owner ON owner."TenantId" = l."TenantId" AND owner."AgentId" = l."AgentId"
                AND owner."ConnectionId" = l."ConnectionId" AND owner."ConnectionEpoch" = l."ConnectionEpoch"
            JOIN "Agents" agent ON agent."TenantId" = l."TenantId" AND agent."Id" = l."AgentId"
            WHERE agent."DeletedAtUtc" IS NULL AND owner."Active" AND owner."AcceptanceGuardAtUtc" IS NOT NULL
                AND LEAST(l."ExpiresAtUtc", owner."PresenceExpiresAtUtc", owner."AuthenticationExpiresAtUtc")
                    > GREATEST(@now, statement_timestamp())
                AND
            """ + "\n" + LeaseKey);
        SetKey(command, client, capability);
        command.Parameters.AddWithValue("now", clock.GetUtcNow());
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        return await reader.ReadAsync(cancellationToken).ConfigureAwait(false)
            ? new GatewayCapabilityLease(new OwnerKey(client, reader.GetGuid(4), reader.GetInt64(5)), capability,
                reader.GetGuid(0), reader.GetGuid(1), reader.GetGuid(2), reader.GetInt64(3))
            : null;
    }

    // Linearizes a local enqueue against presence replacement and capability
    // publication. The callback must only enqueue bounded local work.
    public async Task<TResult?> EnqueueOnCurrentAsync<TResult>(GatewayCapabilityLease lease,
        Func<CancellationToken, Task<TResult>> enqueue, CancellationToken cancellationToken) where TResult : class
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<OrchestratorDbContext>();
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var presence = await ClientConnectionEpochStore.LockEffectiveOwnerSnapshotAsync(db, lease.Owner, clock, cancellationToken)
            .ConfigureAwait(false);
        if (presence is null) return null;

        await using var command = Command(db, """
            SELECT l."ExpiresAtUtc" FROM "GatewayCapabilityLeases" l
            WHERE
            """ + "\n" + LeaseKey + " AND " + RegistrationFence + " FOR SHARE");
        SetLease(command, lease);
        var expiry = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
        if (expiry is not DateTime expiresAt) return null;

        var connection = (NpgsqlConnection)db.Database.GetDbConnection();
        var ownerTransaction = (NpgsqlTransaction)transaction.GetDbTransaction();
        var now = await ClientConnectionEpochStore.EffectiveNowAsync(connection, ownerTransaction, clock, cancellationToken)
            .ConfigureAwait(false);
        if (!presence.IsEffective(now) || expiresAt <= now.UtcDateTime) return null;

        cancellationToken.ThrowIfCancellationRequested();
        return await enqueue(cancellationToken).ConfigureAwait(false);
    }

    public Task<TimeSpan> PublishAsync(GatewayCapabilityLease lease, CancellationToken cancellationToken) =>
        WriteAsync(lease, Publish, cancellationToken);

    public Task<TimeSpan> RenewAsync(GatewayCapabilityLease lease, CancellationToken cancellationToken) =>
        WriteAsync(lease, Renew, cancellationToken);

    public async Task ReleaseAsync(GatewayCapabilityLease lease, CancellationToken cancellationToken)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<OrchestratorDbContext>();
        await db.Database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        // Retain the last generation so a delayed publish cannot revive an already released capability.
        await using var command = Command(db, """
            UPDATE "GatewayCapabilityLeases" AS l SET "ExpiresAtUtc" = '-infinity'
            WHERE
            """ + "\n" + LeaseKey + " AND " + RegistrationFence);
        SetLease(command, lease);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task<TimeSpan> WriteAsync(GatewayCapabilityLease lease, string sql, CancellationToken cancellationToken)
    {
        var started = clock.GetTimestamp();
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<OrchestratorDbContext>();
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var presence = await ClientConnectionEpochStore.LockEffectiveOwnerSnapshotAsync(db, lease.Owner, clock,
            cancellationToken).ConfigureAwait(false);
        if (presence is null)
            return TimeSpan.Zero;

        await using var command = Command(db, sql);
        SetLease(command, lease);
        command.Parameters.AddWithValue("now", clock.GetUtcNow());
        var authorityUntil = presence.PresenceExpiresAtUtc < presence.AuthenticationExpiresAtUtc
            ? presence.PresenceExpiresAtUtc : presence.AuthenticationExpiresAtUtc;
        command.Parameters.AddWithValue("authorityUntil", authorityUntil);
        var result = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        var remaining = result is double seconds ? TimeSpan.FromSeconds(seconds) - clock.GetElapsedTime(started) : TimeSpan.Zero;
        return remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero;
    }

    private static NpgsqlCommand Command(OrchestratorDbContext db, string sql) =>
        new(sql, (NpgsqlConnection)db.Database.GetDbConnection(),
            (NpgsqlTransaction?)db.Database.CurrentTransaction?.GetDbTransaction()) { CommandTimeout = 2 };

    private static void SetKey(NpgsqlCommand command, ClientKey client, GatewayCapability capability)
    {
        command.Parameters.AddWithValue("tenant", client.TenantId);
        command.Parameters.AddWithValue("agent", client.AgentId);
        command.Parameters.AddWithValue("capability", (short)capability);
    }

    private static void SetLease(NpgsqlCommand command, GatewayCapabilityLease lease)
    {
        SetKey(command, lease.Owner.Client, lease.Capability);
        command.Parameters.AddWithValue("replica", lease.ReplicaId);
        command.Parameters.AddWithValue("instance", lease.InstanceId);
        command.Parameters.AddWithValue("registration", lease.RegistrationId);
        command.Parameters.AddWithValue("generation", lease.Generation);
        command.Parameters.AddWithValue("connection", lease.Owner.ConnectionId);
        command.Parameters.AddWithValue("epoch", lease.Owner.Epoch);
    }
}
