using System.Security.Claims;
using Microsoft.EntityFrameworkCore;
using NetRatel.API.Services.Monitoring;
using NetRatel.Application.Flows;
using NetRatel.Application.Monitoring;
using NetRatel.Infrastructure.Flows;
using NetRatel.Infrastructure.Identity.Authorization;
using NetRatel.Infrastructure.Persistence;
using NetRatel.Infrastructure.RatelDesk;
using NetRatel.Shared.Contracts.Flows;
using NetRatel.Shared.Contracts.Monitoring;
using NetRatel.Shared.Contracts.RatelDesk;

namespace NetRatel.API.Services.IncidentDeliveries;

public sealed partial class IncidentDeliveryRecovery
{
    private async Task<IReadOnlyList<IncidentDeliveryItemOutcome>> ReviewClearAsync(int tenant, ClaimsPrincipal user,
        FlowExecutionAuthorityDto actor, IncidentDeliveryResolutionRequest request, Plan[] plans, bool confirm, CancellationToken ct)
    {
        IReadOnlyList<IncidentDeliveryItemOutcome> Blocked(string code) => plans.Select(plan => plan.ToOutcome(code)).ToArray();
        if (plans.Any(plan => plan.Draft.Event.ExecutionEvent is not null)) return Blocked("monitoring_occurrence_closed");
        var occurrenceId = plans[0].Run.OccurrenceId;
        var occurrence = await db.MonitoringOccurrences.AsNoTracking()
            .SingleOrDefaultAsync(row => row.TenantId == tenant && row.OccurrenceId == occurrenceId, ct);
        if (occurrence is null || occurrence.EndedAtUtc is not null) return Blocked("monitoring_occurrence_closed");
        var series = await db.MonitoringSeries.AsNoTracking().SingleOrDefaultAsync(row => row.TenantId == tenant &&
            row.RuleId == occurrence.RuleId && row.AgentId == occurrence.AgentId && row.ResourceKey == occurrence.ResourceKey, ct);
        var state = Parse<MonitoringSeriesState>(series?.StateJson);
        if (series?.ActiveOccurrenceId != occurrenceId || state?.Occurrence?.OccurrenceId != occurrenceId)
            return Blocked("monitoring_occurrence_replaced");
        var configurationRevision = await db.MonitoringTenantConfigurations.AsNoTracking()
            .Where(row => row.TenantId == tenant).Select(row => (ulong?)row.Revision).SingleOrDefaultAsync(ct);
        if (configurationRevision is null) return Blocked("monitoring_configuration_conflict");
        var command = await services.GetRequiredService<MonitoringApiService>().AuthorizeOperatorAsync(tenant,
            occurrence.AgentId, occurrence.RuleId, occurrence.ResourceKey,
            new(occurrenceId, request.Reason.Trim(), ExpectedConfigurationRevision: configurationRevision,
                ExpectedOperatorRevision: state.OperatorRevision), true, user, ct);
        if (plans.Any(plan => plan.Uncertain) || await HasDuplicateRiskAsync(db, tenant, occurrenceId, ct))
            return Blocked("rearm-duplicate-risk");

        var ruleRow = await db.MonitoringRules.AsNoTracking()
            .SingleOrDefaultAsync(row => row.TenantId == tenant && row.RuleId == occurrence.RuleId, ct);
        var rule = Parse<MonitoringRuleDto>(ruleRow?.DefinitionJson);
        if (rule is not { Enabled: true, ExecutionPrincipalId: { } principal })
            return Blocked("rearm-published-binding-required");
        var effective = rule.FollowActiveFlowId is { } following
            ? await db.FlowDefinitions.AsNoTracking().Where(row => row.TenantId == tenant && row.Id == following && row.Enabled && row.DeletedAtUtc == null)
                .Select(row => row.PublishedVersionId).SingleOrDefaultAsync(ct)
            : rule.PublishedFlowVersionId;
        if (effective is not { } published) return Blocked("rearm-published-binding-required");
        var authority = new FlowExecutionAuthorityDto(principal, rule.ExecutionCredentialId);
        var graph = await CurrentPublishedGraphAsync(db, tenant, published, plans, ct);
        if (graph is null) return Blocked("rearm-published-binding-required");

        var targets = FlowGraphValidator.ActionTargets(graph).Where(action => action.Kind == FlowActionKind.RatelDeskIncident).ToArray();
        if (targets.Length == 0 || plans.Any(plan => !targets.Any(target => target.SupportGroup?.Id == plan.Draft.SupportGroup?.Id)))
            return Blocked("rearm-published-binding-required");
        var authorizedTargets = services.GetRequiredService<IFlowConnectorCatalog>();
        var routeService = services.GetRequiredService<RatelDeskSupportGroupService>();
        if (!await services.GetRequiredService<IFlowExecutionAuthorityVerifier>().AuthorizeAsync(tenant, authority, ct))
            return Blocked("rearm-connector-unready");
        var reviewedConnectors = new Dictionary<Guid, long>();
        foreach (var target in targets.DistinctBy(target => (target.ConnectorId, target.ConnectorRevision, target.SupportGroup?.Id)))
        {
            var connector = await authorizedTargets.GetAsync(tenant, target.ConnectorId!.Value, authority, ct);
            if (connector is null || target.ConnectorRevision is { } revision && connector.Revision != revision)
                return Blocked("connector-revision-unavailable");
            if (!connector.Enabled || !connector.CanExecute)
                return Blocked("rearm-connector-unready");
            if (reviewedConnectors.TryGetValue(connector.Id, out var reviewedRevision) && reviewedRevision != connector.Revision)
                return Blocked("preview-changed");
            reviewedConnectors[connector.Id] = connector.Revision;
            if (target.SupportGroup is { } group)
            {
                var available = await routeService.SearchAsync(tenant, connector.Id, connector.Revision, authority, null, group.Id, 1, ct);
                if (available.Status != RatelDeskSupportGroupStatus.Available)
                    return Blocked(available.Code);
                if (available.Groups.Count != 1)
                    return Blocked("queue-not-authorized");
            }
        }

        var fence = new ClearFence(occurrenceId, configurationRevision.Value, state.OperatorRevision, published);
        var reviewed = plans.Select(plan => WithToken(plan, actor, request, fence)).ToArray();
        if (!confirm) return reviewed.Select(plan => plan.ToOutcome()).ToArray();
        var selections = request.Items.ToDictionary(item => item.Id);
        if (reviewed.Any(plan => selections[plan.Id].PreviewToken != plan.Token))
            return reviewed.Select(plan => plan.ToOutcome("preview-changed")).ToArray();

        var store = services.GetRequiredService<MonitoringStore>();
        var result = await store.ClearDeliveryOccurrenceAsync(command, async (transactionDb, currentRule, token) =>
        {
            await LockOccurrenceAsync(transactionDb, tenant, occurrenceId, token);
            if (currentRule.FollowActiveFlowId != rule.FollowActiveFlowId || currentRule.PublishedFlowVersionId != rule.PublishedFlowVersionId ||
                currentRule.ExecutionPrincipalId != authority.PrincipalId ||
                currentRule.ExecutionCredentialId != authority.IntegrationCredentialId ||
                await CurrentPublishedGraphAsync(transactionDb, tenant, published, plans, token, lockFlow: true) is null)
                return "rearm-published-binding-required";
            if (await HasDuplicateRiskAsync(transactionDb, tenant, occurrenceId, token)) return "rearm-duplicate-risk";
            if (!await services.GetRequiredService<IEffectiveAccessService>().AuthorizeAsync(user,
                    NetRatelPermissions.MonitoringClear, tenant, token) ||
                !(await queries.GetVisibilityAsync(tenant, user, token)).Resolve)
                return "delivery-authority-denied";
            foreach (var (connectorId, revision) in reviewedConnectors.OrderBy(target => target.Key))
            {
                var connector = await transactionDb.RatelDeskConnectors.FromSqlInterpolated($"""
                    SELECT * FROM "RatelDeskConnectors" WHERE "TenantId" = {tenant} AND "Id" = {connectorId} FOR SHARE
                    """).AsNoTracking().SingleOrDefaultAsync(token);
                if (connector?.Revision != revision) return "connector-revision-unavailable";
            }
            foreach (var plan in reviewed.OrderBy(plan => plan.Id.RunId))
                if (await RecheckAsync(transactionDb, plan, token) is { } conflict) return conflict;
            transactionDb.Set<IncidentDeliveryResolutionRecord>().AddRange(reviewed.Select(plan => NewEntry(plan, actor, request)));
            return null;
        }, ct);
        if (result.Disposition != MonitoringStoreWriteDisposition.Stored)
        {
            var conflicts = new List<IncidentDeliveryItemOutcome>();
            foreach (var plan in reviewed)
                conflicts.Add(await PriorOutcomeAsync(plan, actor, request, selections[plan.Id], ct) ??
                    plan.ToOutcome(result.Code ?? "monitoring_series_conflict"));
            return conflicts;
        }
        return reviewed.Select(plan => Outcome(plan.Id, true, "alert-cleared") with
        {
            OccurrenceId = occurrenceId, ActivePublishedVersion = published, Resolution = IncidentDeliveryResolution.Cleared
        }).ToArray();
    }

    private static async Task<FlowGraphDto?> CurrentPublishedGraphAsync(OrchestratorDbContext context, int tenant,
        Guid published, Plan[] plans, CancellationToken ct, bool lockFlow = false)
    {
        if (plans.Any(plan => plan.Run.FlowVersionId == published || plan.Run.FlowId != plans[0].Run.FlowId)) return null;
        var id = plans[0].Run.FlowId;
        var flows = lockFlow ? context.FlowDefinitions.FromSqlInterpolated($"""
            SELECT * FROM "FlowDefinitions" WHERE "TenantId" = {tenant} AND "Id" = {id} FOR SHARE
            """) : context.FlowDefinitions.Where(row => row.TenantId == tenant && row.Id == id);
        var flow = await flows.AsNoTracking().SingleOrDefaultAsync(ct);
        if (flow is not { Enabled: true, DeletedAtUtc: null } || flow.PublishedVersionId != published) return null;
        var version = await context.FlowVersions.AsNoTracking().SingleOrDefaultAsync(row => row.TenantId == tenant &&
            row.FlowId == flow.Id && row.Id == published, ct);
        var graph = Parse<FlowGraphDto>(version?.GraphJson);
        if (graph is null || (graph.SchemaVersion == FlowGraphV2Limits.SchemaVersion
            ? !FlowGraphV2Validator.ValidatePublished(graph).Valid : !FlowGraphValidator.ValidatePublished(graph).Valid)) return null;
        return graph;
    }

    private static async Task<bool> HasDuplicateRiskAsync(OrchestratorDbContext context, int tenant, Guid occurrence, CancellationToken ct)
    {
        if (await context.MonitoringFlowOutbox.AnyAsync(row => row.TenantId == tenant && row.OccurrenceId == occurrence &&
            (row.Status == MonitoringOutboxStatus.Pending || row.Status == MonitoringOutboxStatus.Leased ||
             row.Status == MonitoringOutboxStatus.DeliveryUnknown && row.FlowRunId == null), ct))
            return true;
        if (await context.FlowRuns.AnyAsync(row => row.TenantId == tenant && row.OccurrenceId == occurrence &&
            (row.CompletedAtUtc == null || row.LeaseToken != null), ct))
            return true;
        if (await context.Set<IncidentDeliveryResolutionRecord>().AnyAsync(row => row.TenantId == tenant &&
            row.OccurrenceId == occurrence && (row.MayHaveCommitted || row.Resolution == IncidentDeliveryResolution.Queued ||
            row.Resolution == IncidentDeliveryResolution.Processing || row.Resolution == IncidentDeliveryResolution.Recovered), ct))
            return true;
        return await context.Database.SqlQuery<bool>($"""
            SELECT EXISTS (
                SELECT 1 FROM "FlowRuns" r JOIN "FlowActions" a ON a."TenantId" = r."TenantId" AND a."RunId" = r."Id"
                LEFT JOIN "FlowReceiverEvidence" e ON e."TenantId" = a."TenantId" AND e."RunId" = a."RunId" AND e."NodeId" = a."NodeId"
                WHERE r."TenantId" = {tenant} AND r."OccurrenceId" = {occurrence}
                    AND COALESCE(a."DraftJson" ->> 'kind', '0') = '0'
                    AND (a."Status" <> 5 OR a."Attempts" > 0 OR a."ReceiptJson" IS NOT NULL
                        OR e."MayHaveCommitted" OR e."FullReceiptJson" IS NOT NULL OR e."FirstPostAttemptAtUtc" IS NOT NULL)
            ) AS "Value"
            """).SingleAsync(ct);
    }

    private sealed record ClearFence(Guid Occurrence, ulong ConfigurationRevision, ulong OperatorRevision, Guid PublishedVersion);
}
