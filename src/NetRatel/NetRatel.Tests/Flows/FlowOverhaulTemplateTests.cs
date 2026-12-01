using System.Text.Json;
using NetRatel.Shared.Contracts.Flows;
using NetRatel.Application.Flows;
using Xunit;

namespace NetRatel.Tests.Flows;

public sealed class FlowOverhaulTemplateTests
{
    public static IEnumerable<object[]> TemplateIds =>
        FlowOverhaulTemplates.Descriptors.Select(template => new object[] { template.Id });

    [Theory]
    [MemberData(nameof(TemplateIds))]
    public void Templates_are_configurable_drafts_and_need_real_configuration_before_publication(string templateId)
    {
        var graph = FlowOverhaulTemplates.CreateDraft(templateId);
        var draft = graph.SchemaVersion == 1 ? FlowGraphValidator.ValidateDraft(graph) : FlowGraphV2Validator.ValidateDraft(graph);
        Assert.True(draft.Valid, string.Join(", ", draft.Issues.Select(issue => issue.Code)));
        var unconfigured = graph.SchemaVersion == 1 ? FlowGraphValidator.ValidatePublished(graph) : FlowGraphV2Validator.ValidatePublished(graph);
        Assert.False(unconfigured.Valid);
        Assert.All(graph.Nodes, node => Assert.Null(node.ConnectorId));
        Assert.All(graph.Nodes.Where(node => node.Kind is FlowNodeKind.RunJob or FlowNodeKind.RunLibraryScript),
            node => Assert.Null(node.ExecutionAction));

        if (templateId == FlowOverhaulTemplates.Blank)
        {
            Assert.Empty(graph.Nodes);
            Assert.Empty(graph.Edges);
            return;
        }
        var configured = ConfigureSynthetic(graph);
        var complete = configured.SchemaVersion == 1 ? FlowGraphValidator.ValidatePublished(configured) : FlowGraphV2Validator.ValidatePublished(configured);
        Assert.True(complete.Valid, string.Join(", ", complete.Issues.Select(issue => issue.Code)));
        var bytes = JsonSerializer.Serialize(configured);
        Assert.Equal(bytes, JsonSerializer.Serialize(JsonSerializer.Deserialize<FlowGraphDto>(bytes)));
    }

    [Theory]
    [InlineData(FlowOverhaulTemplates.JobFailureNotification, FlowExecutionSourceKind.Job)]
    [InlineData(FlowOverhaulTemplates.RequestFailureNotification, FlowExecutionSourceKind.Request)]
    [InlineData(FlowOverhaulTemplates.RequestFailureIncident, FlowExecutionSourceKind.Request)]
    [InlineData(FlowOverhaulTemplates.JobFailureInvestigation, FlowExecutionSourceKind.Job)]
    [InlineData(FlowOverhaulTemplates.AlertInvestigation, null)]
    public void Failure_starters_preview_original_evidence_and_keep_unavailable_investigations_explicit(
        string templateId, FlowExecutionSourceKind? family)
    {
        var graph = ConfigureSynthetic(FlowOverhaulTemplates.CreateDraft(templateId));
        var now = DateTimeOffset.UtcNow;
        var input = family is { } source ? new FlowExecutionEventDto(Guid.NewGuid(), Guid.NewGuid(), 17, source,
            new("91", "Synthetic definition"), "117", "attempt-1", new(null, "Synthetic endpoint"),
            FlowExecutionOutcome.Failed, "Failed", now, now) : null;
        var ai = graph.Nodes.SingleOrDefault(node => node.Kind == FlowNodeKind.InvestigateWithAi);
        var fixtures = ai is null ? Array.Empty<FlowPreviewFixtureDto>() :
            new[] { new FlowPreviewFixtureDto(ai.Id, FlowNodeCatalogue.Unsupported) };
        var result = FlowExecutionPreview.DryRun(new(graph, input,
            family is null ? FlowTestData.EventData("Synthetic alert", 91) : null, fixtures), 17);
        Assert.True(result.Valid, result.Code);
        Assert.False(result.Skipped);
        Assert.NotNull(result.Incident);
        Assert.Contains(result.Trace!.Steps, step =>
            graph.Nodes.Any(node => node.Id == step.NodeId && (node.Kind is FlowNodeKind.CreateIncident or FlowNodeKind.ActionGroup)));
        if (ai is not null)
        {
            Assert.Contains("No confirmed investigation findings", result.Incident.Description, StringComparison.Ordinal);
            Assert.DoesNotContain("Findings:", result.Incident.Description, StringComparison.Ordinal);
            Assert.Equal(FlowNodeCatalogue.Unsupported, result.Trace.Steps.Single(step => step.NodeId == ai.Id).SelectedPort);
        }
    }

    [Fact]
    public void Repair_success_requires_the_rerun_and_only_its_terminal_success_reaches_recovered()
    {
        var graph = FlowOverhaulTemplates.CreateDraft(FlowOverhaulTemplates.ScriptRecovery);
        var repair = Assert.Single(graph.Nodes, node => node.Kind == FlowNodeKind.RunLibraryScript);
        var rerun = Assert.Single(graph.Nodes, node => node.Kind == FlowNodeKind.RerunOriginalExecution);
        var recovered = Assert.Single(graph.Nodes, node => node.Kind == FlowNodeKind.Finish);
        Assert.Equal(1, rerun.Rerun!.MaximumAttempts);
        Assert.Equal(rerun.Id, Assert.Single(graph.Edges, edge => edge.SourceNodeId == repair.Id &&
            edge.SourcePort == FlowNodeCatalogue.Succeeded).TargetNodeId);
        Assert.Equal(recovered.Id, Assert.Single(graph.Edges, edge => edge.SourceNodeId == rerun.Id &&
            edge.SourcePort == FlowNodeCatalogue.Succeeded).TargetNodeId);
        Assert.All(graph.Edges.Where(edge => edge.SourceNodeId == rerun.Id && edge.SourcePort != FlowNodeCatalogue.Succeeded),
            edge => Assert.NotEqual(recovered.Id, edge.TargetNodeId));
        Assert.DoesNotContain(graph.Edges, edge => edge.SourceNodeId == repair.Id && edge.TargetNodeId == recovered.Id);
    }

    [Fact]
    public void Request_unknown_and_authoritative_timeout_keep_distinct_messages_and_never_rerun()
    {
        var graph = FlowOverhaulTemplates.CreateDraft(FlowOverhaulTemplates.RequestTimeoutUnknown);
        var source = Assert.Single(graph.Nodes, node => node.Kind == FlowNodeKind.ExecutionEvent);
        Assert.Contains(FlowExecutionOutcome.Unknown, source.ExecutionTrigger!.Outcomes);
        Assert.Contains(FlowExecutionOutcome.TimedOut, source.ExecutionTrigger.Outcomes);
        Assert.DoesNotContain(graph.Nodes, node => node.Kind is FlowNodeKind.RunJob or FlowNodeKind.RunLibraryScript or
            FlowNodeKind.RerunOriginalExecution or FlowNodeKind.InvestigateWithAi);
        var condition = Assert.Single(graph.Nodes, node => node.Kind == FlowNodeKind.Condition);
        Assert.Equal(FlowNodeCatalogue.TimedOut, condition.Predicate!.Value.GetString());
        var mappingIds = graph.Edges.Where(edge => edge.SourceNodeId == condition.Id).Select(edge => edge.TargetNodeId).ToArray();
        Assert.Equal(2, mappingIds.Distinct().Count());
        Assert.Contains(graph.Nodes, node => node.Mapping?.DescriptionTemplate.Contains("not a definitive failure or timeout", StringComparison.Ordinal) == true);
    }

    [Theory]
    [InlineData(FlowOverhaulTemplates.ExecutionFailureIncident, FlowExecutionOutcome.Failed, true)]
    [InlineData(FlowOverhaulTemplates.ExecutionFailureIncident, FlowExecutionOutcome.Succeeded, false)]
    [InlineData(FlowOverhaulTemplates.RequestTimeoutUnknown, FlowExecutionOutcome.TimedOut, true)]
    [InlineData(FlowOverhaulTemplates.RequestTimeoutUnknown, FlowExecutionOutcome.Unknown, false)]
    public void Template_conditions_evaluate_real_canonical_event_outcomes(string templateId,
        FlowExecutionOutcome outcome, bool expected)
    {
        var graph = FlowOverhaulTemplates.CreateDraft(templateId);
        var predicate = Assert.Single(graph.Nodes, node => node.Kind == FlowNodeKind.Condition).Predicate!;
        var time = new DateTimeOffset(2026, 11, 5, 12, 0, 0, TimeSpan.Zero);
        var source = new FlowExecutionEventDto(Guid.NewGuid(), Guid.NewGuid(), 17, FlowExecutionSourceKind.Request,
            new("42", "Synthetic execution", "4", new string('a', 64)), "9007199254740993", "attempt-1", new(null, "Synthetic endpoint"), outcome,
            outcome.ToString(), time, time);
        var result = FlowValueEvaluation.Matches(predicate, source, null, new Dictionary<Guid, JsonElement>());
        Assert.True(result.Available, result.Code);
        Assert.Equal(expected, result.Result);
    }

    [Fact]
    public void Template_instances_do_not_share_node_edge_or_action_identity()
    {
        var first = FlowOverhaulTemplates.CreateDraft(FlowOverhaulTemplates.ScriptRecovery);
        var second = FlowOverhaulTemplates.CreateDraft(FlowOverhaulTemplates.ScriptRecovery);
        Assert.Empty(first.Nodes.Select(node => node.Id).Intersect(second.Nodes.Select(node => node.Id)));
        Assert.Empty(first.Edges.Select(edge => edge.Id).Intersect(second.Edges.Select(edge => edge.Id)));
        Assert.Throws<ArgumentException>(() => FlowOverhaulTemplates.CreateDraft("unsupported-template"));
    }

    private static FlowGraphDto ConfigureSynthetic(FlowGraphDto graph) => graph with
    {
        Nodes = graph.Nodes.Select(node =>
        {
            if (node.Kind is FlowNodeKind.CreateIncident or FlowNodeKind.InvestigateWithAi)
                node = node with { ConnectorId = Guid.Parse("11111111-1111-4111-8111-111111111111"), ConnectorRevision = 1 };
            if (node.Kind == FlowNodeKind.ActionGroup)
                node = node with { Actions = [new(Guid.NewGuid(), FlowActionKind.Discord,
                    Guid.Parse("22222222-2222-4222-8222-222222222222"), 1)] };
            if (node.Kind == FlowNodeKind.RunLibraryScript)
                node = node with { ExecutionAction = new(FlowExecutionSourceKind.Script,
                    new("91", "Synthetic approved script", "4", new string('a', 64)))
                    { PinnedSnapshotReference = "synthetic-test-pin", Parameters = [] } };
            if (node.ExecutionTrigger?.Scope == FlowExecutionScope.SelectedDefinitions)
                node = node with { ExecutionTrigger = node.ExecutionTrigger with
                    { DefinitionReferences = [new(node.ExecutionTrigger.Sources.Single(), "91")] } };
            return node;
        }).ToArray()
    };
}
