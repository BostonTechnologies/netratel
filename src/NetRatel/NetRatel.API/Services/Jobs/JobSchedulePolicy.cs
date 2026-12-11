using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using NetRatel.Application.Jobs;
using NetRatel.Shared.Contracts.Jobs;

namespace NetRatel.API.Services.Jobs;

public sealed record JobSchedulePolicy(bool Enabled, string TimeZoneId, string? CronExpression)
{
    public const string DefaultTimeZoneId = "Africa/Johannesburg";
    public const string OptionsPropertyName = "schedule";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private static readonly DayOfWeek[] AllDays = Enum.GetValues<DayOfWeek>();

    public JobScheduleDto ToDto(JobDefinitionScheduleState? state = null)
    {
        var (time, days) = LegacyFields();
        var activation = state?.Activation ?? JobScheduleActivation.None;
        if (activation == JobScheduleActivation.None)
            activation = Enabled ? JobScheduleActivation.PendingActivation : JobScheduleActivation.Disabled;
        return new(Enabled, TimeZoneId, time, days, CronExpression)
        {
            Revision = state?.Revision ?? 0,
            Activation = activation,
            NextScheduledAtUtc = state?.NextScheduledAtUtc,
            PreviousOccurrence = state?.PreviousOccurrenceJson is { } occurrence
                ? JsonSerializer.Deserialize<JobScheduleOccurrenceDto>(occurrence, Json) : null
        };
    }

    public string Describe()
    {
        if (JobSchedulePresets.Describe(CronExpression ?? "") is { } preset) return preset;
        var (time, days) = LegacyFields();
        if (time is null || days is null) return $"Cron {CronExpression}";
        return days.Count == 7 ? $"Daily at {time}" : $"{string.Join(", ", days)} at {time}";
    }

    public static JobSchedulePolicy? FromJob(JobDefinitionInfo job) => FromOptionsJson(job.OptionsJson);

    internal static JobSchedulePolicy FromInput(JobScheduleDto dto, JobSchedulePolicy? saved)
    {
        var timeZoneId = string.IsNullOrWhiteSpace(dto.TimeZoneId)
            ? saved?.TimeZoneId ?? DefaultTimeZoneId : dto.TimeZoneId.Trim();
        if (dto.CronExpression is not null)
            return new(dto.Enabled, timeZoneId, dto.CronExpression);

        if (dto.TimeOfDay is not null || dto.DaysOfWeek is not null)
            return new(dto.Enabled, timeZoneId, LegacyExpression(dto.TimeOfDay, dto.DaysOfWeek));

        return new(dto.Enabled, timeZoneId, saved?.CronExpression);
    }

    public static JobSchedulePolicy? FromOptionsJson(string? optionsJson)
    {
        if (string.IsNullOrWhiteSpace(optionsJson)) return null;
        try
        {
            using var doc = JsonDocument.Parse(optionsJson);
            if (doc.RootElement.ValueKind != JsonValueKind.Object ||
                !doc.RootElement.TryGetProperty(OptionsPropertyName, out var schedule) ||
                schedule.ValueKind != JsonValueKind.Object) return null;

            var enabled = !schedule.TryGetProperty("enabled", out var enabledNode) ||
                enabledNode.ValueKind == JsonValueKind.True ||
                enabledNode.ValueKind == JsonValueKind.String && bool.TryParse(enabledNode.GetString(), out var value) && value;
            var zone = ReadString(schedule, "timeZoneId") ?? DefaultTimeZoneId;
            if (schedule.TryGetProperty("cronExpression", out var cron))
                return new(enabled, zone, cron.ValueKind == JsonValueKind.String ? cron.GetString() : null);

            var time = ReadString(schedule, "timeOfDay") ?? "08:00";
            var days = schedule.TryGetProperty("daysOfWeek", out var daysNode) && daysNode.ValueKind == JsonValueKind.Array
                ? daysNode.EnumerateArray().Select(day => day.ValueKind == JsonValueKind.String ? day.GetString() : null)
                : AllDays.Select(day => day.ToString());
            return new(enabled, zone, LegacyExpression(time, days));
        }
        catch (JsonException) { return null; }
        catch (JobScheduleValidationException) { return null; }
    }

    public static string MergeOptionsJson(string? optionsJson, JobSchedulePolicy schedule)
    {
        var root = ReadOptions(optionsJson);
        var (time, days) = schedule.LegacyFields();
        var node = new JsonObject
        {
            ["enabled"] = schedule.Enabled,
            ["timeZoneId"] = schedule.TimeZoneId,
            ["cronExpression"] = schedule.CronExpression
        };
        if (time is not null)
        {
            node["timeOfDay"] = time;
            node["daysOfWeek"] = JsonSerializer.SerializeToNode(days, Json);
        }
        root[OptionsPropertyName] = node;
        return root.ToJsonString(Json);
    }

    internal static JsonObject ReadOptions(string? optionsJson)
    {
        try { return JsonNode.Parse(optionsJson ?? "{}") as JsonObject ?? new(); }
        catch (JsonException) { return new(); }
    }

    private static string LegacyExpression(string? timeText, IEnumerable<string?>? dayNames)
    {
        if (!TimeOnly.TryParse(timeText, CultureInfo.InvariantCulture, out var time))
            throw new JobScheduleValidationException("timeOfDay", "Enter a valid local time of day.");
        var days = new HashSet<int>();
        foreach (var name in dayNames ?? [])
        {
            if (!Enum.TryParse<DayOfWeek>(name, true, out var day) || !Enum.IsDefined(day))
                throw new JobScheduleValidationException("daysOfWeek", "Choose valid weekdays.");
            days.Add((int)day);
        }
        if (days.Count == 0)
            throw new JobScheduleValidationException("daysOfWeek", "Choose at least one weekday.");
        var weekday = days.Count == 7 ? "*" : string.Join(",", days.Order());
        return FormattableString.Invariant($"{time.Minute} {time.Hour} * * {weekday}");
    }

    private (string? Time, IReadOnlyList<string>? Days) LegacyFields()
    {
        if (CronExpression is null) return (null, null);
        var fields = CronExpression.Split(' ');
        if (fields.Length == 6 && fields[0] == "0") fields = fields[1..];
        if (fields.Length != 5 || fields[2] != "*" || fields[3] != "*" ||
            !int.TryParse(fields[0], NumberStyles.None, CultureInfo.InvariantCulture, out var minute) || minute is < 0 or > 59 ||
            !int.TryParse(fields[1], NumberStyles.None, CultureInfo.InvariantCulture, out var hour) || hour is < 0 or > 23)
            return (null, null);

        var days = fields[4] == "*" ? AllDays : ReadCronWeekdays(fields[4]);
        return days is null
            ? (null, null)
            : (new TimeOnly(hour, minute).ToString("HH:mm", CultureInfo.InvariantCulture),
                days.OrderBy(day => day == DayOfWeek.Sunday ? 7 : (int)day).Select(day => day.ToString()).ToArray());
    }

    private static DayOfWeek[]? ReadCronWeekdays(string field)
    {
        var days = new HashSet<DayOfWeek>();
        foreach (var token in field.Split(','))
        {
            var day = Array.FindIndex(AllDays, value => string.Equals(value.ToString()[..3], token, StringComparison.OrdinalIgnoreCase));
            if (day < 0 && (!int.TryParse(token, NumberStyles.None, CultureInfo.InvariantCulture, out day) || day is < 0 or > 7))
                return null;
            days.Add((DayOfWeek)(day % 7));
        }
        return days.ToArray();
    }

    private static string? ReadString(JsonElement root, string name)
        => root.TryGetProperty(name, out var node) && node.ValueKind == JsonValueKind.String ? node.GetString() : null;
}

public sealed class JobScheduleValidationException(string field, string message, string? code = null) : Exception(message)
{
    public string Field { get; } = $"schedule.{field}";
    public string Code { get; } = code ?? (field switch
    {
        "cronExpression" or "timeOfDay" or "daysOfWeek" => "schedule_cron_invalid",
        "timeZoneId" => "schedule_zone_invalid",
        _ => "schedule_authority_invalid"
    });
}
