using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using AutomationTrace.Contracts;
using Microsoft.EntityFrameworkCore;
using NetRatel.Infrastructure.Flows;
using NetRatel.Infrastructure.Persistence;
using NetRatel.Shared.Contracts.Flows;
using NetRatel.Shared.Contracts.RatelDesk;

namespace NetRatel.Infrastructure.RatelDesk;

/// <summary>Publication and retirement share the Flow tenant lock. Existing actions resolve immutable pins even after retirement.</summary>
public sealed class IncidentReportLibrary(OrchestratorDbContext db, TimeProvider clock)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public async Task<IncidentReportSummary[]> ListAsync(int tenant, CancellationToken ct)
    {
        var rows = await db.Set<IncidentReportRecord>().AsNoTracking().Where(x => x.TenantId == tenant)
            .OrderBy(x => x.Name).ThenBy(x => x.Id).Take(FlowLimits.MaximumFlowsPerTenant)
            .Select(x => new IncidentReportRecord { Id = x.Id, Name = x.Name, SourceKind = x.SourceKind, Version = x.Version,
                PublishedRevision = x.PublishedRevision, PublishedPin = x.PublishedPin, Retired = x.Retired }).ToArrayAsync(ct);
        return rows.Select(Summary).ToArray();
    }

    public async Task<IncidentReportDocument> GetAsync(int tenant, Guid id, int? revision, CancellationToken ct)
    {
        var row = await db.Set<IncidentReportRecord>().AsNoTracking()
            .SingleOrDefaultAsync(x => x.TenantId == tenant && x.Id == id, ct) ?? throw new KeyNotFoundException();
        if (revision is null) return Document(row);
        var snapshot = await db.Set<IncidentReportRevisionRecord>().AsNoTracking()
            .SingleOrDefaultAsync(x => x.TenantId == tenant && x.Id == id && x.Revision == revision, ct) ?? throw new KeyNotFoundException();
        var definition = Parse(snapshot.DefinitionJson);
        var pin = Pin(id, revision.Value, definition);
        if (pin != JsonSerializer.Deserialize<IncidentPresentationReference>(snapshot.PinJson, Json))
            throw new InvalidDataException("report-integrity");
        return new(Summary(row) with { Name = snapshot.Name, PublishedRevision = revision.Value, Published = pin }, definition);
    }

    public async Task<IncidentReportDefinition> ResolveAsync(int tenant, IncidentPresentationReference reference, bool publishing, CancellationToken ct)
    {
        if (!FlowGraphValidator.ValidIncidentPresentation(reference) || reference.Mode != AuthoredIncidentContract.Mode)
            throw new ArgumentException("invalid-report-pin");
        var document = await GetAsync(tenant, Guid.ParseExact(reference.TemplateId.Split(':')[1], "D"),
            int.Parse(reference.Revision, CultureInfo.InvariantCulture), ct);
        if (publishing && document.Summary.Retired || reference != document.Summary.Published)
            throw new InvalidOperationException("incident-presentation-selection-stale");
        return document.Definition;
    }

    public async Task<string[]> DependenciesAsync(int tenant, Guid id, CancellationToken ct)
    {
        var report = await GetAsync(tenant, id, null, ct);
        var key = $"{report.Summary.SourceKind}:{id:D}";
        var active = await (from flow in db.FlowDefinitions.AsNoTracking()
            join version in db.FlowVersions on flow.PublishedVersionId equals version.Id
            where flow.TenantId == tenant && version.TenantId == tenant && flow.DeletedAtUtc == null &&
                version.FlowId == flow.Id && version.GraphJson.Contains(key)
            orderby flow.Name select new { flow.Name, version.GraphJson }).Take(FlowLimits.MaximumFlowsPerTenant).ToArrayAsync(ct);
        return active.Where(row => FlowGraphValidator.ActionTargets(JsonSerializer.Deserialize<FlowGraphDto>(row.GraphJson,
            FlowPersistenceService.Json)!).Any(action => action.IncidentPresentation is { Mode: AuthoredIncidentContract.Mode } pin &&
                pin.TemplateId == key)).Select(row => row.Name).ToArray();
    }

    public async Task<IncidentReportDocument> SaveAsync(int tenant, SaveIncidentReport request, string actor, CancellationToken ct)
    {
        if (!FlowGraphValidator.IsBoundedText(request.Name, 120) || request.Definition is null ||
            IncidentReportRenderer.Validate(request.Definition).Count != 0) throw new ArgumentException("invalid-report");
        await using var tx = db.Database.IsRelational() ? await db.Database.BeginTransactionAsync(ct) : null;
        await FlowTenantTransactionLock.AcquireAsync(db, tenant, ct);
        IncidentReportRecord row;
        if (request.Id is { } id)
        {
            row = await EditableAsync(tenant, id, request.ExpectedVersion, ct);
            if (row.SourceKind != request.Definition.SourceKind) throw new ArgumentException("report-source-conflict");
        }
        else
        {
            if (request.ExpectedVersion != 0) throw new DbUpdateConcurrencyException();
            if (await db.Set<IncidentReportRecord>().CountAsync(x => x.TenantId == tenant, ct) >= FlowLimits.MaximumFlowsPerTenant)
                throw new InvalidOperationException("report-capacity");
            row = new() { Id = Guid.NewGuid(), TenantId = tenant, SourceKind = request.Definition.SourceKind };
            db.Add(row);
        }
        row.Name = request.Name.Trim();
        row.DraftJson = JsonSerializer.Serialize(request.Definition, Json);
        Touch(row, actor);
        await db.SaveChangesAsync(ct);
        if (tx is not null) await tx.CommitAsync(ct);
        return Document(row);
    }

    public async Task<IncidentReportDocument> ChangeAsync(int tenant, Guid id, long expectedVersion, bool retire,
        string actor, CancellationToken ct)
    {
        await using var tx = db.Database.IsRelational() ? await db.Database.BeginTransactionAsync(ct) : null;
        await FlowTenantTransactionLock.AcquireAsync(db, tenant, ct);
        var row = await EditableAsync(tenant, id, expectedVersion, ct);
        Touch(row, actor);
        if (retire) row.Retired = true;
        else
        {
            var definition = Parse(row.DraftJson);
            if (IncidentReportRenderer.Validate(definition).Count != 0) throw new ArgumentException("invalid-report");
            if (row.PublishedRevision >= FlowLimits.MaximumVersionsPerFlow) throw new InvalidOperationException("report-capacity");
            row.PublishedPin = JsonSerializer.Serialize(Pin(id, ++row.PublishedRevision, definition), Json);
            db.Add(new IncidentReportRevisionRecord
            {
                Id = id, TenantId = tenant, Revision = row.PublishedRevision, DefinitionJson = row.DraftJson,
                PinJson = row.PublishedPin, Name = row.Name, PublishedAtUtc = row.ModifiedAtUtc, PublishedBy = actor
            });
        }
        await db.SaveChangesAsync(ct);
        if (tx is not null) await tx.CommitAsync(ct);
        return Document(row);
    }

    private async Task<IncidentReportRecord> EditableAsync(int tenant, Guid id, long expected, CancellationToken ct)
    {
        var row = await db.Set<IncidentReportRecord>().AsTracking()
            .SingleOrDefaultAsync(x => x.TenantId == tenant && x.Id == id, ct) ?? throw new KeyNotFoundException();
        if (row.Retired || row.Version != expected) throw new DbUpdateConcurrencyException();
        return row;
    }

    private void Touch(IncidentReportRecord row, string actor)
    {
        row.Version++;
        row.ModifiedAtUtc = clock.GetUtcNow();
        row.ModifiedBy = actor;
    }

    private static IncidentReportSummary Summary(IncidentReportRecord row) => new(row.Id, row.Name, row.SourceKind,
        row.Version, row.PublishedRevision, row.PublishedPin is null ? null :
            JsonSerializer.Deserialize<IncidentPresentationReference>(row.PublishedPin, Json), row.Retired);
    private static IncidentReportDocument Document(IncidentReportRecord row) => new(Summary(row), Parse(row.DraftJson));
    private static IncidentReportDefinition Parse(string value) =>
        JsonSerializer.Deserialize<IncidentReportDefinition>(value, Json) ?? throw new InvalidDataException("invalid-report");
    private static IncidentPresentationReference Pin(Guid id, int revision, IncidentReportDefinition definition) =>
        new(AuthoredIncidentContract.Mode, $"{definition.SourceKind}:{id:D}", revision.ToString(CultureInfo.InvariantCulture),
            AutomationTraceContract.AlertContextVersion, Digest(JsonSerializer.SerializeToUtf8Bytes(definition, Json)),
            Digest(JsonSerializer.SerializeToUtf8Bytes(new { definition.SchemaVersion, definition.PrimaryHtml, definition.StaffHtml }, Json)));
    private static string Digest(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));
}
