using System.Collections.Immutable;
using System.Text.Json;
using NetRatel.Shared.Contracts.RatelDesk;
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
        var owner = SensorStore.FlowOwner(sensor);
        foreach (var condition in definition.Settings.Conditions)
        {
            var rule = SensorMonitoringRule.Create(definition, condition, owner.PrincipalId, owner.IntegrationCredentialId);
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
            if (!evaluated.Outbox.IsEmpty)
            {
                var intents = evaluated.Outbox.ToBuilder();
                for (var i = 0; i < intents.Count; i++)
                {
                    var item = intents[i];
                    var evidence = await CaptureReportEvidenceAsync(db, definition, condition, item.PinnedEvidence, ct);
                    intents[i] = item with { ReportEvidence = evidence };
                }
                evaluated = evaluated with { Outbox = intents.ToImmutable() };
            }
            evaluated = await AttributeClientIdentityAsync(db, scope.ServiceProvider, evaluated, row, ct).ConfigureAwait(false);
            await ApplyEvaluationAsync(db, evaluated, configRevision, ct).ConfigureAwait(false);
        }
    }

    // Called only on alert admission, inside the transaction that owns the observation.
    // Never include targets, request headers, probe payloads or free-form diagnostics in this projection.
    private static async Task<IncidentReportEvidence> CaptureReportEvidenceAsync(OrchestratorDbContext db,
        SensorDefinition definition, SensorCondition condition, MonitoringEvidenceDto pinned, CancellationToken ct)
    {
        // Suppression can lift on a later poll. The history window ends at the original breach.
        if (pinned.Sensor is not { } sensor || pinned.Cursor.ConnectionEpoch != definition.Revision)
            return new();
        var ordinal = checked((long)pinned.Cursor.Sequence);
        var prior = await db.SensorPolls.AsNoTracking().Where(poll => poll.TenantId == definition.TenantId &&
            poll.SensorId == definition.SensorId && poll.DefinitionRevision == definition.Revision &&
            poll.Ordinal < ordinal && poll.CompletedAtUtc != null && poll.ObservedAtUtc != null && poll.ResultJson != null)
            .OrderByDescending(poll => poll.Ordinal).Take(9)
            .Select(poll => new { poll.ObservedAtUtc, poll.ResultJson }).ToArrayAsync(ct);
        static IncidentReportReading Reading(DateTimeOffset time, SensorProbeResult result) =>
            new(time.ToUniversalTime(), result.Outcome.ToString(), result.Measurements.HttpStatus,
                result.Measurements.TotalMilliseconds ?? result.Measurements.RoundTripMilliseconds ?? result.Measurements.ConnectMilliseconds);
        var readings = new List<IncidentReportReading>
        {
            new(pinned.ObservedAtUtc.ToUniversalTime(), sensor.Outcome.ToString(), sensor.Measurements.HttpStatus,
                sensor.Measurements.TotalMilliseconds ?? sensor.Measurements.RoundTripMilliseconds ?? sensor.Measurements.ConnectMilliseconds)
        };
        foreach (var record in prior)
            if (JsonSerializer.Deserialize(record.ResultJson!, SensorJsonContext.Default.SensorProbeResult) is { } result)
                readings.Add(Reading(record.ObservedAtUtc!.Value, result));
        var expected = condition.Threshold is { } threshold
            ? FormattableString.Invariant($"{threshold.Channel} {(threshold.Direction == SensorThresholdDirection.Above ? "at most" : "at least")} {threshold.BreachValue}")
            : definition.Settings.Target is HttpSensorTarget http
                ? FormattableString.Invariant($"HTTP {http.MinimumStatus}–{http.MaximumStatus}") : null;
        // A qualifying window may exceed the retained rows. Only name the actual first observed sample when available.
        var count = sensor.ConsecutiveCount;
        var first = condition.Threshold is null && count is > 0 && count <= readings.Count &&
            readings.Take(count).All(r => r.Outcome == nameof(SensorOutcome.Down))
            ? readings[count - 1].ObservedAtUtc : (DateTimeOffset?)null;
        return new(Readings: readings, Expected: expected, FirstFailureAtUtc: first,
            LastSuccessAtUtc: readings.Skip(1).FirstOrDefault(r => r.Outcome == nameof(SensorOutcome.Up))?.ObservedAtUtc);
    }

    internal async Task StageSensorChangeAsync(OrchestratorDbContext db, SensorDefinitionRecord sensor,
        MonitoringClosureDisposition disposition, string reason, CancellationToken ct, SensorSettings? next = null)
    {
        var definition = SensorStore.Definition(sensor);
        if (definition.Settings.Conditions.IsEmpty) return;
        var configRevision = await SensorConfigurationRevisionAsync(db, sensor.TenantId, ct).ConfigureAwait(false);
        var owner = SensorStore.FlowOwner(sensor);
        foreach (var condition in definition.Settings.Conditions)
        {
            var rule = SensorMonitoringRule.Create(definition, condition, owner.PrincipalId, owner.IntegrationCredentialId);
            var key = SensorMonitoringRule.Key(sensor.TenantId, rule.Sensor!.Origin);
            var row = await LockSeriesAsync(db, key, ct).ConfigureAwait(false);
            if (row is null) continue;
            var state = ReadState(row);
            if (next is { Enabled: true } && sensor.Enabled && state.EvaluationRevision == rule.EvaluationRevision &&
                SameObservation(definition.Settings, next) &&
                next.Conditions.SingleOrDefault(candidate => candidate.ConditionId == condition.ConditionId) is { } updated &&
                condition with { PublishedFlowVersionId = updated.PublishedFlowVersionId } == updated)
            {
                // Keep the raised event, Flow pin and delivery key on the open occurrence.
                // Only a subsequent occurrence can use the replacement Flow or authority.
                var successor = definition with { Revision = checked(definition.Revision + 1), Settings = next };
                var current = SensorMonitoringRule.Create(successor, updated, owner.PrincipalId, owner.IntegrationCredentialId);
                var initial = _evaluator.CreateInitial(key, current);
                ApplyState(row, state with
                {
                    StateRevision = checked(state.StateRevision + 1), EvaluationRevision = initial.EvaluationRevision,
                    EvaluationFingerprint = initial.EvaluationFingerprint
                }, timeProvider.GetUtcNow());
                continue;
            }
            var suspended = _evaluator.SuspendSensor(state, rule, disposition, reason);
            if (suspended.State.StateRevision == state.StateRevision) continue;
            var presentation = suspended.State.Occurrence?.Presentation;
            var identity = suspended.State.Occurrence?.ClientIdentity;
            suspended = suspended with { Events = [..suspended.Events.Select(item => item with
                { ClientIdentity = identity, Presentation = presentation })] };
            await ApplyEvaluationAsync(db, suspended, configRevision, ct).ConfigureAwait(false);
        }
    }

    private static bool SameObservation(SensorSettings previous, SensorSettings next)
    {
        if (previous.Source != next.Source || previous.PollIntervalSeconds != next.PollIntervalSeconds ||
            previous.TimeoutSeconds != next.TimeoutSeconds || previous.FreshnessSeconds != next.FreshnessSeconds)
            return false;
        if (previous.Target is HttpSensorTarget left && next.Target is HttpSensorTarget right)
            return left with { Headers = right.Headers } == right && left.Headers.SequenceEqual(right.Headers);
        return previous.Target == next.Target;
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
        var owner = SensorStore.FlowOwner(row);
        return condition is null ? null : SensorMonitoringRule.Create(definition, condition, owner.PrincipalId, owner.IntegrationCredentialId);
    }

    private static async Task<ulong> SensorConfigurationRevisionAsync(OrchestratorDbContext db, int tenantId, CancellationToken ct) =>
        await db.MonitoringTenantConfigurations.AsNoTracking().Where(row => row.TenantId == tenantId)
            .Select(row => (ulong?)row.Revision).SingleOrDefaultAsync(ct).ConfigureAwait(false) ?? 0;
}
