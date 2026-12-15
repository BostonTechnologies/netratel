using System.Text.Json;
using AutomationTrace.Contracts;

namespace NetRatel.Shared.Contracts.Flows;

/// <summary>
/// Projection of a validated graph for one alert source. Only the trusted event discriminator
/// can eliminate an edge. A future or data-dependent condition keeps both outcomes in scope.
/// </summary>
public static class FlowAlertRoutes
{
    public const string SourcePath = "alert.source";
    public const string Infrastructure = "Infrastructure";
    public const string Sensors = "Sensors";

    public static string Source(bool sensor) => sensor ? Sensors : Infrastructure;

    public static bool? SourceDecision(FlowNodeDto node, bool sensor)
    {
        if (node.Kind != FlowNodeKind.Condition) return null;
        var (comparison, expected) = node switch
        {
            { Predicate: { Input: { Source: FlowInputSource.Event, Path: SourcePath, DataType: FlowDataType.Text },
                Value.ValueKind: JsonValueKind.String } predicate } => (predicate.Comparison, predicate.Value.GetString()),
            { Predicate: null, Condition: { Field: FlowValueField.Source } condition } => (condition.Comparison, condition.TextValue),
            _ => (default, null)
        };
        if (expected is not (Infrastructure or Sensors)) return null;
        return comparison switch
        {
            FlowComparison.Equal => Source(sensor) == expected,
            FlowComparison.NotEqual => Source(sensor) != expected,
            _ => null
        };
    }

    public static HashSet<Guid> ReachableNodes(FlowGraphDto graph, bool sensor)
    {
        var nodes = graph.Nodes.ToDictionary(node => node.Id);
        var edges = graph.Edges.ToLookup(edge => edge.SourceNodeId);
        var queue = new Queue<Guid>(graph.Nodes.Where(node => node.Kind == FlowNodeKind.AlertRaised).Select(node => node.Id));
        var reached = new HashSet<Guid>();
        while (queue.TryDequeue(out var id))
        {
            if (!nodes.TryGetValue(id, out var node) || !reached.Add(id)) continue;
            var decision = SourceDecision(node, sensor);
            if (graph.SchemaVersion == FlowLimits.SchemaVersion && decision == false) continue;
            foreach (var edge in edges[id])
            {
                if (graph.SchemaVersion == FlowGraphV2Limits.SchemaVersion && decision is { } takeTrue &&
                    edge.SourcePort != (takeTrue ? FlowNodeCatalogue.True : FlowNodeCatalogue.False)) continue;
                queue.Enqueue(edge.TargetNodeId);
            }
        }
        return reached;
    }

    public static IEnumerable<(Guid NodeId, FlowActionTargetDto Action)> ReachableActions(FlowGraphDto graph, bool sensor)
    {
        var reached = ReachableNodes(graph, sensor);
        foreach (var node in graph.Nodes.Where(node => reached.Contains(node.Id)))
            foreach (var action in FlowGraphValidator.ActionTargets(graph with { Nodes = [node] }))
                yield return (node.Id, action);
    }

    public static bool FiltersSource(FlowGraphDto graph, bool sensor) =>
        !ReachableActions(graph, sensor).Any() && ReachableActions(graph, !sensor).Any();

    public static bool Compatible(IncidentPresentationReference? report, bool sensor)
    {
        if (report is not { SchemaVersion: AutomationTraceContract.AlertContextVersion }) return true;
        if (report.Mode == "netratel")
            return report.TemplateId.StartsWith(sensor ? "sensor:" : "monitoring:", StringComparison.Ordinal);
        return report.TemplateId == (sensor ? AutomationTraceContract.SensorReportTemplate : AutomationTraceContract.MonitoringReportTemplate);
    }

    public static FlowValidationIssueDto? SourceIssue(FlowGraphDto graph, bool sensor) =>
        SourceIssues(graph, sensor).FirstOrDefault();

    private static IEnumerable<FlowValidationIssueDto> SourceIssues(FlowGraphDto graph, bool sensor)
    {
        foreach (var (nodeId, action) in ReachableActions(graph, sensor))
            if (action.IncidentPresentation is { } report && !Compatible(report, sensor))
                yield return new("incident_template_source_incompatible", nodeId)
                {
                    ActionId = action.Id, AlertSource = Source(sensor),
                    Report = report.Mode == "netratel" ? "NetRatel custom report" :
                        report.TemplateId == AutomationTraceContract.SensorReportTemplate ? "Synthetic sensor report" : "Infrastructure monitoring report",
                    ReportRevision = report.Revision
                };
    }

    // A single unbranched typed report can still publish for its own source. An incompatible
    // split or an exclusively wrong branch must fail even if the other source simply finishes.
    public static FlowValidationIssueDto? PublicationIssue(FlowGraphDto graph)
    {
        if (!graph.Nodes.Any(node => node.Kind == FlowNodeKind.AlertRaised)) return null;
        // A typed source split is new authoring. Require a reviewed choice for each path,
        // including an explicit standard presentation. Older omitted references remain valid.
        if (graph.Nodes.Any(node => node.Predicate?.Input.Path == SourcePath))
            foreach (var sensor in new[] { false, true })
                foreach (var (node, action) in ReachableActions(graph, sensor))
                    if (action is { Kind: FlowActionKind.RatelDeskIncident, IncidentPresentation: null })
                        return new("incident_template_required", node) { ActionId = action.Id, AlertSource = Source(sensor) };

        var monitoring = SourceIssues(graph, sensor: false).ToArray();
        var sensors = SourceIssues(graph, sensor: true).ToArray();
        if (monitoring.Length > 0 && sensors.Length > 0) return monitoring[0];
        if (monitoring.Length + sensors.Length == 0) return null;
        var other = ReachableNodes(graph, sensor: monitoring.Length > 0);
        return (monitoring.Length > 0 ? monitoring : sensors).FirstOrDefault(issue =>
            issue.NodeId is { } id && !other.Contains(id));
    }
}
