using System.Security.Cryptography;
using System.Text;
using Microsoft.EntityFrameworkCore;
using NetRatel.Application.Flows;
using NetRatel.Infrastructure.Persistence;
using NetRatel.Shared.Contracts.Flows;

namespace NetRatel.Infrastructure.Flows;

public sealed partial class FlowPersistenceService : IFlowTemplateService
{
    public Task<FlowDefinitionWriteResult> CreateFromTemplateAsync(int tenantId, FlowCreateFromTemplateRequest request,
        string actorId, CancellationToken cancellationToken = default) => WithDb(async (db, _) =>
    {
        if (tenantId <= 0 || !ValidName(request.Name) || !ValidActor(actorId) || request.CreationId == Guid.Empty)
            return new FlowDefinitionWriteResult(FlowWriteDisposition.Invalid, Code: "flow-name");
        if (!FlowOverhaulTemplates.Descriptors.Any(template => template.Id == request.TemplateId))
            return new(FlowWriteDisposition.Invalid, Code: "flow-template");
        var graph = FlowOverhaulTemplates.CreateDraft(request.TemplateId);
        var validation = graph.SchemaVersion == 1
            ? FlowGraphValidator.ValidateDraft(graph) : FlowGraphV2Validator.ValidateDraft(graph);
        if (!validation.Valid)
            return new(FlowWriteDisposition.Invalid, Code: validation.Issues[0].Code);
        await using var transaction = await BeginAsync(db, cancellationToken).ConfigureAwait(false);
        await TenantLockAsync(db, tenantId, cancellationToken).ConfigureAwait(false);
        if (!await db.Tenants.AnyAsync(row => row.Id == tenantId && row.DeletedAtUtc == null, cancellationToken).ConfigureAwait(false))
            return new(FlowWriteDisposition.NotFound);
        var creationId = request.CreationId is { } nonce
            ? new Guid(SHA256.HashData(Encoding.UTF8.GetBytes(Serialize(new
                { tenantId, actorId, Name = request.Name.Trim(), request.TemplateId, nonce })))[..16])
            : Guid.NewGuid();
        if (request.CreationId is not null)
        {
            var existing = await db.FlowDefinitions.AsNoTracking().SingleOrDefaultAsync(row => row.Id == creationId, cancellationToken);
            if (existing is not null)
                return existing.TenantId == tenantId && existing.DeletedAtUtc is null && existing.Revision == 1 &&
                    existing.Name == request.Name.Trim() && !existing.Enabled && existing.PublishedVersionId is null &&
                    await db.FlowAudits.AnyAsync(audit => audit.TenantId == tenantId && audit.FlowId == creationId &&
                        audit.ActorId == actorId && audit.Operation == "created-from-template", cancellationToken)
                    ? new(FlowWriteDisposition.Stored, Definition(existing)) : new(FlowWriteDisposition.Conflict);
        }
        if (await db.FlowDefinitions.CountAsync(row => row.TenantId == tenantId && row.DeletedAtUtc == null, cancellationToken).ConfigureAwait(false) >= FlowLimits.MaximumFlowsPerTenant)
            return new(FlowWriteDisposition.CapacityExceeded);
        var now = clock.GetUtcNow();
        var row = new FlowDefinitionRecord
        {
            Id = creationId, TenantId = tenantId, Name = request.Name.Trim(), Revision = 1, Enabled = false,
            DraftJson = Serialize(graph), CreatedAtUtc = now, UpdatedAtUtc = now
        };
        db.FlowDefinitions.Add(row); Audit(db, row, actorId, "created-from-template");
        try { await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false); }
        catch (DbUpdateException error) when (request.CreationId is not null &&
            error.InnerException is Npgsql.PostgresException { SqlState: Npgsql.PostgresErrorCodes.UniqueViolation })
        { return new(FlowWriteDisposition.Conflict); }
        if (transaction is not null) await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return new(FlowWriteDisposition.Stored, Definition(row));
    });
}
