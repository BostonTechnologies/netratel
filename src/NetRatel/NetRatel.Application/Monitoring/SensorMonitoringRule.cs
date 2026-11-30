using System.Globalization;
using NetRatel.Shared.Contracts.Monitoring;
using NetRatel.Shared.Contracts.Sensors;
using NetRatel.Shared.Sensors;

namespace NetRatel.Application.Monitoring;

public static class SensorMonitoringRule
{
    public const string ResourcePrefix = "sensor:";

    public static MonitoringRuleDto Create(SensorDefinition definition, SensorCondition condition,
        string principal, string? credential)
    {
        var settings = definition.Settings;
        var revision = checked((ulong)definition.Revision);
        var origin = new MonitoringSensorOrigin(definition.SensorId, condition.ConditionId, settings.Source);
        return new MonitoringRuleDto(definition.TenantId, definition.SensorId, revision, revision, settings.Name,
            settings.Enabled, condition.Severity, new(MonitoringTargetMode.AllEligible, [], []),
            new(MonitoringMetricKind.SyntheticSensor, null, null, null, null, null, []),
            TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1),
            TimeSpan.FromSeconds(settings.FreshnessSeconds ?? 2 * settings.PollIntervalSeconds),
            condition.PublishedFlowVersionId, condition.PublishedFlowVersionId is not null ? principal : null,
            condition.PublishedFlowVersionId is not null ? credential : null)
        {
            Sensor = new(origin, SensorValidation.Endpoint(settings.Target).Kind, definition.TargetLabel,
                settings.PollIntervalSeconds, condition)
        };
    }

    public static MonitoringSeriesKey Key(int tenantId, MonitoringSensorOrigin origin) => new(tenantId, origin.SensorId,
        origin.Source.AgentId ?? Guid.Empty, ResourcePrefix + origin.ConditionId.ToString("N"))
        { Sensor = origin };

    public static bool Matches(MonitoringSeriesKey series, MonitoringRuleDto rule) =>
        IsValid(rule) && series == Key(rule.TenantId, rule.Sensor!.Origin);

    public static bool IsValid(MonitoringRuleDto rule) =>
        rule.Sensor is { } sensor && rule.Condition.Kind == MonitoringMetricKind.SyntheticSensor &&
        rule.TenantId > 0 && rule.RuleId == sensor.Origin.SensorId && rule.RuleId != Guid.Empty &&
        rule.EvaluationRevision > 0 && sensor.Condition.ConditionId != Guid.Empty &&
        sensor.Condition.ConditionId == sensor.Origin.ConditionId &&
        sensor.Condition.BreachCount is >= 1 and <= 20 && sensor.Condition.RecoveryCount is >= 1 and <= 20 &&
        (sensor.Origin.Source is { Kind: SensorSourceKind.Server, AgentId: null } ||
            sensor.Origin.Source is { Kind: SensorSourceKind.Client, AgentId: { } agentId } && agentId != Guid.Empty) &&
        (rule.PublishedFlowVersionId is null || rule.ExecutionPrincipalId is { Length: > 0 and <= 256 });

    internal static string Fingerprint(MonitoringRuleDto rule) =>
        rule.RuleId.ToString("N") + "/" + rule.EvaluationRevision.ToString(CultureInfo.InvariantCulture) +
        "/" + rule.Sensor!.Origin.ConditionId.ToString("N");
}
