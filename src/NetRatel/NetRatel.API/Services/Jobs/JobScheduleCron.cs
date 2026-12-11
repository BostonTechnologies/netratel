using System.Text.RegularExpressions;
using Cronos;
using Microsoft.Extensions.Options;
using NetRatel.Shared.Contracts.Jobs;

namespace NetRatel.API.Services.Jobs;

public sealed partial class JobScheduleCron(IOptions<JobScheduleSettings> settings)
{
    public const int MaximumExpressionLength = 160;
    private static readonly DateTime MaskDay = new(2000, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    public int MinimumIntervalSeconds => settings.Value.MinimumIntervalSeconds;

    internal ValidatedJobSchedule Validate(JobSchedulePolicy policy, DateTimeOffset now)
    {
        var zone = ResolveZone(policy.TimeZoneId);
        var (expression, fields, cron) = Parse(policy.CronExpression);
        var schedule = new ValidatedJobSchedule(policy with { CronExpression = expression, TimeZoneId = zone.Id }, cron, zone);
        if (schedule.NextAfter(now) is null)
            throw new JobScheduleValidationException("cronExpression", "The expression has no future occurrence.");
        if (!CertifiesCadence(fields, zone, now, MinimumIntervalSeconds))
            throw new JobScheduleValidationException("cronExpression",
                $"The schedule must be at least {MinimumIntervalSeconds} seconds apart, including across calendar and clock changes.", "schedule_cadence_invalid");
        return schedule;
    }

    public JobSchedulePreviewDto Preview(JobScheduleDto draft, DateTimeOffset now)
    {
        var schedule = Validate(JobSchedulePolicy.FromInput(draft with { Enabled = true }, null), now);
        var times = new List<JobSchedulePreviewTime>(5);
        var cursor = now;
        while (times.Count < 5 && schedule.NextAfter(cursor) is { } next)
        {
            times.Add(new(TimeZoneInfo.ConvertTime(next, schedule.Zone), next));
            cursor = next;
        }
        return new(schedule.Policy.CronExpression!, schedule.Zone.Id, schedule.Policy.Describe(), times, MinimumIntervalSeconds);
    }

    private static (string Expression, string[] Fields, CronExpression Cron) Parse(string? expression)
    {
        if (string.IsNullOrWhiteSpace(expression) || expression.Length > MaximumExpressionLength)
            throw new JobScheduleValidationException("cronExpression", $"Enter a cron expression of at most {MaximumExpressionLength} characters.");

        var fields = expression.ToUpperInvariant().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        if (fields.Length is not (5 or 6) || !SupportedCharacters().IsMatch(string.Join(" ", fields)))
            throw new JobScheduleValidationException("cronExpression",
                "Use five fields or six fields with seconds first. Only numbers, named months and weekdays, lists, ranges and steps are supported.");

        var normalized = string.Join(" ", fields);
        var format = fields.Length == 5 ? CronFormat.Standard : CronFormat.IncludeSeconds;
        if (!CronExpression.TryParse(normalized, format, out var cron))
            throw new JobScheduleValidationException("cronExpression", "The cron fields contain an invalid value, range or step.");

        return (normalized, fields.Length == 5 ? ["0", ..fields] : fields, cron);
    }

    internal static TimeZoneInfo ResolveZone(string id)
    {
        if (id.Length is > 0 and <= 128 && TimeZoneInfo.TryFindSystemTimeZoneById(id, out var zone))
            return zone;
        throw new JobScheduleValidationException("timeZoneId", "Choose a known named time zone.");
    }

    private static bool CertifiesCadence(string[] fields, TimeZoneInfo zone, DateTimeOffset now, int minimum)
    {
        // Expand each time field independently using Cronos. At most 144 mask values
        // are enumerated. Adjacent matches either share a minute/hour or cross
        // its last/first match, including the wrap from one civil date to the next.
        var seconds = ReadMask($"{fields[0]} 0 0 * * *", value => value.Second);
        var minutes = ReadMask($"0 {fields[1]} 0 * * *", value => value.Minute);
        var hours = ReadMask($"0 0 {fields[2]} * * *", value => value.Hour);
        var localGap = Math.Min(InternalGap(seconds, 1), InternalGap(minutes, 60) - (seconds[^1] - seconds[0]));
        var withinHourSpan = (minutes[^1] - minutes[0]) * 60 + seconds[^1] - seconds[0];
        localGap = Math.Min(localGap, CircularGap(hours, 24) * 3600 - withinHourSpan);
        if (localGap < minimum) return false;

        var offsets = FutureOffsets(zone, now);
        if (offsets.Length == 1) return true;

        // Cronos snaps nonexistent civil times to a valid minute. Normal matches
        // keep their seconds because supported offsets are whole minutes. This
        // union also covers repetitions on backward transitions.
        if (offsets.All(offset => offset % 60 == 0) &&
            CircularGap(seconds.Prepend(0).Distinct().Order().ToArray(), 60) >= minimum)
            return true;

        // Distinct nominal matches can move towards each other by the entire
        // offset span plus minute rounding at either endpoint. The same civil
        // time can repeat only at distinct offsets. Ignoring day constraints
        // overestimates the matches, so uncertain cases are safely rejected.
        return InternalGap(offsets, 1) >= minimum &&
            localGap - (offsets[^1] - offsets[0]) - 118 >= minimum;
    }

    private static int[] ReadMask(string expression, Func<DateTime, int> read) => CronExpression
        .Parse(expression, CronFormat.IncludeSeconds)
        .GetOccurrences(MaskDay, MaskDay.AddDays(1), fromInclusive: true)
        .Select(read).ToArray();

    private static int[] FutureOffsets(TimeZoneInfo zone, DateTimeOffset now) => zone.GetAdjustmentRules()
        .Where(rule => rule.DateEnd >= now.UtcDateTime.Date.AddDays(-2))
        .SelectMany(rule => new[] { zone.BaseUtcOffset + rule.BaseUtcOffsetDelta,
            zone.BaseUtcOffset + rule.BaseUtcOffsetDelta + rule.DaylightDelta })
        .Append(zone.BaseUtcOffset)
        .Append(zone.GetUtcOffset(now))
        .Select(offset => checked((int)offset.TotalSeconds)).Distinct().Order().ToArray();

    private static int CircularGap(int[] values, int period) =>
        Math.Min(InternalGap(values, 1), period + values[0] - values[^1]);

    private static int InternalGap(int[] values, int scale)
    {
        var gap = int.MaxValue;
        for (var index = 1; index < values.Length; index++)
            gap = Math.Min(gap, (values[index] - values[index - 1]) * scale);
        return gap;
    }

    [GeneratedRegex(@"\A(?:[0-9 */,\-]|JAN|FEB|MAR|APR|MAY|JUN|JUL|AUG|SEP|OCT|NOV|DEC|SUN|MON|TUE|WED|THU|FRI|SAT)+\z",
        RegexOptions.NonBacktracking | RegexOptions.CultureInvariant)]
    private static partial Regex SupportedCharacters();
}

internal sealed record ValidatedJobSchedule(JobSchedulePolicy Policy, CronExpression Cron, TimeZoneInfo Zone)
{
    public DateTimeOffset? NextAfter(DateTimeOffset instant)
    {
        var next = Cron.GetNextOccurrence(instant, Zone)?.ToUniversalTime();
        if (next <= instant)
            throw new JobScheduleValidationException("cronExpression", "This time-zone transition does not advance the schedule.");
        return next;
    }
}
