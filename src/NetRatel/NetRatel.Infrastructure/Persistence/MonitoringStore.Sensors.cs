using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using NetRatel.Application.Monitoring;
using NetRatel.Shared.Contracts.Monitoring;
using NetRatel.Shared.Contracts.Sensors;

namespace NetRatel.Infrastructure.Persistence;

public sealed partial class MonitoringStore
{
    // SensorStore holds the definition row and commits the sample with existing monitoring state, event and flow outbox.
    internal async Task StageSensorObservationAsync(OrchestratorDbContext db, SensorDefinitionRecord sensor,
        SensorSample sample, ulong ordinal, CancellationToken ct)
    {
        var definition = SensorStore.Definition(sensor);
        if (definition.Settings.Conditions.IsEmpty) return;
        var configRevision = await SensorConfigurationRevisionAsync(db, sensor.TenantId, ct).ConfigureAwait(false);
        var bypassJson = await db.MonitoringBypasses.AsNoTracking().Where(row => row.TenantId == sensor.TenantId)
            .Take(MonitoringLimits.MaximumBypassesPerEvaluation).Select(row => row.DefinitionJson).ToArrayAsync(ct).ConfigureAwait(false);
        var bypasses = bypassJson.Select(Deserialize<MonitoringBypassDto>).ToArray();
        var groupIds = bypasses.Where(bypass => bypass.GroupId is not null).Select(bypass => bypass.GroupId!.Value).Distinct().ToArray();
        var groupJson = groupIds.Length == 0 ? [] : await db.MonitoringGroups.AsNoTracking()
            .Where(row => row.TenantId == sensor.TenantId && groupIds.Contains(row.GroupId))
            .Select(row => row.DefinitionJson).ToArrayAsync(ct).ConfigureAwait(false);
        var groups = groupJson.Select(Deserialize<MonitoringGroupDto>).ToArray();
        var latestGap = await db.SensorScheduleGaps.AsNoTracking().Where(row => row.TenantId == sensor.TenantId &&
            row.SensorId == sensor.SensorId && row.Revision == sensor.Revision && row.LastSlotUtc <= sample.SlotUtc)
            .OrderByDescending(row => row.LastSlotUtc).Select(row => (DateTimeOffset?)row.LastSlotUtc)
            .FirstOrDefaultAsync(ct).ConfigureAwait(false);
        await using var scope = scopeFactory.CreateAsyncScope();
        foreach (var condition in definition.Settings.Conditions)
        {
            var rule = SensorMonitoringRule.Create(definition, condition, sensor.PrincipalId, sensor.IntegrationCredentialId);
            var key = SensorMonitoringRule.Key(sensor.TenantId, rule.Sensor!.Origin);
            var row = await LockSeriesAsync(db, key, ct).ConfigureAwait(false);
            var before = row is null ? null : ReadState(row);
            var state = before is not null && before.EvaluationRevision == rule.EvaluationRevision ? before :
                _evaluator.CreateInitial(key, rule) with
                {
                    StateRevision = before?.StateRevision ?? 0, OperatorRevision = before?.OperatorRevision ?? 0,
                    NotBeforeObservedAtUtc = sensor.UpdatedAtUtc, NotBeforeReceivedAtUtc = sensor.UpdatedAtUtc
                };
            var missed = state.LatestEvidence?.Sensor is { SlotUtc: var previous } && latestGap > previous;
            var evaluated = _evaluator.EvaluateSensor(state, rule, sample, ordinal, missed, bypasses, groups);
            if (evaluated.ExpectedStateRevision == evaluated.State.StateRevision) continue;
            evaluated = await AttributeClientIdentityAsync(db, scope.ServiceProvider, evaluated, row, ct).ConfigureAwait(false);
            await ApplyEvaluationAsync(db, evaluated, configRevision, ct).ConfigureAwait(false);
        }
    }

    internal async Task StageSensorSuspensionAsync(OrchestratorDbContext db, SensorDefinitionRecord sensor,
        MonitoringClosureDisposition disposition, string reason, CancellationToken ct)
    {
        var definition = SensorStore.Definition(sensor);
        if (definition.Settings.Conditions.IsEmpty) return;
        var configRevision = await SensorConfigurationRevisionAsync(db, sensor.TenantId, ct).ConfigureAwait(false);
        foreach (var condition in definition.Settings.Conditions)
        {
            var rule = SensorMonitoringRule.Create(definition, condition, sensor.PrincipalId, sensor.IntegrationCredentialId);
            var key = SensorMonitoringRule.Key(sensor.TenantId, rule.Sensor!.Origin);
            var row = await LockSeriesAsync(db, key, ct).ConfigureAwait(false);
            if (row is null) continue;
            var state = ReadState(row);
            var suspended = _evaluator.SuspendSensor(state, rule, disposition, reason);
            if (suspended.State.StateRevision == state.StateRevision) continue;
            var presentation = suspended.State.Occurrence?.Presentation;
            var identity = suspended.State.Occurrence?.ClientIdentity;
            suspended = suspended with { Events = [..suspended.Events.Select(item => item with
                { ClientIdentity = identity, Presentation = presentation })] };
            await ApplyEvaluationAsync(db, suspended, configRevision, ct).ConfigureAwait(false);
        }
    }

    private static async Task<MonitoringRuleDto?> ReadSensorRuleAsync(OrchestratorDbContext db, MonitoringSeriesKey key,
        CancellationToken ct)
    {
        if (key.Sensor is not { } origin) return null;
        var row = await db.Sensors.AsNoTracking().SingleOrDefaultAsync(item => item.TenantId == key.TenantId &&
            item.SensorId == origin.SensorId && item.RetiredAtUtc == null && item.Enabled, ct).ConfigureAwait(false);
        if (row is null) return null;
        var definition = SensorStore.Definition(row);
        if (definition.Settings.Source != origin.Source) return null;
        var condition = definition.Settings.Conditions.SingleOrDefault(item => item.ConditionId == origin.ConditionId);
        return condition is null ? null : SensorMonitoringRule.Create(definition, condition, row.PrincipalId, row.IntegrationCredentialId);
    }

    private static async Task<ulong> SensorConfigurationRevisionAsync(OrchestratorDbContext db, int tenantId, CancellationToken ct) =>
        await db.MonitoringTenantConfigurations.AsNoTracking().Where(row => row.TenantId == tenantId)
            .Select(row => (ulong?)row.Revision).SingleOrDefaultAsync(ct).ConfigureAwait(false) ?? 0;
}
