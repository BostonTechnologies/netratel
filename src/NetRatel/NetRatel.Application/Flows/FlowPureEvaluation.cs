using System.Globalization;
using System.Text;
using NetRatel.Shared.Contracts.Flows;
using NetRatel.Shared.Contracts.Monitoring;
using NetRatel.Shared.Contracts.Sensors;

namespace NetRatel.Application.Flows;

/// <summary>Pure DTO evaluation for dry run. No runtime, connector or persisted execution seam is referenced.</summary>
public static class FlowPureEvaluation
{
    public static FlowDryRunResultDto DryRun(FlowDryRunRequest request)
    {
        var validation = FlowGraphValidator.ValidateComplete(request.Graph);
        if (!validation.Valid || !ValidEventData(request.Input)) return new(false, false, "invalid-draft", null, [], validation.Issues);
        if (FlowAlertRoutes.SourceIssue(request.Graph, request.Input.Sensor is not null) is { } issue)
            return new(false, false, issue.Code, null, [], [issue]);
        var nodes = request.Graph.Nodes.ToDictionary(node => node.Id);
        var edges = request.Graph.Edges.ToDictionary(edge => edge.SourceNodeId);
        var current = request.Graph.Nodes.Single(node => node.Kind == FlowNodeKind.AlertRaised);
        var visited = new List<Guid>(); FlowIncidentFieldsDto? fields = null;
        var trace = new FlowPreviewTrace(request.Graph);
        var traceOpen = true;
        while (true)
        {
            visited.Add(current.Id);
            edges.TryGetValue(current.Id, out var edge);
            if (current.Kind == FlowNodeKind.Condition && !Matches(current.Condition!, request.Input))
            {
                if (traceOpen) trace.Add(current, new { Event = request.Input, current.Condition }, false, FlowTraceStepStatus.Skipped, "condition-false");
                return new(true, true, "condition-false", null, visited, []) { Trace = trace.Build() };
            }
            if (current.Kind == FlowNodeKind.MapIncident)
            {
                try { fields = Map(current.Mapping!, request.Input); }
                catch (InvalidOperationException error) when (error.Message == "mapping-output-limit")
                {
                    if (traceOpen) trace.Add(current, new { Event = request.Input, current.Mapping }, null, FlowTraceStepStatus.Failed,
                        "failed", outputUnavailable: true, errorCode: "mapping-output-limit");
                    return new(false, false, "mapping-output-limit", null, visited, [new("mapping-output-limit", current.Id)]) { Trace = trace.Build() };
                }
            }
            if (traceOpen)
            {
                switch (current.Kind)
                {
                    case FlowNodeKind.AlertRaised:
                        trace.Add(current, request.Input, request.Input, FlowTraceStepStatus.Completed, "event", edge);
                        break;
                    case FlowNodeKind.Condition:
                        trace.Add(current, new { Event = request.Input, current.Condition }, true, FlowTraceStepStatus.Completed, "condition-true", edge);
                        break;
                    case FlowNodeKind.MapIncident:
                        trace.Add(current, new { Event = request.Input, current.Mapping }, fields, FlowTraceStepStatus.Completed, "mapped", edge);
                        break;
                    default:
                        trace.Add(current, new { Event = request.Input, Incident = fields }, null, FlowTraceStepStatus.Planned,
                            "sample-result-unavailable", outputUnavailable: true);
                        traceOpen = false;
                        break;
                }
            }
            // Keep the historical schema-1 summary for existing clients. The new trace stops at the first
            // external action; downstream outcomes are unavailable without an explicit sample result.
            if (edge is null) break;
            current = nodes[edge.TargetNodeId];
        }
        return fields is null
            ? new(false, false, "mapping-required", null, visited, []) { Trace = trace.Build() }
            : new(true, false, "inert-preview", fields, visited, []) { Trace = trace.Build() };
    }
    public static bool ValidEventData(FlowEventDataDto? data) => data is not null && data.RuleId != Guid.Empty &&
        (data.AgentId != Guid.Empty || ValidOfflineSummary(data) || data.Sensor is not null) &&
        (data.Sensor is null ? data.Metric != nameof(MonitoringMetricKind.SyntheticSensor) : ValidSensor(data, data.Sensor)) &&
        (data.OfflineSummary is null || ValidOfflineSummary(data)) &&
        (data.Presentation is null || MonitoringPresentationSnapshot.IsValid(data.Presentation) && data.Presentation.AgentId == data.AgentId && data.Presentation.RuleId == data.RuleId) &&
        new[] { data.RuleName, data.ClientName, data.Resource, data.Metric, data.Severity }.All(value => FlowGraphValidator.IsBoundedText(value, FlowLimits.MaximumEventTextLength)) &&
        (data.ServiceState is null || FlowGraphValidator.IsBoundedText(data.ServiceState, 128)) &&
        (data.NumericValue is null || double.IsFinite(data.NumericValue.Value)) && data.ObservedAtUtc != default;

    private static bool ValidOfflineSummary(FlowEventDataDto data) => data.Resource == MonitoringOfflinePresentation.ResourceKey &&
        data.Metric == "ClientOffline" && MonitoringOfflinePresentation.IsValid(data.OfflineSummary);

    private static bool ValidSensor(FlowEventDataDto data, FlowSensorEventDto sensor) =>
        sensor is { Origin.Source: not null, Evidence.Measurements: not null } &&
        data.OfflineSummary is null && data.Metric == nameof(MonitoringMetricKind.SyntheticSensor) &&
        sensor.Origin.SensorId == data.RuleId && sensor.Origin.ConditionId != Guid.Empty && sensor.Evidence.PollId != Guid.Empty &&
        (sensor.Origin.Source is { Kind: SensorSourceKind.Server, AgentId: null } ||
            sensor.Origin.Source is { Kind: SensorSourceKind.Client, AgentId: { } agent } && agent != Guid.Empty) &&
        (sensor.Origin.Source.AgentId ?? Guid.Empty) == data.AgentId &&
        data.Resource == Monitoring.SensorMonitoringRule.ResourcePrefix + sensor.Origin.ConditionId.ToString("N") &&
        FlowGraphValidator.IsBoundedText(sensor.Target, 288) && FlowGraphValidator.IsBoundedText(sensor.Condition, 128) &&
        FlowGraphValidator.IsBoundedText(sensor.Location, 256) && sensor.Evidence.ConsecutiveCount is >= 1 and <= 20 &&
        NetRatel.Shared.Sensors.SensorResultValidation.Valid(sensor.Type,
            new(sensor.Evidence.Outcome, sensor.Evidence.Failure, sensor.Evidence.Measurements));

    public static bool Matches(FlowConditionDto condition, FlowEventDataDto input)
    {
        if (condition.Field is FlowValueField.NumericValue or FlowValueField.SensorLatency)
        {
            var value = condition.Field == FlowValueField.NumericValue ? input.NumericValue : input.Sensor?.Evidence.Measurements.TotalMilliseconds;
            if (value is not { } actual || condition.NumericValue is not { } expected) return false;
            return condition.Comparison switch { FlowComparison.Equal => actual == expected, FlowComparison.NotEqual => actual != expected,
                FlowComparison.GreaterThan => actual > expected, FlowComparison.GreaterThanOrEqual => actual >= expected,
                FlowComparison.LessThan => actual < expected, FlowComparison.LessThanOrEqual => actual <= expected, _ => false };
        }
        var text = condition.Field switch { FlowValueField.Severity => input.Severity, FlowValueField.Metric => input.Metric,
            FlowValueField.Resource => input.Resource, FlowValueField.RuleName => input.RuleName, FlowValueField.ClientName => input.ClientName,
            FlowValueField.ServiceState => input.ServiceState,
            FlowValueField.Source => FlowAlertRoutes.Source(input.Sensor is not null),
            FlowValueField.SensorType => input.Sensor?.Type.ToString(), FlowValueField.SensorCondition => input.Sensor?.Condition,
            FlowValueField.SensorLocation => input.Sensor?.Location, FlowValueField.SensorStatus => input.Sensor?.Evidence.Outcome.ToString(),
            FlowValueField.SensorFailure => input.Sensor?.Evidence.Failure.ToString(), _ => null };
        if (text is null) return false;
        var equal = string.Equals(text, condition.TextValue, StringComparison.Ordinal);
        return condition.Comparison == FlowComparison.Equal ? equal : condition.Comparison == FlowComparison.NotEqual && !equal;
    }
    public static FlowIncidentFieldsDto Map(FlowIncidentMappingDto mapping, FlowEventDataDto input, FlowAiResultDto? ai = null)
    {
        if (input.Presentation is not null && FlowMonitoringMappingFields.IsHistoricalStock(mapping))
            mapping = mapping with { TitleTemplate = FlowMonitoringMappingFields.Title, DescriptionTemplate = FlowMonitoringMappingFields.Description };
        var title = Expand(mapping.TitleTemplate, input, ai); var description = Expand(mapping.DescriptionTemplate, input, ai);
        if (input.OfflineSummary is { } offline && !description.Contains(offline.Summary, StringComparison.Ordinal))
            description += "\n\n" + offline.Summary;
        if (ai is not null)
        {
            var section = "\n\nAI investigation\nOutcome: " + ai.Status + "\nObserved: " + ai.ObservedAtUtc.ToString("O", CultureInfo.InvariantCulture) +
                (ai.InvestigationId == Guid.Empty ? "\nInvestigation: Not started" : "\nInvestigation: /ai/ops?tenantId=" + ai.TenantId + "&investigation=" + ai.InvestigationId.ToString("D")) + "\nTurn: " + ai.MessageId.ToString("D");
            var findings = "";
            if (ai.Status == FlowAiResultStatus.Completed)
            {
                if (!string.IsNullOrWhiteSpace(ai.Summary)) findings += "\nSummary: " + ai.Summary;
                if (!string.IsNullOrWhiteSpace(ai.Evidence)) findings += "\nEvidence: " + ai.Evidence;
                if (!string.IsNullOrWhiteSpace(ai.Recommendations)) findings += "\nRecommendations: " + ai.Recommendations;
            }
            else findings += "\nNo successful AI findings were confirmed. The original monitoring alert is preserved above.";
            var available = FlowLimits.MaximumDescriptionLength - description.Length;
            if (available < section.Length + 80)
            {
                // An existing mapping can already use the receiver's whole description budget. Preserve every
                // measured fact separately and retain a labelled excerpt of that mapping so inserting AI still delivers.
                var original = description;
                var facts = "Original alert facts (measured monitoring data)\nTenant ID: " + ai.TenantId +
                    "\nRule ID: " + input.RuleId.ToString("D") + "\nAgent ID: " + input.AgentId.ToString("D") +
                    "\nRule: " + input.RuleName + "\nClient: " + input.ClientName + "\nResource: " + input.Resource +
                    "\nMetric: " + input.Metric + "\nSeverity: " + input.Severity +
                    "\nValue: " + (input.NumericValue?.ToString("R", CultureInfo.InvariantCulture) ?? "Unknown") +
                    "\nService: " + (input.ServiceState ?? "Unknown") + "\nObserved: " + input.ObservedAtUtc.ToString("O", CultureInfo.InvariantCulture);
                if (input.OfflineSummary is { } summary)
                    facts += "\nOffline count: " + summary.OfflineCount + "\nMonitored count: " + summary.MonitoredCount +
                        "\nSuppressed count: " + summary.SuppressedCount + "\nOffline clients: " + (summary.Truncated ? "Names omitted in the original snapshot" : summary.ClientNames);
                const string excerptLabel = "\n\nOriginal mapped description (excerpt):\n";
                const string retained = "\n[Full original alert and mapping retained in flow history.]";
                var cut = Math.Min(1024, Math.Max(0, FlowLimits.MaximumDescriptionLength - facts.Length - excerptLabel.Length - retained.Length - section.Length - 80));
                if (cut > 0 && char.IsHighSurrogate(original[cut - 1])) cut--;
                description = facts + excerptLabel + original[..cut] + retained;
                available = FlowLimits.MaximumDescriptionLength - description.Length;
            }
            if (section.Length + findings.Length > available)
            {
                const string omitted = "\n[Additional AI findings omitted to fit incident description.]";
                var cut = Math.Max(0, available - section.Length - omitted.Length);
                if (cut > 0 && char.IsHighSurrogate(findings[cut - 1])) cut--;
                findings = findings[..cut] + omitted;
            }
            description += section + findings;
        }
        if (!FlowGraphValidator.IsBoundedText(title, FlowLimits.MaximumTitleLength) || !FlowGraphValidator.IsBoundedText(description, FlowLimits.MaximumDescriptionLength, multiline: true))
            throw new InvalidOperationException("mapping-output-limit");
        return new(title, description, mapping.Priority);
    }
    private static string Expand(string template, FlowEventDataDto input, FlowAiResultDto? ai = null)
    {
        var output = new StringBuilder();
        for (var index = 0; index < template.Length; index++)
        {
            if (template[index] != '{') { output.Append(template[index]); continue; }
            var end = template.IndexOf('}', index + 1);
            if (end < 0) throw new InvalidOperationException("mapping-template");
            output.Append(FieldValue(template[(index + 1)..end], input, ai));
            index = end;
        }
        return output.ToString();
    }
    /// <summary>Resolves one historical alert placeholder without reinterpreting inserted text as a template.</summary>
    public static string FieldValue(string field, FlowEventDataDto input, FlowAiResultDto? ai = null) =>
        field switch { "ruleName" => input.RuleName, "clientName" => input.ClientName, "resource" => input.Resource,
                "alertTitle" => input.Presentation?.Title ?? $"{input.Severity}: {input.RuleName} on {input.ClientName}",
                "alertDetails" => input.Presentation?.Details ?? $"{input.RuleName}\nClient: {input.ClientName}\nResource: {input.Resource}\nMetric: {input.Metric}\nValue: {FieldValue("value", input)}\nService: {FieldValue("serviceState", input)}\nObserved: {FieldValue("occurredAt", input)}",
                "hostname" => input.Presentation?.Hostname ?? "", "tenantName" => input.Presentation?.TenantName ?? "",
                "clientUrl" => input.Presentation?.ClientUrl ?? "", "alertUrl" => input.Presentation?.AlertUrl ?? "",
                "formattedValue" => input.Presentation?.FormattedValue ?? FieldValue("value", input),
                "condition" => input.Presentation?.Condition ?? "", "recoveryCondition" => input.Presentation?.RecoveryCondition ?? "",
                "raisedAt" => input.Presentation?.RaisedAtUtc.ToString("O", CultureInfo.InvariantCulture) ?? "",
                "diskFree" => input.Presentation?.Disk is { } diskFree ? Monitoring.MonitoringIncidentPresentation.Bytes(diskFree.FreeBytes) : "",
                "diskTotal" => input.Presentation?.Disk is { } diskTotal ? Monitoring.MonitoringIncidentPresentation.Bytes(diskTotal.TotalBytes) : "",
                "metric" => input.Metric, "severity" => input.Severity, "value" => input.NumericValue?.ToString("R", CultureInfo.InvariantCulture) ?? "Unknown",
                "serviceState" => input.ServiceState ?? "Unknown", "occurredAt" => input.ObservedAtUtc.ToString("O", CultureInfo.InvariantCulture),
                "offlineSummary" => input.OfflineSummary?.Summary ?? "", "offlineCount" => input.OfflineSummary is { } offline
                    ? (offline.OfflineCount - offline.SuppressedCount).ToString(CultureInfo.InvariantCulture) : "0",
                "offlineClients" => input.OfflineSummary?.ClientNames ?? "",
                "source" => FlowAlertRoutes.Source(input.Sensor is not null),
                "sensorId" => input.Sensor?.Origin.SensorId.ToString("D") ?? "", "sensorType" => input.Sensor?.Type.ToString() ?? "",
                "sensorCondition" => input.Sensor?.Condition ?? "", "sensorTarget" => input.Sensor?.Target ?? "",
                "sensorLocation" => input.Sensor?.Location ?? "", "sensorStatus" => input.Sensor?.Evidence.Outcome.ToString() ?? "",
                "sensorFailure" => input.Sensor?.Evidence.Failure.ToString() ?? "",
                "sensorLatency" => input.Sensor?.Evidence.Measurements.TotalMilliseconds?.ToString("0.###", CultureInfo.InvariantCulture) ?? "",
                "aiSummary" => ai?.Status == FlowAiResultStatus.Completed ? ai.Summary ?? "" : "",
                "aiEvidence" => ai?.Status == FlowAiResultStatus.Completed ? ai.Evidence ?? "" : "",
                "aiRecommendations" => ai?.Status == FlowAiResultStatus.Completed ? ai.Recommendations ?? "" : "",
                "aiStatus" => ai?.Status.ToString() ?? "Pending",
                "aiObservedAt" => ai?.ObservedAtUtc.ToString("O", CultureInfo.InvariantCulture) ?? "",
                "aiInvestigationId" => ai?.InvestigationId.ToString("D") ?? "", _ => throw new InvalidOperationException("mapping-template") };

}
