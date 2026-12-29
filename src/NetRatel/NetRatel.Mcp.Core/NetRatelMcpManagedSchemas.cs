using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Schema;
using System.Text.Json.Serialization.Metadata;
using NetRatel.Shared.Contracts;
using NetRatel.Shared.Operations;
using NetRatel.Shared.Contracts.Flows;
using NetRatel.Shared.Contracts.Jobs;
using NetRatel.Shared.Contracts.Monitoring;

namespace NetRatel.Mcp.Core;

public static partial class NetRatelMcpToolDefinitions
{
    private static JsonObject JobTargetContractSchema(Type type)
    {
        var resolver = new DefaultJsonTypeInfoResolver();
        resolver.Modifiers.Add(ExcludeSavedAccountSchemaFields);
        var options = new JsonSerializerOptions(ManagedOperationCatalog.JsonOptions)
        { TypeInfoResolver = resolver };
        var schema = options.GetJsonSchemaAsNode(type);
        return InlineManagedSchema(schema, schema, new HashSet<string>(StringComparer.Ordinal))!.AsObject();
    }

    private static void ExcludeSavedAccountSchemaFields(JsonTypeInfo typeInfo)
    {
        var field = typeInfo.Type == typeof(JobExecutionPolicy) ? "runAs" :
            typeInfo.Type == typeof(UpdateClientMetadataRequest) ? "executionDefaults" : null;
        if (field is not null && typeInfo.Properties.SingleOrDefault(candidate => candidate.Name == field) is { } property)
            typeInfo.Properties.Remove(property);
    }

    private static RequestDefinition ManagedRequestSchema(ManagedOperationDescriptor operation)
    {
        var properties = new JsonObject();
        if (!operation.ControlPlane)
            properties["tenantId"] = new JsonObject { ["type"] = "integer", ["minimum"] = 1,
                ["maximum"] = int.MaxValue, ["description"] = "Exact authorized tenant ID from tenant discovery." };
        if (operation.DurableConfirmation)
        {
            var planDescription = operation.Tool == "netratel_client_releases"
                ? "Plan token returned by the preview of this exact release mutation."
                : "Plan token returned by the preview of this exact definition mutation.";
            properties["planToken"] = RequiredPatternString("planToken", planDescription, "^[A-Za-z0-9_-]{32,128}$", 128).Schema;
            properties["idempotencyKey"] = RequiredPatternString("idempotencyKey", "Idempotency key returned by the same preview.", "^[A-Za-z0-9_-]{32,128}$", 128).Schema;
        }
        foreach (var name in operation.RequiredProperties.Where(name => name == "agentId" || name == operation.IdProperty))
            properties[name] = new JsonObject { ["type"] = "string", ["format"] = "uuid",
                ["description"] = name == "agentId" ? "Persisted client UUID from this tenant, not its hostname." : "Exact object UUID from this tenant; use a new stable UUID when creating a rule/group." };
        if (operation.ResourceKey)
            properties["resourceKey"] = new JsonObject { ["type"] = "string", ["minLength"] = 1, ["maxLength"] = 2048,
                ["description"] = "Exact monitored resource key from the observed series." };
        if (operation.Paged)
        {
            properties["limit"] = new JsonObject { ["type"] = "integer", ["minimum"] = 1, ["maximum"] = 100, ["default"] = 50 };
            properties["cursor"] = new JsonObject { ["type"] = "string", ["maxLength"] = operation.MonitoringQuery ? MonitoringQueryLimits.MaximumCursorLength : 2048,
                ["description"] = "Opaque nextCursor from the preceding page; keep other filters unchanged." };
        }
        if (operation.MonitoringQuery)
        {
            properties["view"] = new JsonObject { ["type"] = "string", ["enum"] = operation.Operation == "events"
                ? new JsonArray("All") : new JsonArray(System.Enum.GetNames<MonitoringView>().Select(name => (JsonNode?)JsonValue.Create(name)).ToArray()),
                ["default"] = "All", ["description"] = "Additive full-result selection. Unfiltered reads include Healthy series." };
            properties["clientId"] = new JsonObject { ["type"] = "string", ["format"] = "uuid" };
            properties["severity"] = new JsonObject { ["type"] = "string", ["enum"] = new JsonArray("Information", "Warning", "Critical") };
            properties["text"] = new JsonObject { ["type"] = "string", ["maxLength"] = MonitoringQueryLimits.MaximumTextLength };
            properties["fromUtc"] = new JsonObject { ["type"] = "string", ["format"] = "date-time",
                ["description"] = "Inclusive UTC lower bound: RaisedAtUtc for series, event/audit AtUtc for history." };
            properties["toExclusiveUtc"] = new JsonObject { ["type"] = "string", ["format"] = "date-time",
                ["description"] = "Exclusive UTC upper bound. Convert inclusive local end dates to the next local day start first." };
            properties["sort"] = new JsonObject { ["type"] = "string", ["enum"] = operation.Operation == "events"
                ? new JsonArray("EventTimeDescending") : new JsonArray("SeriesIdentity") };
        }
        if (operation.Searchable)
            properties["search"] = new JsonObject { ["type"] = "string", ["maxLength"] = 256 };
        if (operation.OffsetPaged)
            properties["skip"] = new JsonObject { ["type"] = "integer", ["minimum"] = 0, ["maximum"] = 100_000,
                ["description"] = "Offset for bounded investigation history pages (100 records)." };
        if (operation.SequencePaged)
            properties["after"] = NonNegativeLongIdentifier("after", "Sequence of the last event actually received. Continue paging to lastSequence; retain decimal-string cursors exactly.").Schema;
        if (operation.ApprovalTarget)
            properties["callId"] = new JsonObject { ["type"] = "string", ["minLength"] = 1, ["maxLength"] = 256,
                ["description"] = "Exact callId from the investigation's pendingApprovals. Never invent an approval." };
        if (operation.DataType is { } dataType)
        {
            // The original dry-run accepts only the alert graph. Draft save and validation
            // expose both graph schema generations through the same typed request.
            var legacyFlowGraph = operation.Tool == "netratel_flows" && operation.Operation == "dry_run";
            var resolver = new DefaultJsonTypeInfoResolver();
            resolver.Modifiers.Add(ExcludeSavedAccountSchemaFields);
            if (legacyFlowGraph) resolver.Modifiers.Add(LegacyFlowSchemaMetadata);
            var options = new JsonSerializerOptions(ManagedOperationCatalog.JsonOptions)
            { TypeInfoResolver = resolver };
            var schema = options.GetJsonSchemaAsNode(dataType, new JsonSchemaExporterOptions
            {
                TreatNullObliviousAsNonNullable = true,
                TransformSchemaNode = (context, node) =>
                {
                    // Supported validator clients accept the object form of an unconstrained JSON value.
                    if (context.TypeInfo.Type == typeof(JsonElement) && node is JsonValue value &&
                        value.TryGetValue<bool>(out var unconstrained) && unconstrained)
                        return new JsonObject();
                    if (legacyFlowGraph && context.TypeInfo.Type == typeof(FlowNodeKind) &&
                        node is JsonObject enumSchema && enumSchema["enum"] is JsonArray)
                        enumSchema["enum"] = new JsonArray("AlertRaised", "Condition", "MapIncident", "CreateIncident", "ActionGroup", "InvestigateWithAi");
                    if (operation.Tool == "netratel_monitoring" && context.TypeInfo.Type == typeof(MonitoringConditionDto) && node is JsonObject condition)
                        AnnotateMonitoringCondition(condition);
                    return node;
                }
            });
            // Exported references are relative to the DTO root. Inline them
            // before embedding under the tool's operation-discriminated request.
            properties["data"] = InlineManagedSchema(schema, schema, new HashSet<string>(StringComparer.Ordinal));
            if (operation.Tool == "netratel_flows" && operation.Operation == "report_fields")
            {
                properties["data"]!["properties"]!["sourceKind"]!["enum"] = new JsonArray("monitoring", "sensor");
                properties["data"]!["description"] = "Read the tenant report field catalogue, synthetic sample names and a safe starter. Staff fields cannot appear in the primary message.";
            }
            if (operation.Tool == "netratel_flows" && operation.Operation is "save_report" or "validate_report" or "preview_report")
            {
                var definition = properties["data"]!["properties"]!["definition"]!;
                definition["properties"]!["sourceKind"]!["enum"] = new JsonArray("monitoring", "sensor");
                definition["description"] = "Use the starter from report_fields. Supply a subject and separate restricted primaryHtml and staffHtml fragments. Bind typed fields with {{alert.ruleName}}. Preview has no external effects.";
            }
            if (operation.Tool == "netratel_flows" && operation.Operation == "alert_template")
            {
                properties["data"]!["properties"]!["templateId"]!["enum"] = new JsonArray(
                    FlowOverhaulTemplates.UnifiedAlertIncident, FlowOverhaulTemplates.InfrastructureIncident, FlowOverhaulTemplates.SensorIncident);
                properties["data"]!["description"] = "Read a disabled draft. The alert.source condition routes Infrastructure and Sensors to separate actions.";
            }
            if (operation.Tool == "netratel_flows" && operation.Operation == "preview_incident_template")
            {
                var fields = properties["data"]!["properties"]!;
                fields["sourceKind"]!["enum"] = new JsonArray("monitoring", "sensor", "job", "script", "request");
                fields["scenario"]!["description"] = "Use disk, cpu, service or availability for monitoring. Use HTTP, TCP, DNS, ICMP or TLS for a sensor. Omit for execution.";
                fields["presentation"]!["description"] = "Exact immutable presentation returned by incident_templates for this connector, including both digests.";
            }
            if (operation.Tool == "netratel_monitoring" && operation.Operation is "save_rule" or "preview_targets")
            {
                properties["data"]!["description"] = MonitoringAuthoringGuidance.Text;
                properties["data"]!["examples"] = MonitoringExamples(operation.Operation == "preview_targets");
            }
            if (operation.Tool == "netratel_cluster")
                AnnotateClusterQuery(properties["data"]!["properties"]!.AsObject());
            if (operation.Tool == "netratel_monitoring" && operation.Operation == "metrics_query")
            {
                var metricFields = properties["data"]!["properties"]!;
                metricFields["seriesIds"]!["minItems"] = 1;
                metricFields["seriesIds"]!["maxItems"] = MetricHistoryLimits.MaximumSeriesPerQuery;
                metricFields["seriesIds"]!["uniqueItems"] = true;
                metricFields["maximumPointsPerSeries"]!["minimum"] = 2;
                metricFields["maximumPointsPerSeries"]!["maximum"] = MetricHistoryLimits.MaximumPointsPerSeries;
                metricFields["resolutionSeconds"]!["minimum"] = MetricHistoryLimits.BaseSeconds;
                metricFields["resolutionSeconds"]!["maximum"] = 86_400;
                properties["data"]!["description"] = "Use exact series IDs from metrics_catalog on this client and an inclusive fromUtc/exclusive toExclusiveUtc range. Summaries cover the whole request. RX/TX rates are B/s, exact byte totals are decimal strings, and unavailable weighted values are null. Quality flags identify estimated edges and partial coverage.";
            }
            if (operation.Operation == "save_metrics_settings")
            {
                var metricFields = properties["data"]!["properties"]!;
                metricFields["watches"]!["maxItems"] = MetricHistoryLimits.MaximumWatches;
                foreach (var (name, maximum) in new[] { ("baseDays", MetricHistoryLimits.MaximumBaseDays),
                             ("fiveMinuteDays", MetricHistoryLimits.MaximumFiveMinuteDays), ("hourlyDays", MetricHistoryLimits.MaximumHourlyDays) })
                {
                    metricFields[name]!["minimum"] = 1;
                    metricFields[name]!["maximum"] = maximum;
                }
                properties["data"]!["description"] = "Review the current revision with metrics_settings. Retention is absolute age, ordered by tier and defaults to 14/90/365 days. Watches are exact client/platform/service selections.";
            }
            if (operation.Tool == "netratel_flows" && operation.Operation == "incident_deliveries_resolve")
            {
                var fields = properties["data"]!["properties"]!;
                fields["items"]!["minItems"] = 1;
                fields["items"]!["maxItems"] = IncidentDeliveryLimits.MaximumBatch;
                fields["reason"]!["maxLength"] = IncidentDeliveryLimits.MaximumReasonLength;
                properties["data"]!["description"] = "Use exact worklist action IDs and a stable operation ID. Request a preview with confirm false, review per-item results and pass each returned previewToken with confirm true. Keep the original operation ID for transport retries.";
            }
            if (operation.Tool == "netratel_flows" && operation.Operation == "incident_deliveries")
            {
                var fields = properties["data"]!["properties"]!;
                var page = fields["page"]!;
                page["description"] = IncidentDeliveryLimits.PageGuidance;
                page["minimum"] = 0;
                page["maximum"] = IncidentDeliveryLimits.MaximumPage;
                page["pattern"] = "^(?:0|[1-9][0-9]{0,2}|[1-4][0-9]{3}|5000)$";
                page["default"] = 0;
                var size = fields["pageSize"]!;
                size["description"] = IncidentDeliveryLimits.PageSizeGuidance;
                size["enum"] = new JsonArray(20, 50, 100, "20", "50", "100", null);
                size["default"] = 20;
            }
            if (operation.Tool == "netratel_flows" && operation.Operation == "delete")
            {
                properties["data"]!["properties"]!["expectedRevision"]!["minimum"] = 1;
                properties["data"]!["description"] = "Graph-free deletion intent. Expected revision is the exact positive revision reviewed by the user. Requires flow.delete, Write / netratel.mcp.write, an allowing AutomationWrite policy, and Destructive confirmation. Preview with confirm false changes no business state; history retains existing retention.";
            }
        }
        return new RequestDefinition(new JsonObject
        {
            ["type"] = "object", ["additionalProperties"] = false,
            ["properties"] = properties,
            ["required"] = new JsonArray(operation.RequiredProperties.Select(name => (JsonNode?)JsonValue.Create(name)).ToArray()),
            ["description"] = $"Requires {string.Join(", ", new[] { operation.Permission }.Concat(operation.AdditionalPermissions))} for this {(operation.ControlPlane ? "instance" : "tenant")} plus current MCP operation policy. Typed data uses the same request contract as the UI."
        }, true);
    }

    private static void AnnotateClusterQuery(JsonObject fields)
    {
        foreach (var (field, min, max) in new[] { ("limit", 1, 8), ("skip", 0, 12000), ("seconds", 1, 10),
                     ("afterSequence", 0, int.MaxValue), ("bucketSeconds", 1, 86400) })
        {
            if (fields[field] is not JsonObject property) continue;
            property["minimum"] = min;
            property["maximum"] = max;
        }
        foreach (var field in new[] { "nodeId", "observer" })
            if (fields[field] is JsonObject id)
                id["pattern"] = "^api-[a-f0-9]{10}$";
        if (fields["incarnation"] is JsonObject incarnation)
            incarnation["pattern"] = "^[a-fA-F0-9]{32}$";
        if (fields["metrics"] is JsonObject metrics)
        {
            metrics["minItems"] = 1;
            metrics["maxItems"] = 7;
            metrics["uniqueItems"] = true;
            metrics["items"] = new JsonObject { ["type"] = "string",
                ["enum"] = new JsonArray(ClusterMetricQuery.Names.Select(name => (JsonNode?)JsonValue.Create(name)).ToArray()) };
        }
    }

    private static void AnnotateMonitoringCondition(JsonObject schema)
    {
        schema["description"] = MonitoringAuthoringGuidance.Text;
        if (schema["properties"] is JsonObject fields)
        {
            fields["resourceName"]!["description"] = "Required: explicit null for CPU and all eligible disks; otherwise an exact normalized disk path or exact service name. Never empty or *.";
            fields["servicePlatform"]!["description"] = "Required: explicit null for numeric conditions; Windows or LinuxSystemd for services.";
            fields["expectedServiceStates"]!["description"] = "Required: [] for numeric conditions; explicit supported states for services.";
        }
        schema["allOf"] = JsonNode.Parse("""
        [
          {"if":{"properties":{"kind":{"enum":["CpuUsagePercent","DiskFreePercent","DiskFreeSpace"]}},"required":["kind"]},
           "then":{"properties":{"servicePlatform":{"type":"null"},"expectedServiceStates":{"maxItems":0}}}},
          {"if":{"properties":{"kind":{"const":"CpuUsagePercent"}},"required":["kind"]},
           "then":{"properties":{"resourceName":{"type":"null"},"unit":{"const":"Percent"},"breachThreshold":{"type":"number","minimum":0,"maximum":100},"recoveryThreshold":{"type":"number","minimum":0,"maximum":100}}}},
          {"if":{"properties":{"kind":{"enum":["DiskFreePercent","DiskFreeSpace"]}},"required":["kind"]},
           "then":{"properties":{"resourceName":{"type":["string","null"],"minLength":1,"pattern":"^(/|[A-Z]:)"}}}},
          {"if":{"properties":{"kind":{"const":"DiskFreePercent"}},"required":["kind"]},
           "then":{"properties":{"unit":{"const":"Percent"},"breachThreshold":{"type":"number","minimum":0,"maximum":100},"recoveryThreshold":{"type":"number","minimum":0,"maximum":100}}}}
        ]
        """);
    }

    private static JsonArray MonitoringExamples(bool preview)
    {
        var result = new JsonArray();
        foreach (var (kind, breach, recovery, severity) in new[]
        {
            (MonitoringMetricKind.CpuUsagePercent, 95, 90, MonitoringSeverity.Warning),
            (MonitoringMetricKind.DiskFreePercent, 20, 25, MonitoringSeverity.Warning),
            (MonitoringMetricKind.DiskFreePercent, 10, 15, MonitoringSeverity.Critical)
        })
        {
            var targets = new MonitoringTargetSelectionDto(MonitoringTargetMode.Selected, [], [Guid.Parse("11111111-1111-4111-8111-111111111111")]);
            var condition = new MonitoringConditionDto(kind, MonitoringNumericUnit.Percent, breach, recovery, null, null, []);
            object data = preview ? new MonitoringTargetPreviewRequest(targets, condition, TimeSpan.FromMinutes(2)) :
                new MonitoringRuleWriteDto(new(7, Guid.Parse("22222222-2222-4222-8222-222222222222"), 1, 1,
                    kind == MonitoringMetricKind.CpuUsagePercent ? "CPU warning" : severity == MonitoringSeverity.Critical ? "Disk free critical" : "Disk free warning", true, severity,
                    targets, condition, TimeSpan.FromMinutes(3), TimeSpan.FromSeconds(30), TimeSpan.FromMinutes(2)), 40, "Reviewed monitoring policy");
            result.Add(JsonSerializer.SerializeToNode(data, data.GetType(), ManagedOperationCatalog.JsonOptions));
        }
        return result;
    }

    private static void LegacyFlowSchemaMetadata(JsonTypeInfo type)
    {
        string[] unsupported = type.Type == typeof(FlowNodeDto)
            ? ["executionTrigger", "executionAction", "rerun", "predicate", "inputs"]
            : type.Type == typeof(FlowEdgeDto) ? ["id", "route"] : [];
        foreach (var property in type.Properties.Where(property =>
            unsupported.Contains(property.Name, StringComparer.OrdinalIgnoreCase)).ToArray())
            type.Properties.Remove(property);
    }

    private static JsonNode? InlineManagedSchema(JsonNode? node, JsonNode root, IReadOnlySet<string> references)
    {
        if (node is JsonObject obj)
        {
            if (obj["$ref"] is JsonValue reference && reference.TryGetValue<string>(out var pointer))
            {
                if (!pointer.StartsWith("#/", StringComparison.Ordinal) || references.Contains(pointer))
                    throw new InvalidOperationException("Managed operation DTO schemas must have acyclic local references.");
                JsonNode? target = root;
                foreach (var part in pointer[2..].Split('/'))
                {
                    var key = part.Replace("~1", "/", StringComparison.Ordinal).Replace("~0", "~", StringComparison.Ordinal);
                    target = target is JsonArray values && int.TryParse(key, out var index) && index >= 0 && index < values.Count
                        ? values[index] : target?[key];
                }
                if (target is null) throw new InvalidOperationException("The managed DTO schema contains an unresolved reference.");
                var expanded = InlineManagedSchema(target, root, references.Append(pointer).ToHashSet(StringComparer.Ordinal))!.AsObject();
                foreach (var property in obj.Where(property => property.Key != "$ref"))
                    expanded[property.Key] = InlineManagedSchema(property.Value, root, references);
                return expanded;
            }
            return new JsonObject(obj.Select(property => new KeyValuePair<string, JsonNode?>(property.Key,
                InlineManagedSchema(property.Value, root, references))));
        }
        if (node is JsonArray array)
            return new JsonArray(array.Select(item => InlineManagedSchema(item, root, references)).ToArray());
        return node?.DeepClone();
    }
}
