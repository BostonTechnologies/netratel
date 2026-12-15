using System.Data;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using NetRatel.Application.Flows;
using NetRatel.Application.Netclaw;
using NetRatel.Shared.Contracts.Netclaw;
using NetRatel.Application.RatelDesk;
using NetRatel.Infrastructure.Persistence;
using NetRatel.Shared.Contracts.Flows;
using NetRatel.Shared.Contracts.Monitoring;

namespace NetRatel.Infrastructure.Flows;

/// <summary>Operation-scoped contexts and transaction/lease fences own durability; no browser or library model is stored.</summary>
public sealed partial class FlowPersistenceService(IServiceScopeFactory scopes, TimeProvider clock) : IFlowDefinitionService, IFlowEventIngress, IFlowExecutionStore, IFlowNodeExecutionStore, IFlowReceiverEvidenceStore, IFlowSourceIdentityResolver
{
    // PostgreSQL stores microseconds; normalize before returning lease timestamps that are compared
    // with a fresh scoped read during receipt commits.
    private DateTimeOffset Now => new(clock.GetUtcNow().UtcTicks / 10 * 10, TimeSpan.Zero);
    internal static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private static string Serialize<T>(T value) => JsonSerializer.Serialize(value, Json);
    private static T Parse<T>(string value) => JsonSerializer.Deserialize<T>(value, Json) ?? throw new InvalidOperationException("flow-state-invalid");
    private async Task<T> WithDb<T>(Func<OrchestratorDbContext, IServiceProvider, Task<T>> action)
    { await using var scope = scopes.CreateAsyncScope(); return await action(scope.ServiceProvider.GetRequiredService<OrchestratorDbContext>(), scope.ServiceProvider).ConfigureAwait(false); }

    public Task<IReadOnlyList<FlowDefinitionDto>> ListAsync(int tenantId, CancellationToken ct = default) => WithDb<IReadOnlyList<FlowDefinitionDto>>(async (db, _) =>
    {
        var rows = await db.FlowDefinitions.AsNoTracking().Where(row => row.TenantId == tenantId && row.DeletedAtUtc == null).OrderBy(row => row.Name).ThenBy(row => row.Id).Take(FlowLimits.MaximumFlowsPerTenant).ToListAsync(ct).ConfigureAwait(false);
        var latest = await db.FlowRuns.AsNoTracking().Where(row => row.TenantId == tenantId).GroupBy(row => row.FlowId)
            .Select(group => group.OrderByDescending(row => row.CreatedAtUtc).ThenByDescending(row => row.Id).First()).ToListAsync(ct).ConfigureAwait(false);
        return rows.Select(row => Definition(row, latest.FirstOrDefault(run => run.FlowId == row.Id))).ToArray();
    });
    public Task<FlowDefinitionDto?> GetAsync(int tenantId, Guid flowId, CancellationToken ct = default) => WithDb<FlowDefinitionDto?>(async (db, _) =>
    {
        var row = await db.FlowDefinitions.AsNoTracking().SingleOrDefaultAsync(row => row.TenantId == tenantId && row.Id == flowId && row.DeletedAtUtc == null, ct).ConfigureAwait(false);
        if (row is null) return null;
        var run = await db.FlowRuns.AsNoTracking().Where(run => run.TenantId == tenantId && run.FlowId == flowId).OrderByDescending(run => run.CreatedAtUtc).ThenByDescending(run => run.Id).FirstOrDefaultAsync(ct).ConfigureAwait(false);
        var pins = await LegacyIncidentPinsAsync(db, row, ct).ConfigureAwait(false);
        return Definition(row, run) with
        {
            LegacyIncidentBindings = pins.Count == 0 ? null : pins.Select(pin =>
                new FlowLegacyIncidentBinding(pin.Key.ActionId, pin.Key.ConnectorId, pin.Value!.Value)).ToArray()
        };
    });

    public Task<FlowDefinitionWriteResult> CreateAsync(int tenantId, FlowCreateRequest request, string actorId, CancellationToken ct = default) => WithDb(async (db, _) =>
    {
        if (!ValidName(request.Name) || !ValidActor(actorId) || tenantId <= 0) return new FlowDefinitionWriteResult(FlowWriteDisposition.Invalid, Code: "flow-name");
        await using var transaction = await BeginAsync(db, ct).ConfigureAwait(false); await TenantLockAsync(db, tenantId, ct).ConfigureAwait(false);
        if (!await db.Tenants.AnyAsync(row => row.Id == tenantId, ct).ConfigureAwait(false)) return new(FlowWriteDisposition.NotFound);
        if (await db.FlowDefinitions.CountAsync(row => row.TenantId == tenantId && row.DeletedAtUtc == null, ct).ConfigureAwait(false) >= FlowLimits.MaximumFlowsPerTenant) return new(FlowWriteDisposition.CapacityExceeded);
        var now = clock.GetUtcNow(); var row = new FlowDefinitionRecord { Id = Guid.NewGuid(), TenantId = tenantId, Name = request.Name.Trim(), Revision = 1, Enabled = true,
            DraftJson = Serialize(request.UseTemplate ? FlowGraphTemplates.IncidentFromAlert() : new FlowGraphDto(1, [], [], new())), CreatedAtUtc = now, UpdatedAtUtc = now, EnabledSinceUtc = await ActivationNowAsync(db, ct).ConfigureAwait(false) };
        db.FlowDefinitions.Add(row); Audit(db, row, actorId, "created"); await db.SaveChangesAsync(ct).ConfigureAwait(false); if (transaction is not null) await transaction.CommitAsync(ct).ConfigureAwait(false);
        return new(FlowWriteDisposition.Stored, Definition(row));
    });

    public async Task<FlowDefinitionWriteResult> SaveDraftAsync(int tenantId, Guid flowId, FlowSaveDraftRequest request, string actorId, CancellationToken ct = default)
    {
        if (request.Graph is null) return new(FlowWriteDisposition.Invalid, Code: "graph-schema");
        var validation = request.Graph.SchemaVersion == FlowGraphV2Limits.SchemaVersion
            ? FlowGraphV2Validator.ValidateDraft(request.Graph) : FlowGraphValidator.ValidateDraft(request.Graph);
        if (!ValidName(request.Name) || !validation.Valid) return new FlowDefinitionWriteResult(FlowWriteDisposition.Invalid, Code: validation.Issues.FirstOrDefault()?.Code ?? "flow-name");
        if (await ResolveFlowPromptsAsync(tenantId, request.Graph, false, ct) is null) return new(FlowWriteDisposition.Invalid, Code: "ai-prompt-unavailable");
        var draft = request.Graph with { Nodes = request.Graph.Nodes.Select(node => node.AiSettings is { } settings
            ? node with { AiSettings = settings with { PinnedPrompts = null } } : node).Select(node =>
                node.ExecutionAction is { } action ? node with { ExecutionAction = action with { PinnedSnapshotReference = null } } : node).ToArray() };
        return await MutateAsync(tenantId, flowId, request.ExpectedRevision, actorId, "draft-saved", row =>
        {
            var previous = Parse<FlowGraphDto>(row.DraftJson);
            var name = request.Name.Trim();
            var identity = FlowGraphSerialization.DraftIdentity(name, draft);
            var previousIdentity = FlowGraphSerialization.DraftIdentity(row.Name, previous);
            if (identity == previousIdentity) return false;
            if (row.PublishedDraftIdentity == previousIdentity && FlowGraphSerialization.SameExecution(previous, draft))
                row.PublishedDraftIdentity = identity;
            row.Name = name;
            row.DraftJson = Serialize(draft);
            return true;
        }, ct,
            row => Parse<FlowGraphDto>(row.DraftJson).SchemaVersion > request.Graph.SchemaVersion ? "graph-schema-downgrade" : null);
    }
    public Task<FlowDefinitionWriteResult> SetEnabledAsync(int tenantId, Guid flowId, FlowEnabledRequest request, string actorId, CancellationToken ct = default) =>
        MutateAsync(tenantId, flowId, request.ExpectedRevision, actorId, request.Enabled ? "enabled" : "disabled", row => { row.Enabled = request.Enabled; return true; }, ct);

    private Task<FlowDefinitionWriteResult> MutateAsync(int tenantId, Guid flowId, long expected, string actorId, string operation, Func<FlowDefinitionRecord, bool> change, CancellationToken ct, Func<FlowDefinitionRecord, string?>? validate = null) => WithDb(async (db, _) =>
    {
        if (expected < 1 || !ValidActor(actorId)) return new FlowDefinitionWriteResult(FlowWriteDisposition.Invalid);
        await using var transaction = await BeginAsync(db, ct).ConfigureAwait(false); await TenantLockAsync(db, tenantId, ct).ConfigureAwait(false);
        var row = db.Database.IsNpgsql()
            ? await db.FlowDefinitions.FromSqlInterpolated($"SELECT * FROM \"FlowDefinitions\" WHERE \"TenantId\" = {tenantId} AND \"Id\" = {flowId} FOR UPDATE").SingleOrDefaultAsync(ct).ConfigureAwait(false)
            : await db.FlowDefinitions.SingleOrDefaultAsync(row => row.TenantId == tenantId && row.Id == flowId && row.DeletedAtUtc == null, ct).ConfigureAwait(false);
        if (row is null || row.DeletedAtUtc is not null) return new(FlowWriteDisposition.NotFound);
        if (row.Revision != expected)
            return new(FlowWriteDisposition.Conflict, Code: "flow-revision-conflict") { Issue = DraftRevisionConflict(expected, row.Revision) };
        if (validate?.Invoke(row) is { } rejected) return new(FlowWriteDisposition.Invalid, Code: rejected);
        var reenabled = operation == "enabled" && !row.Enabled;
        if (!change(row)) return new(FlowWriteDisposition.Stored, Definition(row));
        if (reenabled && row.Enabled) row.EnabledSinceUtc = await ActivationNowAsync(db, ct).ConfigureAwait(false);
        row.Revision = checked(row.Revision + 1); row.UpdatedAtUtc = clock.GetUtcNow(); Audit(db, row, actorId, operation);
        try { await db.SaveChangesAsync(ct).ConfigureAwait(false); } catch (DbUpdateConcurrencyException) { return new(FlowWriteDisposition.Conflict, Code: "flow-revision-conflict"); }
        if (transaction is not null) await transaction.CommitAsync(ct).ConfigureAwait(false); return new(FlowWriteDisposition.Stored, Definition(row));
    });

    public Task<FlowDefinitionWriteResult> CloneAsync(int tenantId, Guid flowId, FlowCloneRequest request, string actorId, CancellationToken ct = default) => WithDb(async (db, _) =>
    {
        if (!ValidName(request.Name) || !ValidActor(actorId)) return new FlowDefinitionWriteResult(FlowWriteDisposition.Invalid);
        await using var transaction = await BeginAsync(db, ct).ConfigureAwait(false); await TenantLockAsync(db, tenantId, ct).ConfigureAwait(false);
        var source = await db.FlowDefinitions.AsNoTracking().SingleOrDefaultAsync(row => row.TenantId == tenantId && row.Id == flowId && row.DeletedAtUtc == null, ct).ConfigureAwait(false);
        if (source is null) return new(FlowWriteDisposition.NotFound); if (source.Revision != request.ExpectedRevision) return new(FlowWriteDisposition.Conflict);
        if (await db.FlowDefinitions.CountAsync(row => row.TenantId == tenantId && row.DeletedAtUtc == null, ct).ConfigureAwait(false) >= FlowLimits.MaximumFlowsPerTenant) return new(FlowWriteDisposition.CapacityExceeded);
        var graph = Parse<FlowGraphDto>(source.DraftJson); var ids = graph.Nodes.ToDictionary(node => node.Id, _ => Guid.NewGuid());
        graph = graph.SchemaVersion == FlowGraphV2Limits.SchemaVersion ? FlowGraphDraftClone.SchemaTwo(graph) :
            graph with { Nodes = graph.Nodes.Select(node => node with { Id = ids[node.Id],
                Actions = node.Actions?.Select(action => action with { Id = Guid.NewGuid() }).ToArray() }).ToArray(),
            Edges = graph.Edges.Select(edge => edge with { SourceNodeId = ids[edge.SourceNodeId], TargetNodeId = ids[edge.TargetNodeId] }).ToArray() };
        var now = clock.GetUtcNow(); var row = new FlowDefinitionRecord { Id = Guid.NewGuid(), TenantId = tenantId, Name = request.Name.Trim(), Revision = 1, Enabled = false,
            DraftJson = Serialize(graph), CreatedAtUtc = now, UpdatedAtUtc = now };
        db.FlowDefinitions.Add(row); Audit(db, row, actorId, "cloned"); await db.SaveChangesAsync(ct).ConfigureAwait(false); if (transaction is not null) await transaction.CommitAsync(ct).ConfigureAwait(false);
        return new(FlowWriteDisposition.Stored, Definition(row));
    });

    public Task<FlowPublishResult> PublishAsync(int tenantId, Guid flowId, FlowPublishRequest request, FlowExecutionAuthorityDto authority, CancellationToken ct = default) => WithDb(async (db, provider) =>
    {
        if (!FlowContractValidation.ValidAuthority(authority)) return new FlowPublishResult(FlowWriteDisposition.Invalid, Code: "flow-authority");
        await using var transaction = await BeginAsync(db, ct).ConfigureAwait(false); await TenantLockAsync(db, tenantId, ct).ConfigureAwait(false);
        var row = db.Database.IsNpgsql()
            ? await db.FlowDefinitions.FromSqlInterpolated($"SELECT * FROM \"FlowDefinitions\" WHERE \"TenantId\" = {tenantId} AND \"Id\" = {flowId} FOR UPDATE").SingleOrDefaultAsync(ct).ConfigureAwait(false)
            : await db.FlowDefinitions.SingleOrDefaultAsync(row => row.TenantId == tenantId && row.Id == flowId && row.DeletedAtUtc == null, ct).ConfigureAwait(false);
        if (row is null || row.DeletedAtUtc is not null) return new(FlowWriteDisposition.NotFound);
        if (request.ExpectedPublishedVersionNumber is { } publication && row.PublishedVersionNumber != publication)
            return new(FlowWriteDisposition.Conflict, Code: "active-flow-version-conflict")
            {
                Issue = new("active-flow-version-conflict") { ExpectedRevision = publication, CurrentRevision = row.PublishedVersionNumber }
            };
        if (row.Revision != request.ExpectedRevision)
            return new(FlowWriteDisposition.Conflict, Code: "flow-revision-conflict") { Issue = DraftRevisionConflict(request.ExpectedRevision, row.Revision) };
        var graph = Parse<FlowGraphDto>(row.DraftJson);
        var sourceDraftIdentity = FlowGraphSerialization.DraftIdentity(row.Name, graph);
        if (graph.SchemaVersion == FlowGraphV2Limits.SchemaVersion)
            return await PublishSchemaTwoAsync(db, provider, row, graph, sourceDraftIdentity, authority, transaction, ct).ConfigureAwait(false);
        var validation = FlowGraphValidator.ValidateComplete(graph);
        if (!validation.Valid) return new(FlowWriteDisposition.Invalid, Code: validation.Issues[0].Code) { Issue = validation.Issues[0] };
        await LockIncidentRoutesAsync(db, tenantId, graph, ct);
        var draft = graph;
        var routes = await PrepareConnectorRoutesAsync(db, provider, row, graph, authority, ct);
        if (routes.Issue is { } issue) return new(routes.Disposition, Code: issue.Code) { Issue = issue };
        graph = routes.Graph!;
        graph = await ResolveFlowPromptsAsync(tenantId, graph, true, ct).ConfigureAwait(false);
        if (graph is null) return new(FlowWriteDisposition.Invalid, Code: "ai-prompt-unavailable");
        if (!FlowGraphValidator.ValidatePublished(graph).Valid) return new(FlowWriteDisposition.Invalid, Code: "published-graph");
        if (!await CanActivateForMonitoringAsync(db, provider, row, graph, authority, ct).ConfigureAwait(false))
            return new(FlowWriteDisposition.ConnectorDenied, Code: "monitoring-dependent-route-unavailable");
        if (await ReusePublishedVersionAsync(db, row, draft, graph, sourceDraftIdentity, authority.PrincipalId, transaction, ct).ConfigureAwait(false) is { } reused)
            return reused;
        if (row.PublishedVersionNumber >= FlowLimits.MaximumVersionsPerFlow) return new(FlowWriteDisposition.CapacityExceeded);
        var json = Serialize(graph); var version = new FlowVersionRecord { Id = Guid.NewGuid(), FlowId = flowId, TenantId = tenantId, VersionNumber = row.PublishedVersionNumber + 1,
            GraphJson = json, ConfigurationHash = FlowContractValidation.Hash(Encoding.UTF8.GetBytes(json)), PublishedBy = authority.PrincipalId,
            PublishedAtUtc = clock.GetUtcNow(), SourceDraftRevision = row.Revision, SourceDraftIdentity = sourceDraftIdentity };
        db.FlowVersions.Add(version); SetPublishedVersion(row, version);
        StabilizeIncidentDraft(row, draft);
        Audit(db, row, authority.PrincipalId, "version-published"); await db.SaveChangesAsync(ct).ConfigureAwait(false); if (transaction is not null) await transaction.CommitAsync(ct).ConfigureAwait(false);
        return new(FlowWriteDisposition.Stored, PublicationReceipt(Version(version), version.SourceDraftRevision, sourceDraftIdentity));
    });

    private static async Task<(NetRatel.Shared.Contracts.RatelDesk.RatelDeskSupportGroup? Group, string? Error)>
        ValidateSupportGroupAsync(IServiceProvider services, int tenantId, FlowActionTargetDto action,
            long connectorRevision, FlowExecutionAuthorityDto authority, CancellationToken ct)
    {
        if (action.SupportGroup is not { } group) return (null, null);
        var result = await services.GetRequiredService<NetRatel.Infrastructure.RatelDesk.RatelDeskSupportGroupService>()
            .SearchAsync(tenantId, action.ConnectorId!.Value, connectorRevision, authority, null, group.Id, 1, ct);
        return result.Status == NetRatel.Shared.Contracts.RatelDesk.RatelDeskSupportGroupStatus.Available
            ? (result.Groups.SingleOrDefault(), result.Groups.Count == 1 ? null : "queue-not-authorized")
            : (null, result.Code);
    }

    private static async Task<string?> ValidateIncidentPresentationAsync(IServiceProvider services, int tenantId,
        FlowActionTargetDto action, IReadOnlyList<string> sources, CancellationToken ct)
    {
        if (action.IncidentPresentation is null) return null;
        try
        {
            var client = services.GetRequiredService<NetRatel.Infrastructure.RatelDesk.RatelDeskIncidentTemplateClient>();
            if (action.IncidentPresentation.Mode == AutomationTrace.Contracts.AuthoredIncidentContract.Mode)
                await client.ValidateAuthoredAsync(tenantId, action.ConnectorId!.Value, action.IncidentPresentation, sources,
                    services.GetRequiredService<NetRatel.Infrastructure.RatelDesk.IncidentReportLibrary>(), ct);
            else
                await client.ValidateSelectionAsync(tenantId, action.ConnectorId!.Value, action.IncidentPresentation, sources, ct);
            return null;
        }
        catch (InvalidOperationException error) when (error.Message is "incident-presentation-upgrade-rateldesk-v4" or "incident-presentation-source-incompatible")
        { return error.Message; }
        catch (KeyNotFoundException) when (action.IncidentPresentation.Mode == AutomationTrace.Contracts.AuthoredIncidentContract.Mode)
        { return "template-revision-conflict"; }
        catch (InvalidOperationException error) when (error.Message is "incident-presentation-selection-stale" or "standard-presentation-revision-changed")
        { return "template-revision-conflict"; }
        catch (UnauthorizedAccessException) { return "connector-current-authority-denied"; }
        catch (Exception error) when (error is InvalidOperationException or ArgumentException or KeyNotFoundException or
            NetRatel.Shared.SystemPairing.PairingException or IOException or HttpRequestException)
        { return "incident-presentation-incompatible-or-unavailable"; }
    }

    public Task<IReadOnlyList<FlowVersionDto>> GetVersionsAsync(int tenantId, Guid flowId, CancellationToken ct = default) => WithDb<IReadOnlyList<FlowVersionDto>>(async (db, _) =>
        (await db.FlowVersions.AsNoTracking().Where(row => row.TenantId == tenantId && row.FlowId == flowId).OrderByDescending(row => row.VersionNumber).Take(FlowLimits.MaximumVersionsPerFlow).ToListAsync(ct).ConfigureAwait(false)).Select(Version).ToArray());
    public Task<IReadOnlyList<FlowRunSummaryDto>> GetRunsAsync(int tenantId, Guid flowId, CancellationToken ct = default) => WithDb<IReadOnlyList<FlowRunSummaryDto>>(async (db, _) =>
        (await db.FlowRuns.AsNoTracking().Where(row => row.TenantId == tenantId && row.FlowId == flowId).OrderByDescending(row => row.CreatedAtUtc).Take(FlowLimits.MaximumHistoryRows).ToListAsync(ct).ConfigureAwait(false)).Select(Summary).ToArray());
    public Task<FlowVersionDto?> GetVersionAsync(int tenantId, Guid versionId, CancellationToken ct = default) => WithDb<FlowVersionDto?>(async (db, _) =>
    {
        var row = await db.FlowVersions.AsNoTracking().SingleOrDefaultAsync(row => row.TenantId == tenantId && row.Id == versionId, ct).ConfigureAwait(false);
        if (row is null) return null;
        var deletedAt = await db.FlowDefinitions.Where(definition => definition.TenantId == tenantId && definition.Id == row.FlowId)
            .Select(definition => definition.DeletedAtUtc).SingleOrDefaultAsync(ct).ConfigureAwait(false);
        return Version(row) with { FlowDeletedAtUtc = deletedAt };
    });
    public Task<FlowRunDetailDto?> GetRunByIdAsync(int tenantId, Guid runId, CancellationToken ct = default) => WithDb<FlowRunDetailDto?>((db, _) => ReadRunAsync(db, tenantId, null, runId, ct));
    public Task<FlowRunDetailDto?> GetRunAsync(int tenantId, Guid flowId, Guid runId, CancellationToken ct = default) => WithDb<FlowRunDetailDto?>(async (db, _) =>
        await ReadRunAsync(db, tenantId, flowId, runId, ct).ConfigureAwait(false));
    private static async Task<FlowRunDetailDto?> ReadRunAsync(OrchestratorDbContext db, int tenantId, Guid? flowId, Guid runId, CancellationToken ct)
    {
        var row = await db.FlowRuns.AsNoTracking().SingleOrDefaultAsync(row => row.TenantId == tenantId && (flowId == null || row.FlowId == flowId) && row.Id == runId, ct).ConfigureAwait(false);
        if (row is null) return null;
        var actions = await db.FlowActions.AsNoTracking().Where(action => action.TenantId == tenantId && action.RunId == runId).ToListAsync(ct).ConfigureAwait(false);
        var version = await db.FlowVersions.AsNoTracking().SingleAsync(version => version.TenantId == tenantId && version.Id == row.FlowVersionId, ct).ConfigureAwait(false);
        var targets = FlowGraphValidator.ActionTargets(Parse<FlowGraphDto>(version.GraphJson)).ToDictionary(target => target.Id);
        var original = Parse<FlowEventEnvelope>(row.EventJson);
        var checkpoint = row.ContinuationJson is null ? null : Parse<FlowContinuationDto>(row.ContinuationJson).Node;
        var recovery = await db.Set<IncidentDeliveryResolutionRecord>().AsNoTracking()
            .Where(entry => entry.TenantId == tenantId && entry.RunId == runId)
            .GroupBy(entry => entry.NodeId).Select(group => group.OrderByDescending(entry => entry.Id).First())
            .ToDictionaryAsync(entry => entry.NodeId, ct).ConfigureAwait(false);
        var namedActions = targets.Values.Where(target => target.SupportGroup is not null).Select(target => target.Id).ToArray();
        Dictionary<Guid, string?> accepted = namedActions.Length == 0 ? [] : await db.Set<FlowReceiverEvidenceRecord>().AsNoTracking()
            .Where(evidence => evidence.TenantId == tenantId && evidence.RunId == runId &&
                namedActions.Contains(evidence.NodeId) && evidence.FullReceiptJson != null)
            .ToDictionaryAsync(evidence => evidence.NodeId,
                evidence => Parse<RatelDeskVerifiedReceipt>(evidence.FullReceiptJson!).AssignedSupportGroupId, ct).ConfigureAwait(false);
        return new(Summary(row), original.Data, actions.Select(action => new FlowActionSummaryDto(action.NodeId, action.IdempotencyKey, action.Status, action.Attempts,
            action.ConnectorRevision, action.Code, action.ReceiptJson is null ? null : Parse<FlowActionReceiptDto>(action.ReceiptJson) with
            { AcceptedSupportGroupId = accepted.GetValueOrDefault(action.NodeId) })
            { Kind = targets.GetValueOrDefault(action.NodeId)?.Kind ?? FlowActionKind.RatelDeskIncident,
                Name = targets.GetValueOrDefault(action.NodeId)?.Name,
                IntendedSupportGroup = targets.GetValueOrDefault(action.NodeId)?.SupportGroup,
                IncidentRecovery = recovery.TryGetValue(action.NodeId, out var entry) ? RecoveryProjection(entry) : null,
                AiResult = action.AiResultJson is null ? null : Parse<FlowAiResultDto>(action.AiResultJson),
                AiFailureBehavior = targets.GetValueOrDefault(action.NodeId)?.Kind == FlowActionKind.NetclawInvestigation
                    ? Parse<FlowGraphDto>(version.GraphJson).Nodes.SingleOrDefault(node => node.Id == action.NodeId)?.AiSettings?.FailureBehavior ?? FlowAiFailureBehavior.ContinueWithAlert : null }).ToArray())
        { FlowDeletedAtUtc = await db.FlowDefinitions.Where(definition => definition.TenantId == tenantId && definition.Id == row.FlowId)
                .Select(definition => definition.DeletedAtUtc).SingleOrDefaultAsync(ct).ConfigureAwait(false),
            ExecutionEvent = original.ExecutionEvent, SourceEventIds = original.SourceEventIds,
            SourceEventIdsTruncated = original.SourceEventIdsTruncated, Trace = checkpoint?.Trace };
    }

    private static FlowActionRecoveryDto RecoveryProjection(IncidentDeliveryResolutionRecord entry)
    {
        var receipt = entry.ReceiptJson is null ? null : Parse<RatelDeskVerifiedReceipt>(entry.ReceiptJson);
        return new(entry.Resolution, entry.Code, entry.PreviousAttempts + entry.PostAttempts,
            receipt is null ? null : new(receipt.IncidentId, receipt.TrackingId, receipt.PresentationReceipt?.PublicLink)
            { AcceptedSupportGroupId = receipt.AssignedSupportGroupId });
    }

    public Task<FlowIngressResult> EnqueueAsync(FlowEventEnvelope input, CancellationToken ct = default) => WithDb(async (db, _) =>
    {
        if (input.ExecutionEvent is not null || !FlowContractValidation.ValidEnvelope(input)) return new FlowIngressResult(FlowIngressDisposition.Invalid, Code: "flow-event");
        var json = Serialize(input); var fingerprint = FlowContractValidation.Hash(Encoding.UTF8.GetBytes(json));
        await using var transaction = await BeginAsync(db, ct).ConfigureAwait(false); await TenantLockAsync(db, input.TenantId, ct).ConfigureAwait(false);
        var existing = await db.FlowRuns.AsNoTracking().SingleOrDefaultAsync(row => row.TenantId == input.TenantId && row.EventId == input.EventId && row.FlowVersionId == input.FlowVersionId, ct).ConfigureAwait(false);
        if (existing is not null) return new(existing.EventFingerprint == fingerprint ? FlowIngressDisposition.Duplicate : FlowIngressDisposition.Conflict, existing.Id);
        // Once bounded history is pruned, an expired event must never start a fresh side effect.
        if (input.OccurredAtUtc <= Now - FlowLimits.MaximumRetryAge || input.OccurredAtUtc > Now.AddMinutes(5))
            return new(FlowIngressDisposition.Invalid, Code: "flow-event-expired");
        var version = await db.FlowVersions.AsNoTracking().SingleOrDefaultAsync(row => row.TenantId == input.TenantId && row.Id == input.FlowVersionId, ct).ConfigureAwait(false);
        if (version is null) return new(FlowIngressDisposition.Invalid, Code: "flow-version");
        var graph = Parse<FlowGraphDto>(version.GraphJson);
        if (!ValidRuntimeGraph(graph) || !graph.Nodes.Any(node => node.Kind == FlowNodeKind.AlertRaised))
            return new(FlowIngressDisposition.Invalid, Code: "flow-version");
        if (FlowAlertRoutes.SourceIssue(graph, input.Data!.Sensor is not null) is { } sourceIssue)
            return new(FlowIngressDisposition.Invalid, Code: sourceIssue.Code);
        var enabled = await db.FlowDefinitions.AnyAsync(row => row.TenantId == input.TenantId && row.Id == version.FlowId && row.DeletedAtUtc == null && row.Enabled, ct).ConfigureAwait(false);
        var active = new[] { FlowRunStatus.Queued, FlowRunStatus.Running, FlowRunStatus.RetryWaiting, FlowRunStatus.WaitingForAi, FlowRunStatus.AwaitingApproval, FlowRunStatus.WaitingForExecution };
        if (await db.FlowRuns.CountAsync(row => row.TenantId == input.TenantId, ct).ConfigureAwait(false) >= FlowLimits.MaximumRunsPerTenant ||
            await db.FlowRuns.CountAsync(row => row.TenantId == input.TenantId && active.Contains(row.Status), ct).ConfigureAwait(false) >= FlowLimits.MaximumQueuedRunsPerTenant) return new(FlowIngressDisposition.CapacityExceeded);
        var run = new FlowRunRecord { Id = Guid.NewGuid(), TenantId = input.TenantId, FlowId = version.FlowId, FlowVersionId = version.Id, EventId = input.EventId,
            OccurrenceId = input.OccurrenceId, EventJson = json, EventFingerprint = fingerprint, Status = enabled ? FlowRunStatus.Queued : FlowRunStatus.Failed, CreatedAtUtc = clock.GetUtcNow(),
            CompletedAtUtc = enabled ? null : clock.GetUtcNow(), Code = enabled ? null : "flow-disabled" };
        db.FlowRuns.Add(run); await db.SaveChangesAsync(ct).ConfigureAwait(false); if (transaction is not null) await transaction.CommitAsync(ct).ConfigureAwait(false);
        return new(enabled ? FlowIngressDisposition.Enqueued : FlowIngressDisposition.Disabled, run.Id, run.Code);
    });

    private Task<FlowGraphDto?> ResolveFlowPromptsAsync(int tenantId, FlowGraphDto graph, bool pin, CancellationToken ct) => WithDb<FlowGraphDto?>(async (_, provider) =>
    {
        var nodes = new List<FlowNodeDto>();
        foreach (var node in graph.Nodes)
        {
            if (node.AiSettings is not { OptionalPrompts.Count: > 0 } settings) { nodes.Add(node); continue; }
            var library = provider.GetService<IPromptLibraryService>();
            if (library is null) return null;
            var snapshots = new List<AiPromptSnapshot>();
            try
            {
                foreach (var reference in settings.OptionalPrompts)
                    snapshots.Add(await library.ResolveAsync(tenantId, reference, allowArchived: false, ct: ct).ConfigureAwait(false));
            }
            catch (KeyNotFoundException) { return null; }
            catch (ArgumentException) { return null; }
            nodes.Add(pin ? node with { AiSettings = settings with { PinnedPrompts = snapshots } } : node);
        }
        return graph with { Nodes = nodes };
    });

    private async Task<DateTimeOffset> ActivationNowAsync(OrchestratorDbContext db, CancellationToken ct) =>
        db.Database.IsNpgsql() ? await db.Database.SqlQuery<DateTimeOffset>($"SELECT clock_timestamp() AS \"Value\"")
            .SingleAsync(ct).ConfigureAwait(false) : Now;

    private static bool ValidName(string name) => FlowGraphValidator.IsBoundedText(name, FlowLimits.MaximumNameLength);
    private static bool ValidActor(string id) => FlowGraphValidator.IsBoundedText(id, 256);
    private void Audit(OrchestratorDbContext db, FlowDefinitionRecord row, string actor, string operation) => db.FlowAudits.Add(new()
    { Id = Guid.NewGuid(), TenantId = row.TenantId, FlowId = row.Id, Revision = row.Revision, ActorId = actor, Operation = operation, AtUtc = clock.GetUtcNow() });
    private static void SetPublishedVersion(FlowDefinitionRecord row, FlowVersionRecord version)
    {
        row.PublishedVersionId = version.Id;
        row.PublishedVersionNumber = version.VersionNumber;
        row.PublishedDraftIdentity = version.SourceDraftIdentity;
        row.Revision = checked(row.Revision + 1);
        row.UpdatedAtUtc = version.PublishedAtUtc;
    }

    private async Task<FlowPublishResult?> ReusePublishedVersionAsync(OrchestratorDbContext db, FlowDefinitionRecord row,
        FlowGraphDto draft, FlowGraphDto graph, string sourceDraftIdentity, string actorId, IDbContextTransaction? transaction, CancellationToken ct)
    {
        if (row.PublishedVersionId is not { } publishedId) return null;
        var current = await db.FlowVersions.AsNoTracking().SingleOrDefaultAsync(version => version.TenantId == row.TenantId &&
            version.FlowId == row.Id && version.Id == publishedId, ct).ConfigureAwait(false);
        if (current is null) return null;
        var published = Version(current);
        if (FlowGraphSerialization.Hash(published.Graph) != published.ConfigurationHash ||
            !FlowGraphSerialization.SameExecution(published.Graph, graph)) return null;
        var draftRevision = row.Revision;
        StabilizeIncidentDraft(row, draft);
        if (row.PublishedDraftIdentity != sourceDraftIdentity)
        {
            row.Revision = checked(row.Revision + 1);
            row.UpdatedAtUtc = clock.GetUtcNow();
            Audit(db, row, actorId, "incident-connections-stabilized");
        }
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        if (transaction is not null) await transaction.CommitAsync(ct).ConfigureAwait(false);
        return new(FlowWriteDisposition.Stored, PublicationReceipt(published, draftRevision, sourceDraftIdentity));
    }

    private static FlowVersionDto PublicationReceipt(FlowVersionDto version, long? revision, string identity) =>
        version with { AcceptedDraftRevision = revision, AcceptedDraftIdentity = identity };

    private static async Task<bool> CanActivateForMonitoringAsync(OrchestratorDbContext db, IServiceProvider services,
        FlowDefinitionRecord flow, FlowGraphDto graph, FlowExecutionAuthorityDto publisher, CancellationToken ct)
    {
        var rules = await db.MonitoringRules.AsNoTracking().Where(rule => rule.TenantId == flow.TenantId)
            .Select(rule => rule.DefinitionJson).Take(MonitoringLimits.MaximumRulesPerTenant + 1).ToArrayAsync(ct).ConfigureAwait(false);
        if (rules.Length > MonitoringLimits.MaximumRulesPerTenant) return false;
        var following = rules.Select(Parse<MonitoringRuleDto>).Where(rule => rule.Enabled && rule.FollowActiveFlowId == flow.Id).ToArray();
        if (following.Length == 0) return true;
        if (!MonitoringFlowRouteAuthorization.SupportsAlertSource(graph, sensor: false)) return false;
        var active = await db.FlowVersions.AsNoTracking().Where(version => version.TenantId == flow.TenantId &&
                version.FlowId == flow.Id && version.Id == flow.PublishedVersionId)
            .Select(version => version.GraphJson).SingleOrDefaultAsync(ct);
        var previous = active is null ? null : Parse<FlowGraphDto>(active);
        var authorities = following.Select(rule => new FlowExecutionAuthorityDto(rule.ExecutionPrincipalId ?? "", rule.ExecutionCredentialId)).Distinct();
        foreach (var authority in authorities)
            if ((MonitoringFlowRouteAuthorization.UsesPublishedAuthority(graph) && authority != publisher) ||
                !await MonitoringFlowRouteAuthorization.CanExecuteAsync(services, flow.TenantId, graph, authority, ct).ConfigureAwait(false) ||
                previous is not null && !await MonitoringFlowRouteAuthorization.SameIncidentOrganizationsAsync(services, flow.TenantId, previous, graph, authority, ct))
                return false;
        return true;
    }

    private static FlowDefinitionDto Definition(FlowDefinitionRecord row, FlowRunRecord? run = null)
    {
        var graph = Parse<FlowGraphDto>(row.DraftJson);
        return new(row.Id, row.TenantId, row.Name, row.Revision, row.Enabled, graph, row.PublishedVersionId,
            row.PublishedVersionNumber, row.UpdatedAtUtc, run is null ? null : Summary(run))
        {
            DraftMatchesPublishedVersion = row.PublishedDraftIdentity is { } identity
                ? identity == FlowGraphSerialization.DraftIdentity(row.Name, graph) : null
        };
    }

    private static FlowVersionDto Version(FlowVersionRecord row) => new(row.Id, row.FlowId, row.TenantId, row.VersionNumber,
        Parse<FlowGraphDto>(row.GraphJson), row.ConfigurationHash, row.PublishedBy, row.PublishedAtUtc)
    {
        SourceDraftRevision = row.SourceDraftRevision,
        SourceDraftIdentity = row.SourceDraftIdentity
    };
    private static FlowRunSummaryDto Summary(FlowRunRecord row) => new(row.Id, row.FlowId, row.FlowVersionId, row.EventId, row.OccurrenceId, row.Status, row.CreatedAtUtc, row.CompletedAtUtc, row.Code);
    private static async Task<IDbContextTransaction?> BeginAsync(OrchestratorDbContext db, CancellationToken ct) => db.Database.IsRelational() ? await db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct).ConfigureAwait(false) : null;
    private static async Task TenantLockAsync(OrchestratorDbContext db, int tenantId, CancellationToken ct)
    { await FlowTenantTransactionLock.AcquireAsync(db, tenantId, ct).ConfigureAwait(false); }
}
