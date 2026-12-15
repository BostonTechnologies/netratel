using System.Text.Json;
using AutomationTrace.Contracts;
using AwesomeAssertions;
using NetRatel.Application.Flows;
using NetRatel.Application.Monitoring;
using NetRatel.Infrastructure.Flows;
using NetRatel.Shared.Contracts.Flows;
using NetRatel.Shared.Contracts.Monitoring;
using NetRatel.Shared.Contracts.Sensors;
using Xunit;

namespace NetRatel.Tests.Flows;

public sealed class FlowAlertRouteTests
{
    internal static IncidentPresentationReference Report(bool sensor) => new("template",
        sensor ? AutomationTraceContract.SensorReportTemplate : AutomationTraceContract.MonitoringReportTemplate,
        "2", AutomationTraceContract.AlertContextVersion, new('a', 64), new('b', 64));

    internal static FlowGraphDto Reviewed(string template = FlowOverhaulTemplates.UnifiedAlertIncident, bool shared = false)
    {
        var graph = FlowOverhaulTemplates.CreateDraft(template);
        var sensors = FlowAlertRoutes.ReachableNodes(graph, sensor: true);
        return graph with { Nodes = graph.Nodes.Select(node => node.Kind != FlowNodeKind.CreateIncident ? node : node with
        {
            ConnectorId = FlowTestData.ConnectorId, ConnectorRevision = 1,
            SupportGroup = !shared && sensors.Contains(node.Id) ? new("apps", "Applications") : new("ops", "Operations"),
            IncidentPresentation = Report(sensors.Contains(node.Id))
        }).ToArray() };
    }

    internal static FlowEventDataDto Alert(bool sensor)
    {
        if (!sensor) return FlowTestData.EventData("Synthetic sensor", 95);
        var id = Guid.NewGuid();
        var condition = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;
        return new(Guid.Empty, id, "API availability", "Server", SensorMonitoringRule.ResourcePrefix + condition.ToString("N"),
            nameof(MonitoringMetricKind.SyntheticSensor), "Critical", null, null, now)
        {
            Sensor = new(new(id, condition, new(SensorSourceKind.Server)), SensorKind.Http, "HTTP endpoint", "Expected status", "Server",
                new(Guid.NewGuid(), now, SensorOutcome.Down, SensorFailure.UnexpectedStatus, new(TotalMilliseconds: 12, HttpStatus: 503), 3))
        };
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Source_predicate_and_map_are_identical_in_preview_and_admission(bool sensor)
    {
        var graph = Reviewed();
        FlowGraphV2Validator.ValidatePublished(graph).Issues.Should().BeEmpty();
        FlowGraphV2Validator.ValidateComplete(graph).Issues.Should().BeEmpty();
        MonitoringFlowRouteAuthorization.SupportsAlertSource(graph, sensor).Should().BeTrue();
        var action = FlowAlertRoutes.ReachableActions(graph, sensor).Single().Action;
        action.IncidentPresentation.Should().Be(Report(sensor));
        action.SupportGroup!.Id.Should().Be(sensor ? "apps" : "ops");
        var preview = FlowExecutionPreview.DryRun(new(graph, Alert: Alert(sensor)), 17);
        preview.Valid.Should().BeTrue();
        preview.VisitedNodeIds.Should().HaveCount(4).And.EndWith(action.Id);
        preview.Trace!.Steps[1].SelectedPort.Should().Be(sensor ? FlowNodeCatalogue.False : FlowNodeCatalogue.True);
        if (sensor) preview.Incident!.Description.Should().Contain("Consecutive checks: 3").And.Contain("UnexpectedStatus");
        else preview.Incident!.Description.Should().Contain("95");
    }

    [Theory]
    [InlineData(FlowOverhaulTemplates.InfrastructureIncident, true)]
    [InlineData(FlowOverhaulTemplates.SensorIncident, false)]
    public void Single_source_starters_intentionally_finish_without_an_action(string template, bool filtered)
    {
        var graph = Reviewed(template);
        FlowGraphV2Validator.ValidateComplete(graph).Issues.Should().BeEmpty();
        var preview = FlowExecutionPreview.DryRun(new(graph, Alert: Alert(filtered)), 17);
        preview.Valid.Should().BeTrue();
        preview.Incident.Should().BeNull();
        preview.VisitedNodeIds.Should().EndWith(graph.Nodes.Single(node => node.Kind == FlowNodeKind.Finish).Id);
        FlowAlertRoutes.FiltersSource(graph, filtered).Should().BeTrue();
        FlowAlertRoutes.ReachableActions(graph, filtered).Should().BeEmpty();
        FlowAlertRoutes.ReachableActions(graph, !filtered).Should().ContainSingle();
    }

    [Fact]
    public void Typed_split_requires_an_explicit_reviewed_presentation_even_with_a_known_destination()
    {
        var original = Reviewed();
        var action = original.Nodes[^1];
        var graph = original with { Nodes = [..original.Nodes.SkipLast(1), action with { IncidentPresentation = null }] };
        FlowGraphV2Validator.ValidateDraft(graph).Issues.Should().BeEmpty();
        var missing = FlowGraphV2Validator.ValidateComplete(graph).Issues.Should().ContainSingle().Which;
        missing.Code.Should().Be("incident_template_required");
        missing.ActionId.Should().Be(action.Id);
        missing.AlertSource.Should().Be("Sensors");
    }

    [Fact]
    public void Untrusted_or_ambiguous_discriminators_cannot_hide_a_reachable_mismatch()
    {
        var graph = Reviewed();
        var predicate = graph.Nodes[1].Predicate!;
        FlowGraphDto Change(FlowPredicateDto changed) => graph with
            { Nodes = [graph.Nodes[0], graph.Nodes[1] with { Predicate = changed }, ..graph.Nodes.Skip(2)] };
        var unknown = Change(predicate with { Value = JsonSerializer.SerializeToElement("Other") });
        FlowGraphV2Validator.ValidateComplete(unknown).Issues.Should().Contain(issue => issue.Code == "alert-source-condition");
        var ambiguous = Change(predicate with { Input = predicate.Input with { Path = "alert.clientName" } });
        FlowGraphV2Validator.ValidateComplete(ambiguous).Issues.Should().Contain(issue => issue.Code == "incident_template_source_incompatible");
        var reversed = Change(predicate with { Comparison = FlowComparison.NotEqual });
        FlowGraphV2Validator.ValidateComplete(reversed).Issues.Should().Contain(issue => issue.Code == "incident_template_source_incompatible");
        var alert = Alert(true);
        foreach (var spoofed in new[] { alert with { Sensor = null }, alert with { AgentId = Guid.NewGuid() },
            alert with { RuleId = Guid.NewGuid() }, alert with { Metric = "CpuUsagePercent" } })
        {
            var preview = FlowExecutionPreview.DryRun(new(graph, Alert: spoofed), 17);
            preview.Code.Should().Be("preview-source-invalid");
            preview.VisitedNodeIds.Should().BeEmpty();
        }
    }

    [Fact]
    public void Missing_sensor_measurements_are_unavailable_instead_of_zero_or_a_match()
    {
        var input = new FlowInputBindingDto(FlowInputSource.Event, FlowDataType.Number, "alert.sensorHttpStatus");
        var outputs = new Dictionary<Guid, JsonElement>();
        FlowValueEvaluation.Resolve(input, null, Alert(true), outputs).Value!.Value.GetInt32().Should().Be(503);
        var absent = FlowValueEvaluation.Resolve(input, null, Alert(false), outputs);
        absent.Code.Should().Be("captured-null");
        absent.Value!.Value.ValueKind.Should().Be(JsonValueKind.Null);
        FlowValueEvaluation.Matches(new(input, FlowComparison.NotEqual, JsonSerializer.SerializeToElement(200)),
            null, Alert(false), outputs).Should().Be(new FlowPredicateEvaluation(false, false, "predicate-null"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Single_typed_action_in_legacy_group_reports_the_exact_incompatible_action(bool sensor)
    {
        var original = FlowTestData.GroupGraph();
        var group = original.Nodes[^1];
        var action = group.Actions![0] with { IncidentPresentation = Report(sensor) };
        var graph = original with { Nodes = [..original.Nodes.SkipLast(1), group with { Actions = [action, ..group.Actions.Skip(1)] }] };
        var hash = FlowGraphSerialization.Hash(graph);
        FlowGraphValidator.ValidateComplete(graph).Issues.Should().BeEmpty();
        FlowAlertRoutes.SourceIssue(graph, sensor).Should().BeNull();
        var issue = FlowAlertRoutes.SourceIssue(graph, !sensor)!;
        issue.NodeId.Should().Be(group.Id);
        issue.ActionId.Should().Be(action.Id);
        issue.ReportRevision.Should().Be("2");
        issue.AlertSource.Should().Be(FlowAlertRoutes.Source(!sensor));
        FlowGraphSerialization.Hash(graph).Should().Be(hash);
    }

    [Fact]
    public void Legacy_source_filter_stops_before_an_incompatible_action_and_generic_reports_still_admit_both_sources()
    {
        var original = FlowTestData.Graph(withCondition: true);
        var filter = original.Nodes[1] with { Condition = new(FlowValueField.Source, FlowComparison.Equal, TextValue: "Sensors") };
        var action = original.Nodes[^1] with { IncidentPresentation = Report(true) };
        var graph = original with { Nodes = [original.Nodes[0], filter, original.Nodes[2], action] };
        FlowGraphValidator.ValidateComplete(graph).Issues.Should().BeEmpty();
        FlowPureEvaluation.DryRun(new(graph, Alert(false))).Skipped.Should().BeTrue();
        FlowAlertRoutes.ReachableActions(graph, sensor: false).Should().BeEmpty();
        var generic = Report(false) with { SchemaVersion = AutomationTraceContract.ContextVersion, TemplateId = "system-alert", Revision = "1" };
        FlowAlertRoutes.Compatible(generic, true).Should().BeTrue();
        FlowAlertRoutes.Compatible(generic, false).Should().BeTrue();
        var authored = Report(false) with { Mode = "netratel", TemplateId = "sensor:example" };
        FlowAlertRoutes.Compatible(authored, true).Should().BeTrue();
        FlowAlertRoutes.Compatible(authored, false).Should().BeFalse();
    }
}
