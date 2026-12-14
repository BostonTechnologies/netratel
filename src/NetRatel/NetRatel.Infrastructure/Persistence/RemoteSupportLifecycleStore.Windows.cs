using Microsoft.EntityFrameworkCore;
using NetRatel.Application.Presence;
using NetRatel.Application.RemoteSupport;
using NetRatel.Shared.Contracts.RemoteSupport;

namespace NetRatel.Infrastructure.Persistence;

public sealed partial class RemoteSupportLifecycleStore
{
    public const string WindowsTarget = "v3-managed-windows-sign-in";

    public static IQueryable<RemoteSupportSessionRecord> WindowsRows(OrchestratorDbContext db) =>
        db.RemoteSupportSessions.Where(r => r.ContractVersion == RemoteSupportV3Session.ContractVersion &&
            r.TargetKind == WindowsTarget);

    // No Windows logon exists yet. Keep this reservation separate from WTS session commands.
    public static async Task<RemoteSupportSessionRecord?> ReserveWindowsAsync(OrchestratorDbContext db, ClientKey client,
        RemoteSupportV3Agent agent, RemoteSupportV3Operator actor, RemoteSupportV3OpenRequest request,
        DateTimeOffset loginExpiry, TimeSpan maximum, CancellationToken ct)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        await db.Database.ExecuteSqlInterpolatedAsync($"SELECT pg_advisory_xact_lock({V3AdmissionLock})", ct);
        var now = await GetDatabaseTimeAsync(db, ct);
        var live = WindowsRows(db).Where(r => r.TerminalAtUtc == null && r.V3RouteExpiresAtUtc > now && r.ExpiresAtUtc > now);
        if (loginExpiry <= now || maximum <= TimeSpan.Zero ||
            await live.AnyAsync(r => r.TenantId == client.TenantId && r.AgentId == client.AgentId, ct) ||
            await live.CountAsync(ct) >= 128 || await live.CountAsync(r => r.TenantId == client.TenantId, ct) >= 32 ||
            await WindowsRows(db).CountAsync(r => r.InitiatingOperatorId == actor.Subject &&
                r.CreatedAtUtc > now.AddMinutes(-1), ct) >= 12) return null;
        var row = new RemoteSupportSessionRecord
        {
            Id = Guid.NewGuid(), TenantId = client.TenantId, AgentId = client.AgentId, OpenRequestId = request.RequestId,
            ContractVersion = RemoteSupportV3Session.ContractVersion, TargetKind = WindowsTarget,
            InitiatingOperatorId = actor.Subject, V3OperatorLoginSession = actor.LoginSession,
            V3AgentConnectionId = agent.ConnectionId, V3AgentConnectionEpoch = agent.ConnectionEpoch,
            V3WindowsProfileId = request.WindowsProfileId, V3WindowsMappingRevision = request.WindowsProfileRevision,
            State = "Connecting", V3RequestReason = request.Reason, CreatedAtUtc = now,
            ExpiresAtUtc = now + maximum < loginExpiry ? now + maximum : loginExpiry,
            V3RouteEpoch = 0, V3RouteExpiresAtUtc = now.AddSeconds(45)
        };
        db.RemoteSupportSessions.Add(row);
        RecordWindows(db, row, "windows_access_requested", now, null);
        try
        {
            await db.SaveChangesAsync(ct);
            await transaction.CommitAsync(ct);
            return row;
        }
        catch (DbUpdateException error) when (DatabaseExceptionClassifier.IsUniqueViolation(error, OpenRequestConstraint))
        {
            await transaction.RollbackAsync(ct);
            return null;
        }
    }

    public static async Task<RemoteSupportSessionRecord?> ChangeWindowsAsync(OrchestratorDbContext db,
        RemoteSupportSessionKey key, RemoteSupportV3Operator? actor, Guid? connection, string transition,
        CancellationToken ct, string? administrator = null)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var row = await db.RemoteSupportSessions.FromSql($"""
            SELECT * FROM "RemoteSupportSessions" WHERE "Id" = {key.RemoteSupportSessionId}
            AND "TenantId" = {key.TenantId} AND "AgentId" = {key.AgentId} AND "TargetKind" = {WindowsTarget}
            AND "ContractVersion" = {RemoteSupportV3Session.ContractVersion} FOR UPDATE
            """).AsTracking().SingleOrDefaultAsync(ct);
        if (row is null || row.TerminalAtUtc is not null || (actor is not null &&
            (actor.Subject != row.InitiatingOperatorId || actor.LoginSession != row.V3OperatorLoginSession))) return null;
        var now = await GetDatabaseTimeAsync(db, ct);
        var current = row.V3RouteExpiresAtUtc > now && row.ExpiresAtUtc > now;
        switch (transition)
        {
            case "claim" when current && row.V3RouteEpoch == 0 && actor is not null && connection.HasValue:
                row.V3RouteOwner = connection;
                row.V3RouteEpoch = 2;
                row.V3RouteExpiresAtUtc = now.AddSeconds(10);
                RecordWindows(db, row, "windows_transport_claimed", now, null);
                break;
            case "renew" or "connected" when current && row.V3RouteEpoch == 2 && connection.HasValue &&
                row.V3RouteOwner == connection && actor is not null:
                row.V3RouteExpiresAtUtc = now.AddSeconds(10);
                if (transition == "connected" && row.State == "Connecting")
                {
                    row.State = "Connected";
                    RecordWindows(db, row, "windows_desktop_ready", now, null);
                }
                break;
            case "expired" when !current:
            case "administrator_stop" when administrator is not null:
            case "stopped" when actor is not null:
            case "disconnected" or "authorization_revoked" or "gateway_unavailable" or "authentication_failed"
                or "certificate_unavailable" or "listener_tls_failed" or "nla_negotiation_failed" or "invalid_credentials"
                or "windows_access_denied" or "rdp_unavailable" or "windows_session_conflict" or "windows_timeout"
                or "windows_disconnected" or "transport_interrupted" or "provider_failure" or "tunnel_unavailable"
                or "secret_provider_unavailable" or "handshake_interrupted" or "tunnel_attach_timeout" or "viewer_unavailable"
                or "lease_lost" or "session_expired" or "profile_unavailable" or "startup_timeout" or "provider_input_timeout"
                when connection.HasValue && row.V3RouteOwner == connection:
                row.State = "Ended";
                row.TerminalAtUtc = now;
                row.TerminalReasonCode = transition;
                RecordWindows(db, row, "windows_access_ended", now, transition, administrator);
                break;
            default: return null;
        }
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        return row;
    }

    private static void RecordWindows(OrchestratorDbContext db, RemoteSupportSessionRecord row, string action,
        DateTimeOffset now, string? reason, string? administrator = null)
    {
        row.UpdatedAtUtc = now;
        row.LifecycleRevision++;
        db.RemoteSupportAuditEvents.Add(NewAudit(row, (long)row.LifecycleRevision, action, "operator",
            administrator ?? row.InitiatingOperatorId, row.LifecycleRevision == 1 ? row.OpenRequestId : Guid.NewGuid(),
            "committed", reason, now));
    }
}
