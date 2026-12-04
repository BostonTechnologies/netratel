using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using NetRatel.Application.RemoteSupport;
using NetRatel.Shared.Contracts.RemoteSupport;

namespace NetRatel.Infrastructure.Persistence;

/// <summary>
/// PostgreSQL projection and audit adapter for the RemoteSupportSessionActor.
/// It is intentionally registered only behind the actor-facing application
/// contract; HTTP and gRPC adapters do not receive this type.
/// </summary>
public sealed partial class RemoteSupportLifecycleStore(
    IServiceScopeFactory scopeFactory) : IRemoteSupportLifecycleStore, IRemoteSupportV3LifecycleStore
{
    private const string OpenRequestConstraint = "IX_RemoteSupportSessions_TenantId_AgentId_OpenRequestId";

    public async Task<RemoteSupportSessionSnapshot?> LoadAsync(
        RemoteSupportSessionKey session,
        CancellationToken cancellationToken)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<OrchestratorDbContext>();
        var record = await FindAsync(db, session, cancellationToken).ConfigureAwait(false);
        return record is null ? null : ToSnapshot(record);
    }

    public async Task<IReadOnlyList<RemoteSupportAuditEvent>> ReadAuditAsync(
        RemoteSupportSessionKey session,
        long afterAuditSequence,
        CancellationToken cancellationToken)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<OrchestratorDbContext>();
        var records = await db.RemoteSupportAuditEvents
            .AsNoTracking()
            .Where(item => item.RemoteSupportSessionId == session.RemoteSupportSessionId &&
                item.TenantId == session.TenantId && item.AgentId == session.AgentId &&
                item.AuditSequence > afterAuditSequence &&
                item.ContractVersion != RemoteSupportV3Session.ContractVersion)
            .OrderBy(item => item.AuditSequence)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);
        return records.Select(ToContract).ToArray();
    }

    private static Task<RemoteSupportSessionRecord?> FindAsync(
        OrchestratorDbContext db,
        RemoteSupportSessionKey session,
        CancellationToken cancellationToken) =>
        db.RemoteSupportSessions.AsNoTracking().SingleOrDefaultAsync(item =>
            item.Id == session.RemoteSupportSessionId &&
            item.TenantId == session.TenantId &&
            item.AgentId == session.AgentId &&
            item.ContractVersion != RemoteSupportV3Session.ContractVersion,
            cancellationToken);

    private static RemoteSupportAuditEventRecord NewAudit(
        RemoteSupportSessionRecord record,
        long auditSequence,
        string eventType,
        string actorKind,
        string actorId,
        Guid requestId,
        string outcome,
        string? failureCode,
        DateTimeOffset occurredAtUtc) => new()
        {
            Id = Guid.NewGuid(),
            RemoteSupportSessionId = record.Id,
            TenantId = record.TenantId,
            AgentId = record.AgentId,
            ContractVersion = record.ContractVersion,
            AuditSequence = auditSequence,
            LifecycleRevision = record.LifecycleRevision,
            EventType = eventType,
            ActorKind = actorKind,
            ActorId = actorId,
            RequestId = requestId,
            Outcome = outcome,
            FailureCode = failureCode,
            OccurredAtUtc = occurredAtUtc
        };

    private static RemoteSupportSessionSnapshot ToSnapshot(RemoteSupportSessionRecord record) => new(
        record.ContractVersion,
        new(record.TenantId, record.AgentId, record.Id),
        record.OpenRequestId,
        new(record.InitiatingOperatorId),
        new(record.TargetKind, record.TargetWindowsSessionId, record.TargetUserSidHash,
            record.TargetInventorySequence is { } sequence ? checked((ulong)sequence) : null),
        DeserializeCapabilities(record.GrantedCapabilitiesJson),
        record.State,
        ToLong(record.LifecycleRevision),
        record.CreatedAtUtc,
        record.UpdatedAtUtc,
        record.ExpiresAtUtc,
        record.TerminalReasonCode);

    private static RemoteSupportAuditEvent ToContract(RemoteSupportAuditEventRecord record) => new(
        record.ContractVersion,
        new(record.TenantId, record.AgentId, record.RemoteSupportSessionId),
        ToLong(record.AuditSequence),
        record.Id,
        record.EventType,
        record.ActorKind,
        record.ActorId,
        record.RequestId,
        record.Outcome,
        record.FailureCode,
        record.OccurredAtUtc);

    private static IReadOnlyList<string> DeserializeCapabilities(string json) =>
        JsonSerializer.Deserialize<string[]>(json) ?? [];

    private static long ToLong(decimal value) => checked((long)value);

    private static bool IsConcurrentOpenDuplicate(DbUpdateException exception) =>
        DatabaseExceptionClassifier.IsUniqueViolation(exception, OpenRequestConstraint);
}
