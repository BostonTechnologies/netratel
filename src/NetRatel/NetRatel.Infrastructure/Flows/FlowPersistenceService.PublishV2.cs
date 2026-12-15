using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using NetRatel.Application.Flows;
using NetRatel.Infrastructure.Persistence;
using NetRatel.Shared.Contracts.Flows;
using Microsoft.Extensions.DependencyInjection;

namespace NetRatel.Infrastructure.Flows;

public sealed partial class FlowPersistenceService
{
    private async Task<FlowPublishResult> PublishSchemaTwoAsync(OrchestratorDbContext db, IServiceProvider services,
        FlowDefinitionRecord row, FlowGraphDto graph, string sourceDraftIdentity, FlowExecutionAuthorityDto authority, IDbContextTransaction? transaction, CancellationToken ct)
    {
        if (!FlowSchemaCapabilities.Current.ExecutableSchemas.Contains(FlowGraphV2Limits.SchemaVersion))
            return new(FlowWriteDisposition.Invalid, Code: "flow-runtime-schema-unavailable");
        if (transaction is null || !db.Database.IsNpgsql())
            return new(FlowWriteDisposition.Invalid, Code: "flow-publish-transaction-required");
        var validation = FlowGraphV2Validator.ValidateComplete(graph);
        if (!validation.Valid) return new(FlowWriteDisposition.Invalid, Code: validation.Issues[0].Code) { Issue = validation.Issues[0] };
        if (await ValidateSchemaTwoAuthorityAsync(services, row.TenantId, graph, authority, ct) is { } authorityFailure)
            return authorityFailure;
        var versionId = Guid.NewGuid();
        FlowExecutionPinsCapture capture;
        try
        {
            capture = graph.Nodes.Any(node => node.Kind is FlowNodeKind.RunLibraryScript or FlowNodeKind.RunJob)
                ? await services.GetRequiredService<IFlowExecutionDefinitionPins>().CaptureAsync(row.TenantId, authority,
                    versionId, graph, ct).ConfigureAwait(false)
                : new FlowExecutionPinsCapture(graph, null);
        }
        catch (FlowExecutionPinException error) { return new(FlowWriteDisposition.Invalid, Code: error.Code); }
        await LockIncidentRoutesAsync(db, row.TenantId, capture.Graph, ct);
        var draft = graph;
        var routes = await PrepareConnectorRoutesAsync(db, services, row, capture.Graph, authority, ct);
        if (routes.Issue is { } issue) return new(routes.Disposition, Code: issue.Code) { Issue = issue };
        graph = routes.Graph!;
        graph = await ResolveFlowPromptsAsync(row.TenantId, graph, true, ct).ConfigureAwait(false);
        if (graph is null || !FlowGraphV2Validator.ValidatePublished(graph).Valid)
            return new(FlowWriteDisposition.Invalid, Code: "published-graph");
        if (!await services.GetRequiredService<IFlowExecutionAuthorityVerifier>().AuthorizeAsync(row.TenantId, authority, ct).ConfigureAwait(false))
            return new(FlowWriteDisposition.ConnectorDenied, Code: "execution-authority-revoked");
        if (!await CanActivateForMonitoringAsync(db, services, row, graph, authority, ct).ConfigureAwait(false))
            return new(FlowWriteDisposition.ConnectorDenied, Code: "monitoring-dependent-route-unavailable");
        if (await ReusePublishedVersionAsync(db, row, draft, graph, sourceDraftIdentity, authority.PrincipalId, transaction, ct).ConfigureAwait(false) is { } reused)
            return reused;
        if (row.PublishedVersionNumber >= FlowLimits.MaximumVersionsPerFlow) return new(FlowWriteDisposition.CapacityExceeded);
        var json = FlowGraphSerialization.Serialize(graph);
        var version = new FlowVersionRecord { Id = versionId, FlowId = row.Id, TenantId = row.TenantId,
            VersionNumber = row.PublishedVersionNumber + 1, GraphJson = json,
            ConfigurationHash = FlowGraphSerialization.Hash(graph), PublishedBy = authority.PrincipalId,
            SourceDraftRevision = row.Revision, SourceDraftIdentity = sourceDraftIdentity,
            PublishedAtUtc = await ActivationNowAsync(db, ct).ConfigureAwait(false), ProtectedExecutionPinsJson = capture.ProtectedPinsJson, ExecutionAuthorityJson = Serialize(authority) };
        db.FlowVersions.Add(version);
        SetPublishedVersion(row, version);
        StabilizeIncidentDraft(row, draft);
        if (row.Enabled && row.EnabledSinceUtc is null) row.EnabledSinceUtc = version.PublishedAtUtc;
        Audit(db, row, authority.PrincipalId, "version-published");
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        await transaction.CommitAsync(ct).ConfigureAwait(false);
        return new(FlowWriteDisposition.Stored, PublicationReceipt(Version(version), version.SourceDraftRevision, sourceDraftIdentity));
    }
}
