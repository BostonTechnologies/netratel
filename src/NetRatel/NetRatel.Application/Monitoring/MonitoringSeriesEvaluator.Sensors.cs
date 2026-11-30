using System.Collections.Immutable;
using NetRatel.Shared.Contracts.Monitoring;
using NetRatel.Shared.Contracts.Sensors;

namespace NetRatel.Application.Monitoring;

public sealed partial class MonitoringSeriesEvaluator
{
    public MonitoringEvaluationResult EvaluateSensor(MonitoringSeriesState state, MonitoringRuleDto rule, SensorSample sample,
        ulong ordinal, bool missedSlot, IReadOnlyList<MonitoringBypassDto> bypasses, IReadOnlyList<MonitoringGroupDto> groups)
    {
        RequireDefinition(state, rule);
        var sensor = rule.Sensor ?? throw new ArgumentException("sensor_rule_required");
        if (!SensorMonitoringRule.Matches(state.Series, rule) || sample.Source != sensor.Origin.Source ||
            sample.DefinitionRevision != (long)rule.EvaluationRevision)
            return Unchanged(state, MonitoringEvaluationDisposition.WrongSeries);
        var cursor = new MonitoringAcceptedCursor(sample.DefinitionRevision, ordinal);
        if (!IsNewCursor(cursor, state.Cursor) || sample.ObservedAtUtc < state.NotBeforeObservedAtUtc ||
            sample.ReceivedAtUtc < state.NotBeforeReceivedAtUtc)
            return Unchanged(state, MonitoringEvaluationDisposition.DuplicateOrStaleCursor);

        var now = sample.ReceivedAtUtc;
        var condition = sensor.Condition;
        var classification = ClassifySensor(condition, sample.Result, out var numeric);
        var known = classification != MonitoringClassification.Unknown;
        var working = missedSlot || state.LatestEvidence is { } previous && now - previous.ReceivedAtUtc > rule.FreshnessBudget
            ? InterruptContinuity(state) : state;
        working = WithSuppression(working, bypasses, now, groups);
        var qualifying = HasOpenOccurrence(working) ? classification == MonitoringClassification.Recovery :
            classification == MonitoringClassification.Breach;
        var continuing = working.Phase is MonitoringPhase.Pending or MonitoringPhase.Recovering;
        var streak = qualifying ? (continuing ? checked(working.SensorStreak + 1) : 1) : 0;
        var evidence = new MonitoringEvidenceDto(cursor, sensor.Origin.SensorId, sample.ObservedAtUtc, now,
            known ? MonitoringEvidenceQuality.Fresh : MonitoringEvidenceQuality.Unknown, classification, numeric, 0, null,
            known ? null : sample.Result.Failure.ToString())
        {
            Sensor = new(sample.PollId, sample.SlotUtc, sample.Result.Outcome, sample.Result.Failure, sample.Result.Measurements, streak)
        };
        working = working with { StateRevision = checked(state.StateRevision + 1), EvidenceStreamId = sensor.Origin.SensorId,
            Cursor = cursor, LatestEvidence = evidence, EvidenceQuality = evidence.Quality, SensorStreak = streak };
        if (!qualifying)
        {
            working = InterruptContinuity(working);
            if (HasOpenOccurrence(working) && known && classification == MonitoringClassification.Breach)
            {
                var dispatch = ImmutableArray.CreateBuilder<MonitoringOutboxIntent>();
                working = AddDispatchIfEligible(working, now, rule, dispatch);
                return Result(state, working, [], dispatch.ToImmutable());
            }
            return Result(state, working, [], []);
        }

        var first = working.WindowStartedAtUtc ?? now;
        if (working.Occurrence is { EndedAtUtc: null } active)
        {
            if (streak < condition.RecoveryCount)
                return Result(state, working with { Phase = MonitoringPhase.Recovering, WindowStartedAtUtc = first }, [], []);
            var closed = active with { EndedAtUtc = now, ClosureDisposition = MonitoringClosureDisposition.Recovered };
            return Result(state, working with { Phase = MonitoringPhase.Resolved, Occurrence = closed, SensorStreak = 0, WindowStartedAtUtc = null },
                [new(_nextId(), MonitoringEventKind.AlertResolved, state.Series, closed.OccurrenceId, now, closed.PinnedRule,
                    evidence, MonitoringClosureDisposition.Recovered)], []);
        }

        if (streak < condition.BreachCount)
            return Result(state, working with { Phase = MonitoringPhase.Pending, WindowStartedAtUtc = first }, [], []);
        var occurrence = new MonitoringOccurrenceDto(_nextId(), _nextId(), now, first, rule, evidence,
            rule.PublishedFlowVersionId is null ? MonitoringFlowDispatchDisposition.NoFlowSelected : MonitoringFlowDispatchDisposition.Suppressed);
        working = working with { Phase = MonitoringPhase.Firing, Occurrence = occurrence, SensorStreak = 0, WindowStartedAtUtc = null };
        var outbox = ImmutableArray.CreateBuilder<MonitoringOutboxIntent>();
        working = AddDispatchIfEligible(working, now, rule, outbox);
        return Result(state, working, [new(occurrence.RaisedEventId, MonitoringEventKind.AlertRaised, state.Series,
            occurrence.OccurrenceId, now, rule, evidence)], outbox.ToImmutable());
    }

    public MonitoringEvaluationResult SuspendSensor(MonitoringSeriesState state, MonitoringRuleDto previous,
        MonitoringClosureDisposition disposition, string reason) =>
        Suspend(state, previous, disposition, null, reason);

    private static MonitoringClassification ClassifySensor(SensorCondition condition, SensorProbeResult result, out double? numeric)
    {
        numeric = null;
        if (result.Outcome == SensorOutcome.Unknown) return MonitoringClassification.Unknown;
        if (condition.Threshold is not { } threshold)
            return result.Outcome == SensorOutcome.Down ? MonitoringClassification.Breach : MonitoringClassification.Recovery;
        numeric = result.Measurements.Value(threshold.Channel);
        if (numeric is not { } value || result.Outcome != SensorOutcome.Up) return MonitoringClassification.Unknown;
        return threshold.Direction == SensorThresholdDirection.Above
            ? value > threshold.BreachValue ? MonitoringClassification.Breach :
                value <= threshold.RecoveryValue ? MonitoringClassification.Recovery : MonitoringClassification.Neutral
            : value < threshold.BreachValue ? MonitoringClassification.Breach :
                value >= threshold.RecoveryValue ? MonitoringClassification.Recovery : MonitoringClassification.Neutral;
    }

    private static string LifecycleFingerprint(MonitoringRuleDto rule) => rule.Sensor is not null
        ? SensorMonitoringRule.Fingerprint(rule) : MonitoringContractValidator.EvaluationFingerprint(rule);

    private static void RequireLifecycleRule(MonitoringRuleDto rule)
    {
        if (rule.Sensor is null) MonitoringContractValidator.RequireRule(rule);
        else if (!SensorMonitoringRule.IsValid(rule)) throw new ArgumentException("invalid_sensor_rule");
    }
}
