using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using NetRatel.Application.RemoteSupport;
using NetRatel.Shared.Contracts.RemoteSupport;

namespace NetRatel.Infrastructure.Persistence;

public sealed partial class RemoteSupportLifecycleStore : IRemoteSupportV3PolicySource
{
    private const string V3ActiveTargetConstraint = "UX_RemoteSupportV3_ActiveTarget";
    private const long V3AdmissionLock = 5640016163497726771L;

    public async Task<RemoteSupportV3Policy> ReadAsync(int tenantId, Guid agentId, CancellationToken cancellationToken)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<OrchestratorDbContext>();
        var modes = await (
            from agent in db.Agents.AsNoTracking()
            join tenant in db.Tenants.AsNoTracking() on agent.TenantId equals tenant.Id
            where agent.TenantId == tenantId && agent.Id == agentId && tenant.DeletedAtUtc == null &&
                agent.IsEnabled && agent.Status == AgentStatus.Active && agent.RevokedAtUtc == null &&
                agent.DeletedAtUtc == null && agent.SupersededByAgentId == null
            select new
            {
                Tenant = tenant.RemoteSupportMode, Device = agent.RemoteSupportMode, agent.ManagedDesktopEnrollmentJson,
                tenant.RemoteSupportMaximumSessionMinutes, tenant.RemoteSupportConsentTimeoutSeconds
            })
            .SingleOrDefaultAsync(cancellationToken).ConfigureAwait(false);
        if (modes is null) return new();
        return new(RemoteSupportV3Policy.EffectiveMode(modes.Tenant, modes.Device))
        {
            Lifetime = TimeSpan.FromMinutes(modes.RemoteSupportMaximumSessionMinutes),
            ConsentTimeout = TimeSpan.FromSeconds(modes.RemoteSupportConsentTimeoutSeconds),
            ManagedDesktop = RemoteSupportV3ManagedDesktopEnrollment.ReadForClient(modes.ManagedDesktopEnrollmentJson, tenantId, agentId)
        };
    }

    public async Task<DateTimeOffset> GetTimeAsync(CancellationToken cancellationToken)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<OrchestratorDbContext>();
        return await GetDatabaseTimeAsync(db, cancellationToken).ConfigureAwait(false);
    }

    public async Task<RemoteSupportV3Session?> GetAsync(RemoteSupportSessionKey key, CancellationToken cancellationToken)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<OrchestratorDbContext>();
        var row = await V3Rows(db, key).AsNoTracking().SingleOrDefaultAsync(cancellationToken).ConfigureAwait(false);
        return row is null || IsRetainedAuditOnly(row) ? null : ToV3Session(row);
    }

    public async Task<RemoteSupportV3Result> OpenAsync(RemoteSupportV3Session candidate, CancellationToken cancellationToken)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<OrchestratorDbContext>();
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        // Serialize only admission. Owner renewal, input, and media never take this lock.
        await db.Database.ExecuteSqlInterpolatedAsync($"SELECT pg_advisory_xact_lock({V3AdmissionLock})", cancellationToken)
            .ConfigureAwait(false);
        var existing = await FindV3DuplicateAsync(db, candidate, cancellationToken).ConfigureAwait(false);
        if (existing is not null) return existing;
        var now = await GetDatabaseTimeAsync(db, cancellationToken).ConfigureAwait(false);
        if (now >= candidate.ConsentDeadlineUtc) return new(RemoteSupportV3Disposition.Rejected);

        // An expired route can be reacquired while the same session is recoverable.
        var active = await ActiveV3Reservations(db, now).Where(row => row.TargetKind != WindowsTarget)
            .Select(row => row.TenantId)
            .Take(RemoteSupportV3Session.MaximumActiveSessions)
            .ToArrayAsync(cancellationToken).ConfigureAwait(false);
        if (active.Length >= RemoteSupportV3Session.MaximumActiveSessions ||
            active.Count(tenantId => tenantId == candidate.Key.TenantId) >= RemoteSupportV3Session.MaximumActiveSessionsPerTenant)
            return new(RemoteSupportV3Disposition.CapacityReached);

        var row = new RemoteSupportSessionRecord
        {
            Id = candidate.Key.RemoteSupportSessionId,
            TenantId = candidate.Key.TenantId,
            AgentId = candidate.Key.AgentId,
            OpenRequestId = candidate.OpenRequestId,
            ContractVersion = RemoteSupportV3Session.ContractVersion,
            InitiatingOperatorId = candidate.Operator.Subject,
            V3OperatorLoginSession = candidate.Operator.LoginSession,
            TargetKind = candidate.ManagedDesktopEnrollmentId.HasValue
                ? "managed_windows_desktop" : "attended_windows_session",
            TargetWindowsSessionId = candidate.Target.WindowsSessionId,
            V3LogonFingerprint = candidate.Target.LogonFingerprint,
            V3ManagedDesktopEnrollmentId = candidate.ManagedDesktopEnrollmentId,
            TargetInventorySequence = candidate.Target.InventoryGeneration,
            V3RequestReason = candidate.Reason,
            CreatedAtUtc = candidate.CreatedAtUtc,
            ExpiresAtUtc = candidate.ExpiresAtUtc,
            V3ConsentDeadlineUtc = candidate.ConsentDeadlineUtc
        };
        UpdateV3Row(row, candidate);
        var requested = NewAudit(row, 1, "requested", "operator", row.InitiatingOperatorId,
            row.OpenRequestId, "accepted", null, candidate.CreatedAtUtc);
        requested.LifecycleRevision = 1;
        var awaitingConsent = NewAudit(row, 2, candidate.ManagedDesktopEnrollmentId.HasValue
            ? "managed_desktop_authorized" : "awaiting_consent", "system", "remote-support-v3",
            row.OpenRequestId, "accepted", null, candidate.CreatedAtUtc);
        awaitingConsent.RequestId = null;

        db.RemoteSupportSessions.Add(row);
        db.RemoteSupportAuditEvents.AddRange(requested, awaitingConsent);
        try
        {
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            return new(RemoteSupportV3Disposition.Applied, candidate);
        }
        catch (DbUpdateException exception) when (
            DatabaseExceptionClassifier.IsUniqueViolation(exception, V3ActiveTargetConstraint) ||
            DatabaseExceptionClassifier.IsUniqueViolation(exception, OpenRequestConstraint) ||
            DatabaseExceptionClassifier.IsUniqueViolation(exception, "PK_RemoteSupportSessions"))
        {
            await transaction.RollbackAsync(cancellationToken).ConfigureAwait(false);
            db.ChangeTracker.Clear();
            return await FindV3DuplicateAsync(db, candidate, cancellationToken).ConfigureAwait(false) ??
                (DatabaseExceptionClassifier.IsUniqueViolation(exception, V3ActiveTargetConstraint)
                ? new(RemoteSupportV3Disposition.TargetBusy)
                : new(RemoteSupportV3Disposition.Conflict));
        }
    }

    public static IQueryable<RemoteSupportSessionRecord> ActiveV3Reservations(OrchestratorDbContext db, DateTimeOffset now) =>
        db.RemoteSupportSessions.AsNoTracking().Where(row => row.ContractVersion == RemoteSupportV3Session.ContractVersion &&
            row.TerminalAtUtc == null && row.ExpiresAtUtc > now && (row.TargetKind != WindowsTarget || row.V3RouteExpiresAtUtc > now) &&
            (row.V3ReconnectDeadlineUtc == null || row.V3ReconnectDeadlineUtc > now) &&
            (row.State != nameof(RemoteSupportV3State.AwaitingConsent) || row.V3ConsentDeadlineUtc > now) &&
            (row.State != nameof(RemoteSupportV3State.Preparing) ||
                row.V3ConsentDeadlineUtc > now - RemoteSupportV3Session.PreparationAllowance));

    private static async Task<RemoteSupportV3Result?> FindV3DuplicateAsync(OrchestratorDbContext db,
        RemoteSupportV3Session candidate, CancellationToken cancellationToken)
    {
        var existing = await V3Rows(db, candidate.Key).AsNoTracking()
            .SingleOrDefaultAsync(cancellationToken).ConfigureAwait(false);
        if (existing is null) return null;
        if (IsRetainedAuditOnly(existing)) return new(RemoteSupportV3Disposition.Rejected);
        var snapshot = ToV3Session(existing);
        return snapshot.OpenRequestId == candidate.OpenRequestId && snapshot.Operator == candidate.Operator &&
            snapshot.Target == candidate.Target && snapshot.Reason == candidate.Reason &&
            snapshot.ManagedDesktopEnrollmentId == candidate.ManagedDesktopEnrollmentId
            ? new(RemoteSupportV3Disposition.Duplicate, snapshot)
            : new(RemoteSupportV3Disposition.Rejected);
    }

    public async Task<RemoteSupportV3Result> CommitAsync(RemoteSupportV3Commit commit, CancellationToken cancellationToken)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<OrchestratorDbContext>();
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var key = commit.Before.Key;
        var row = await db.RemoteSupportSessions.FromSql($"""
            SELECT * FROM "RemoteSupportSessions"
            WHERE "Id" = {key.RemoteSupportSessionId} AND "TenantId" = {key.TenantId}
                AND "AgentId" = {key.AgentId} AND "ContractVersion" = {RemoteSupportV3Session.ContractVersion}
            FOR UPDATE
            """).SingleOrDefaultAsync(cancellationToken).ConfigureAwait(false);
        if (row is null || row.TargetKind == WindowsTarget)
            return new(RemoteSupportV3Disposition.Missing);
        if (IsRetainedAuditOnly(row) || row.LifecycleRevision != commit.Before.Revision ||
            (commit.ApplyBeforeUtc is { } deadline &&
                await GetDatabaseTimeAsync(db, cancellationToken).ConfigureAwait(false) >= deadline))
            return new(RemoteSupportV3Disposition.Conflict);

        if (commit.AuditEvent is { } auditEvent)
        {
            var previous = await db.RemoteSupportAuditEvents.AsNoTracking()
                .SingleOrDefaultAsync(audit => audit.RemoteSupportSessionId == row.Id && audit.RequestId == commit.RequestId,
                    cancellationToken).ConfigureAwait(false);
            if (previous is not null)
            {
                return previous.EventType == auditEvent && previous.ActorKind == commit.ActorKind && previous.ActorId == commit.ActorId
                    ? new(RemoteSupportV3Disposition.Duplicate, ToV3Session(row))
                    : new(RemoteSupportV3Disposition.Rejected);
            }
        }

        UpdateV3Row(row, commit.After);
        if (commit.AuditEvent is { } committedEvent)
        {
            var audit = NewAudit(row, commit.After.Revision, committedEvent, commit.ActorKind, commit.ActorId,
                commit.RequestId, "committed", commit.After.FailureCode, commit.After.UpdatedAtUtc);
            db.RemoteSupportAuditEvents.Add(audit);
        }

        try
        {
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            return new(RemoteSupportV3Disposition.Applied, commit.After);
        }
        catch (DbUpdateConcurrencyException)
        {
            return new(RemoteSupportV3Disposition.Conflict);
        }
        catch (DbUpdateException exception) when (DatabaseExceptionClassifier.IsUniqueViolation(exception))
        {
            return new(RemoteSupportV3Disposition.Conflict);
        }
    }

    public async Task<RemoteSupportSessionKey?> FindExpiredReservationAsync(
        int tenantId, Guid agentId, int windowsSessionId, DateTimeOffset now, CancellationToken cancellationToken)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<OrchestratorDbContext>();
        var preparationCutoff = now - RemoteSupportV3Session.PreparationAllowance;
        return await db.RemoteSupportSessions.AsNoTracking()
            .Where(row => row.TenantId == tenantId && row.AgentId == agentId && row.TargetWindowsSessionId == windowsSessionId &&
                row.ContractVersion == RemoteSupportV3Session.ContractVersion && row.TerminalAtUtc == null &&
                (row.ExpiresAtUtc <= now || row.V3ReconnectDeadlineUtc <= now || row.V3RouteExpiresAtUtc <= now ||
                    (row.State == nameof(RemoteSupportV3State.AwaitingConsent) && row.V3ConsentDeadlineUtc <= now) ||
                    (row.State == nameof(RemoteSupportV3State.Preparing) && row.V3ConsentDeadlineUtc <= preparationCutoff)))
            .Select(row => new RemoteSupportSessionKey(row.TenantId, row.AgentId, row.Id))
            .SingleOrDefaultAsync(cancellationToken).ConfigureAwait(false);
    }

    private static IQueryable<RemoteSupportSessionRecord> V3Rows(OrchestratorDbContext db, RemoteSupportSessionKey key) =>
        db.RemoteSupportSessions.Where(row => row.Id == key.RemoteSupportSessionId && row.TenantId == key.TenantId &&
            row.AgentId == key.AgentId && row.TargetKind != WindowsTarget && row.ContractVersion == RemoteSupportV3Session.ContractVersion);

    private static bool IsRetainedAuditOnly(RemoteSupportSessionRecord row) =>
        row.TerminalAtUtc.HasValue && row.V3RequestReason is null;

    private static Task<DateTimeOffset> GetDatabaseTimeAsync(OrchestratorDbContext db, CancellationToken cancellationToken) =>
        db.Database.SqlQuery<DateTimeOffset>($"""SELECT clock_timestamp() AS "Value" """).SingleAsync(cancellationToken);

    private static void UpdateV3Row(RemoteSupportSessionRecord row, RemoteSupportV3Session session)
    {
        row.State = session.State.ToString();
        row.LifecycleRevision = session.Revision;
        row.UpdatedAtUtc = session.UpdatedAtUtc;
        row.TerminalAtUtc = session.IsTerminal ? session.UpdatedAtUtc : null;
        row.TerminalReasonCode = session.FailureCode;
        row.V3AgentConnectionId = session.Agent.ConnectionId;
        row.V3AgentConnectionEpoch = session.Agent.ConnectionEpoch;
        row.V3RouteEpoch = session.RouteEpoch;
        row.V3RouteOwner = session.Route?.Owner;
        row.V3RouteExpiresAtUtc = session.Route?.ExpiresAtUtc;
        row.V3ReconnectDeadlineUtc = session.ReconnectDeadlineUtc;
        row.V3ControllerId = session.Controller?.Id;
        row.V3ControllerGranted = session.Controller?.Granted;
        row.V3ControllerExpiresAtUtc = session.Controller?.ExpiresAtUtc;
    }

    private static RemoteSupportV3Session ToV3Session(RemoteSupportSessionRecord row)
    {
        if (row is not
            {
                V3OperatorLoginSession: { } loginSession, V3AgentConnectionId: { } connectionId,
                V3AgentConnectionEpoch: { } agentEpoch, TargetWindowsSessionId: { } windowsSessionId,
                V3LogonFingerprint: { } logonFingerprint, TargetInventorySequence: { } inventoryGeneration,
                V3RequestReason: { } reason, ExpiresAtUtc: { } expiry, V3ConsentDeadlineUtc: { } consentDeadline,
                V3RouteEpoch: { } routeEpoch
            } || !Enum.TryParse<RemoteSupportV3State>(row.State, out var state) || !Enum.IsDefined(state))
        {
            throw new InvalidOperationException("Remote Support V3 lifecycle metadata is incomplete.");
        }

        var route = row is { V3RouteOwner: { } owner, V3RouteExpiresAtUtc: { } routeExpiry }
            ? new RemoteSupportV3Route(owner, routeEpoch, routeExpiry)
            : null;
        var controller = row is { V3ControllerId: { } id, V3ControllerGranted: { } granted, V3ControllerExpiresAtUtc: { } controlExpiry }
            ? new RemoteSupportV3Controller(id, granted, controlExpiry)
            : null;
        return new(
            new(row.TenantId, row.AgentId, row.Id), row.OpenRequestId, new(row.InitiatingOperatorId, loginSession),
            new(connectionId, agentEpoch), new(windowsSessionId, logonFingerprint, ToLong(inventoryGeneration)),
            reason, state, ToLong(row.LifecycleRevision), row.CreatedAtUtc, row.UpdatedAtUtc,
            expiry, consentDeadline, routeEpoch, route, row.V3ReconnectDeadlineUtc, row.TerminalReasonCode, controller)
        {
            ManagedDesktopEnrollmentId = row.V3ManagedDesktopEnrollmentId
        };
    }
}
