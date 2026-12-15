using System.Text.Json;

namespace NetRatel.Shared.Contracts.Flows;

public sealed record FlowAlertTemplateRequest(string TemplateId);

public static partial class FlowOverhaulTemplates
{
    public const string UnifiedAlertIncident = "unified-alert-incident";
    public const string InfrastructureIncident = "infrastructure-incident";
    public const string SensorIncident = "sensor-incident";
    private const string MonitoringCategory = "Monitoring & sensors";

    private static FlowTemplateDescriptorDto[] AlertStarters() =>
    [
        new(UnifiedAlertIncident, "Unified alert to incident",
            "Route infrastructure monitoring and synthetic sensors to separate RatelDesk reports. Share a queue or choose different destinations.",
            2, ["Review both connections, queues and report revisions"])
        { Category = MonitoringCategory, Trigger = "Alert raised", ActionSummary = "Check source, map evidence, create one incident" },
        new(InfrastructureIncident, "Infrastructure-only alert to incident",
            "Report monitoring measurements and thresholds. Synthetic sensor alerts finish without delivery.",
            2, ["RatelDesk connection and infrastructure report"])
        { Category = MonitoringCategory, Trigger = "Infrastructure monitoring", ActionSummary = "Map infrastructure evidence and create an incident" },
        new(SensorIncident, "Sensor-only alert to incident",
            "Report synthetic sensor checks and outcomes. Infrastructure alerts finish without delivery.",
            2, ["RatelDesk connection and synthetic sensor report"])
        { Category = MonitoringCategory, Trigger = "Synthetic sensor", ActionSummary = "Map probe evidence and create an incident" }
    ];

    private static FlowGraphDto AlertBranches(string template)
    {
        var alert = Node(FlowNodeKind.AlertRaised, "Alert raised", 20, 260);
        var source = Node(FlowNodeKind.Condition, "Infrastructure monitoring?", 340, 260) with
        {
            Predicate = new(new(FlowInputSource.Event, FlowDataType.Text, FlowAlertRoutes.SourcePath),
                FlowComparison.Equal, JsonSerializer.SerializeToElement(FlowAlertRoutes.Infrastructure))
        };
        var nodes = new List<FlowNodeDto> { alert, source };
        var edges = new List<FlowEdgeDto> { Edge(alert, FlowNodeCatalogue.Event, source) };
        AddBranch(false, template == SensorIncident, 80);
        AddBranch(true, template == InfrastructureIncident, 460);
        return Graph(nodes, edges);

        void AddBranch(bool sensor, bool filter, double y)
        {
            var port = sensor ? FlowNodeCatalogue.False : FlowNodeCatalogue.True;
            if (filter)
            {
                var finish = Node(FlowNodeKind.Finish, sensor ? "Skip synthetic sensors" : "Skip infrastructure alerts", 660, y);
                nodes.Add(finish);
                edges.Add(Edge(source, port, finish));
                return;
            }
            var mapping = Node(FlowNodeKind.MapIncident, sensor ? "Map sensor evidence" : "Map infrastructure evidence", 660, y) with
            {
                Mapping = sensor
                    ? new("{ruleName} · {sensorStatus}",
                        "{sensorType} · {sensorCondition}\nProbe: {sensorLocation}\nOutcome: {sensorStatus}\nResult: {sensorFailure}\nConsecutive checks: {input.count}\nObserved: {occurredAt}")
                    : new(FlowMonitoringMappingFields.Title, FlowMonitoringMappingFields.Description),
                Inputs = sensor ? new Dictionary<string, FlowInputBindingDto>
                {
                    ["count"] = new(FlowInputSource.Event, FlowDataType.Number, "alert.sensorConsecutiveCount")
                } : null
            };
            var action = Node(FlowNodeKind.CreateIncident, sensor ? "Create sensor incident" : "Create infrastructure incident", 980, y);
            nodes.Add(mapping);
            nodes.Add(action);
            edges.Add(Edge(source, port, mapping));
            edges.Add(Edge(mapping, FlowNodeCatalogue.Result, action));
        }
    }
}
