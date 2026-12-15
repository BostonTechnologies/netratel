using System.Text.Json;
using AwesomeAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using NetRatel.Application.Flows;
using NetRatel.Application.Operations;
using NetRatel.Infrastructure.Persistence;
using NetRatel.Shared.Contracts.Flows;
using NetRatel.Shared.Contracts.Monitoring;
using NetRatel.Shared.Contracts.RatelDesk;
using NetRatel.Shared.Operations;
using NetRatel.Tests.Flows;
using Xunit;

namespace NetRatel.Tests.API;

public sealed partial class ManagedOperationAdmissionTests
{
    [Theory]
    [InlineData(7, 8)]
    [InlineData(8, 7)]
    public async Task Incident_management_operations_apply_exact_tenant_permissions_and_confirm_mutations(int tenant, int otherTenant)
    {
        var id = Guid.NewGuid();
        var replacement = Guid.NewGuid();
        (string Tool, string Operation, string Permission, object? Data)[] cases =
        [
            ("netratel_flows", "connector_readiness", "secret.use", null),
            ("netratel_flows", "incident_templates", "secret.use", null),
            ("netratel_flows", "preview_incident_template", "flow.execute",
                new RatelDeskIncidentPreviewRequest(FlowAlertRouteTests.Report(true), "sensor") { Scenario = "HTTP" }),
            ("netratel_flows", "alert_template", "flow.read", new FlowAlertTemplateRequest(FlowOverhaulTemplates.UnifiedAlertIncident)),
            ("netratel_flows", "connector_impact", "integration.manage", null),
            ("netratel_flows", "incident_delivery_health", "flow.read", null),
            ("netratel_flows", "verify_incident_connector", "integration.manage", new RatelDeskReadinessVerificationRequest(3)),
            ("netratel_flows", "set_incident_connector", "secret.use", new FlowIncidentConnectorRequest(4, id, replacement, 3)),
            ("netratel_monitoring", "flow_binding", "flow.read", null),
            ("netratel_monitoring", "follow_active", "flow.execute", new MonitoringFollowActiveRequest(1, 2, id, replacement, "Review active version"))
        ];
        foreach (var (tool, operation, permission, data) in cases)
        {
            await using var scenario = await Scenario.CreateAsync(tool, operation, tenant);
            var descriptor = scenario.Descriptor;
            var body = new Dictionary<string, object> { ["tenantId"] = tenant };
            if (descriptor.IdProperty is { } idProperty) body[idProperty] = id;
            if (data is not null) body["data"] = data;
            JsonElement Request(int scope)
            {
                body["tenantId"] = scope;
                return JsonSerializer.SerializeToElement(body, ManagedOperationCatalog.JsonOptions);
            }

            var allowed = await scenario.Admission.EvaluateAsync(descriptor, Request(tenant), scenario.Http, default);
            Assert.Null(allowed.FailureCode);
            var crossTenant = await scenario.InvokeAsync(Request(otherTenant), true);
            Assert.Equal(403, ((IStatusCodeHttpResult)crossTenant).StatusCode);
            if (descriptor.Mutation)
            {
                Assert.Equal(McpOperationAccessScope.Write, descriptor.Scope);
                var preview = await scenario.InvokeAsync(Request(tenant), false);
                Assert.Equal(200, ((IStatusCodeHttpResult)preview).StatusCode);
                var result = JsonSerializer.SerializeToElement(((IValueHttpResult)preview).Value);
                Assert.True(result.GetProperty("requiresConfirm").GetBoolean());
            }
            Assert.True(scenario.Access.Permissions.Remove(permission));
            var revoked = await scenario.InvokeAsync(Request(tenant), true);
            Assert.Equal(403, ((IStatusCodeHttpResult)revoked).StatusCode);
        }
    }

    [Theory]
    [InlineData(7, 8)]
    [InlineData(8, 7)]
    public async Task Incident_connector_confirmation_updates_only_the_reviewed_pin(int tenant, int otherTenant)
    {
        await using var scenario = await Scenario.CreateAsync("netratel_flows", "set_incident_connector", tenant,
            services => services.AddSingleton<IFlowConnectorCatalog, IncidentConnectorCatalog>());
        var flows = scenario.Http.RequestServices.GetRequiredService<IFlowDefinitionService>();
        var draft = (await flows.CreateAsync(tenant, new("Synthetic CPU rule"), "owner-1")).Definition!;
        var graph = FlowTestData.Graph();
        var action = graph.Nodes.Single(node => node.Kind == FlowNodeKind.CreateIncident);
        var presentation = new AutomationTrace.Contracts.IncidentPresentationReference("template", "system-alert", "1",
            AutomationTrace.Contracts.AutomationTraceContract.ContextVersion, new('a', 64), new('b', 64));
        var queue = new RatelDeskSupportGroup("sample-queue", "Sample queue");
        graph = graph with { Nodes = graph.Nodes.Select(node => node.Id == action.Id
            ? node with { SupportGroup = queue, IncidentPresentation = presentation } : node).ToArray() };
        var saved = (await flows.SaveDraftAsync(tenant, draft.Id, new(draft.Revision, draft.Name, graph), "owner-1")).Definition!;
        var data = new FlowIncidentConnectorRequest(saved.Revision, action.Id, FlowTestData.ConnectorId, 3);
        JsonElement Request(int tenantId, FlowIncidentConnectorRequest change) =>
            JsonSerializer.SerializeToElement(new { tenantId, flowId = draft.Id, data = change }, ManagedOperationCatalog.JsonOptions);

        Assert.Equal(200, ((IStatusCodeHttpResult)await scenario.InvokeAsync(Request(tenant, data), false)).StatusCode);
        Assert.Equal(saved.Revision, (await flows.GetAsync(tenant, draft.Id))!.Revision);
        Assert.Equal(403, ((IStatusCodeHttpResult)await scenario.InvokeAsync(Request(otherTenant, data), true)).StatusCode);
        Assert.Equal(409, ((IStatusCodeHttpResult)await scenario.InvokeAsync(Request(tenant, data with { ExpectedConnectorRevision = 2 }), true)).StatusCode);
        Assert.Equal(200, ((IStatusCodeHttpResult)await scenario.InvokeAsync(Request(tenant, data), true)).StatusCode);
        var confirmed = (await flows.GetAsync(tenant, draft.Id))!;
        var selected = confirmed.Draft.Nodes.Single(node => node.Id == action.Id);
        Assert.Equal(saved.Revision + 1, confirmed.Revision);
        Assert.Equal(3L, selected.ConnectorRevision);
        Assert.Equal(queue, selected.SupportGroup);
        Assert.Equal(presentation, selected.IncidentPresentation);
        Assert.Null(confirmed.PublishedVersionId);
        Assert.Equal(409, ((IStatusCodeHttpResult)await scenario.InvokeAsync(Request(tenant, data), true)).StatusCode);
    }

    private sealed class IncidentConnectorCatalog : IFlowConnectorCatalog
    {
        public Task<FlowConnectorReferenceDto?> GetAsync(int tenantId, Guid connectorId, FlowExecutionAuthorityDto authority, CancellationToken ct = default) =>
            Task.FromResult<FlowConnectorReferenceDto?>(connectorId == FlowTestData.ConnectorId
                ? new(connectorId, tenantId, "Approved fixture connector", true, true, Revision: 3)
                : null);

        public Task<IReadOnlyList<FlowConnectorReferenceDto>> ListAsync(int tenantId, FlowExecutionAuthorityDto authority, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<FlowConnectorReferenceDto>>([]);
    }

    [Theory]
    [InlineData(7)]
    [InlineData(8)]
    public async Task Managed_schema_two_draft_round_trips_with_confirmation_and_preserves_newer_graphs(int tenant)
    {
        await using var scenario = await Scenario.CreateAsync("netratel_flows", "save_draft", tenant);
        var id = Guid.NewGuid();
        var trigger = new FlowNodeDto(Guid.NewGuid(), FlowNodeKind.ExecutionEvent, "Deployment failure", new(12, 38))
        { ExecutionTrigger = new([FlowExecutionSourceKind.Request], [FlowExecutionOutcome.Failed], FlowExecutionScope.AllInTenant) };
        var finish = new FlowNodeDto(Guid.NewGuid(), FlowNodeKind.Finish, "Record result", new(356, 44));
        var graph = new FlowGraphDto(2, [trigger, finish],
            [new(trigger.Id, FlowNodeCatalogue.Event, finish.Id, FlowNodeCatalogue.Input) { Id = Guid.NewGuid() }], new(1.25, 10, 20));
        var stored = new FlowDefinitionRecord { Id = id, TenantId = tenant, Name = "Saved flow", Revision = 4,
            Enabled = true, DraftJson = FlowGraphSerialization.Serialize(graph) };
        scenario.Db.FlowDefinitions.Add(stored);
        await scenario.Db.SaveChangesAsync();

        JsonElement Request(int target, FlowSaveDraftRequest data) =>
            JsonSerializer.SerializeToElement(new { tenantId = target, flowId = id, data }, ManagedOperationCatalog.JsonOptions);
        var revised = graph with { Viewport = new(2, 3, 4) };
        var write = new FlowSaveDraftRequest(4, "Saved flow", revised);
        Assert.Equal(200, ((IStatusCodeHttpResult)await scenario.InvokeAsync(Request(tenant, write), false)).StatusCode);
        Assert.Equal(4, stored.Revision);
        Assert.Equal(403, ((IStatusCodeHttpResult)await scenario.InvokeAsync(Request(tenant + 10, write), true)).StatusCode);
        var confirmed = await scenario.InvokeAsync(Request(tenant, write), true);
        Assert.Equal(200, ((IStatusCodeHttpResult)confirmed).StatusCode);
        var saved = Assert.IsType<FlowDefinitionDto>(((IValueHttpResult)confirmed).Value);
        Assert.Equal(FlowGraphSerialization.Hash(revised), FlowGraphSerialization.Hash(saved.Draft));
        Assert.Equal(409, ((IStatusCodeHttpResult)await scenario.InvokeAsync(Request(tenant, write), true)).StatusCode);
        var downgrade = new FlowSaveDraftRequest(saved.Revision, saved.Name, FlowGraphTemplates.IncidentFromAlert());
        Assert.Equal(400, ((IStatusCodeHttpResult)await scenario.InvokeAsync(Request(tenant, downgrade), true)).StatusCode);
        Assert.Equal(saved.Revision, stored.Revision);
        Assert.Null(stored.PublishedVersionId);
    }

    [Theory]
    [InlineData("edit-only")]
    [InlineData("no-policy")]
    [InlineData("policy-only")]
    [InlineData("destructive-disabled")]
    [InlineData("foreign-tenant")]
    [InlineData("revoked")]
    [InlineData("allowed")]
    public async Task Flow_delete_requires_current_domain_grant_and_destructive_exact_operation_policy(string mode)
    {
        await using var scenario = await Scenario.CreateAsync("netratel_flows", "delete");
        if (mode is "edit-only" or "policy-only") scenario.Access.Permissions.Remove("flow.delete");
        if (mode == "edit-only") scenario.Access.Permissions.Add("flow.edit");
        var policy = await scenario.Db.McpOperatorPolicies.SingleAsync();
        if (mode == "no-policy") policy.Operation = "netratel_flows/set_enabled";
        if (mode == "destructive-disabled") policy.ConstraintsJson = "{\"destructiveOperationsAllowed\":false}";
        if (mode == "revoked") scenario.Access.Revoked = true;
        await scenario.Db.SaveChangesAsync();
        var payload = JsonSerializer.SerializeToElement(new { tenantId = mode == "foreign-tenant" ? 8 : 7,
            flowId = Guid.NewGuid(), data = new { expectedRevision = 4 } });
        var result = await scenario.Admission.EvaluateAsync(scenario.Descriptor, payload, scenario.Http, default);
        if (mode == "allowed") result.FailureCode.Should().BeNull(); else result.FailureCode.Should().NotBeNull();
        var descriptor = McpOperatorOperationCatalog.Find("netratel_flows", "delete")!;
        descriptor.OperationFamily.Should().Be(McpOperatorOperationFamily.AutomationWrite);
        descriptor.ConfirmationClass.Should().Be(McpOperatorConfirmationClass.Destructive);
        descriptor.RequiredScope.Should().Be(McpOperationAccessScope.Write);
    }

    [Fact]
    public async Task Delete_preview_is_graph_free_and_authority_revision_and_policy_are_rechecked_on_confirmation()
    {
        await using var scenario = await Scenario.CreateAsync("netratel_flows", "delete");
        var id = Guid.NewGuid();
        scenario.Db.FlowDefinitions.Add(new() { Id = id, TenantId = 7, Name = "Read protected name", Revision = 4,
            Enabled = true, DraftJson = "{\"schemaVersion\":2,\"secretPrompt\":true}" });
        await scenario.Db.SaveChangesAsync();
        var request = JsonSerializer.SerializeToElement(new { tenantId = 7, flowId = id, data = new { expectedRevision = 4 } });
        var preview = await scenario.InvokeAsync(request, false);
        ((IStatusCodeHttpResult)preview).StatusCode.Should().Be(200);
        var json = JsonSerializer.Serialize(((IValueHttpResult)preview).Value);
        json.Should().Contain(id.ToString()).And.Contain("expectedRevision").And.Contain("currentRevision").And.Contain("retention");
        json.Should().NotContain("Read protected name").And.NotContain("secretPrompt");
        (await scenario.Db.FlowDefinitions.SingleAsync()).DeletedAtUtc.Should().BeNull();
        scenario.Access.Revoked = true;
        ((IStatusCodeHttpResult)await scenario.InvokeAsync(request, true)).StatusCode.Should().Be(403);
        scenario.Access.Revoked = false;
        var row = await scenario.Db.FlowDefinitions.SingleAsync(); row.Revision = 5; await scenario.Db.SaveChangesAsync();
        ((IStatusCodeHttpResult)await scenario.InvokeAsync(request, true)).StatusCode.Should().Be(409);
        row.DeletedAtUtc.Should().BeNull();
        row.Revision = 4; await scenario.Db.SaveChangesAsync();
        var policy = await scenario.Db.McpOperatorPolicies.SingleAsync(); policy.Operation = "netratel_flows/publish"; await scenario.Db.SaveChangesAsync();
        ((IStatusCodeHttpResult)await scenario.InvokeAsync(request, true)).StatusCode.Should().Be(403);
        policy.Operation = "netratel_flows/delete"; await scenario.Db.SaveChangesAsync();
        ((IStatusCodeHttpResult)await scenario.InvokeAsync(request, true)).StatusCode.Should().Be(200);
        row.DeletedBy.Should().Be("owner-1"); row.Enabled.Should().BeFalse(); row.Revision.Should().Be(5);
    }
}
