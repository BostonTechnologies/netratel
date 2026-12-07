using Microsoft.Extensions.Options;
using NetRatel.API.Services.Jobs;
using NetRatel.Application.Jobs;
using NetRatel.Application.Scripts;
using NetRatel.Shared.Contracts.Jobs;
using Xunit;

namespace NetRatel.Tests.API;

public sealed class JobSchedulePolicyTests
{
    private static readonly DateTimeOffset January = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    [Fact]
    public void Daily_Johannesburg_preview_projects_six_am_to_four_am_utc()
    {
        var preview = Preview("0 6 * * *", "Africa/Johannesburg", January);
        Assert.Equal(January.AddHours(4), preview.NextOccurrences[0].Utc);
        Assert.Equal(6, preview.NextOccurrences[0].Local.Hour);
    }

    [Fact]
    public void Scheduled_source_fingerprint_requires_review_for_new_bytes_and_preserves_placement_moves()
    {
        var script = new ScriptInfo(16, "Disk check", "/Linux/", "", "printf check", null, "Bash", January, January);
        var source = new PinnedJobScriptSnapshot(script, [], Hash(script.Content));
        var job = new JobDefinitionInfo(23, "Daily check", "/Ops/", null, 7, "", January, January, JobScheduleSourcePin.Bind("{}", [source]));
        var definition = new JobDefinitionDetails(job, [], []);
        JobScheduleSourcePin.RequireMatches(new(definition,
            [source with { Script = script with { FolderPath = "/Maintenance/", SourceRevision = 2 } }]));

        var changed = source with { Script = script with { Content = "printf changed", SourceRevision = 2 }, ContentHash = Hash("printf changed") };
        var error = Assert.Throws<JobTargetValidationException>(() => JobScheduleSourcePin.RequireMatches(new(definition, [changed])));
        Assert.Equal("schedule_script_review_required", error.Code);
        var reauthorized = definition with { Job = job with { OptionsJson = JobScheduleSourcePin.Bind(job.OptionsJson!, [changed]) } };
        JobScheduleSourcePin.RequireMatches(new(reauthorized, [changed]));

        static string Hash(string content) => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(content)));
    }

    [Theory]
    [InlineData(JobSchedulePresets.Every30Seconds, 30)]
    [InlineData(JobSchedulePresets.EveryMinute, 60)]
    [InlineData(JobSchedulePresets.Every5Minutes, 300)]
    [InlineData(JobSchedulePresets.Every15Minutes, 900)]
    [InlineData(JobSchedulePresets.Every30Minutes, 1800)]
    [InlineData(JobSchedulePresets.Hourly, 3600)]
    public void Fixed_presets_preview_the_next_five_local_and_utc_times(string cron, int seconds)
    {
        var preview = Preview(cron, "Africa/Johannesburg", January);
        Assert.Equal(cron, preview.CronExpression);
        Assert.Equal(30, preview.MinimumIntervalSeconds);
        Assert.Equal(JobSchedulePresets.Describe(cron), preview.Summary);
        Assert.Equal(Enumerable.Range(1, 5).Select(index => January.AddSeconds(index * seconds)),
            preview.NextOccurrences.Select(time => time.Utc));
        Assert.All(preview.NextOccurrences, time =>
        {
            Assert.Equal(TimeSpan.FromHours(2), time.Local.Offset);
            Assert.Equal(time.Utc, time.Local.ToUniversalTime());
        });
    }

    [Theory]
    [InlineData("MON", "1 8 * * 1", "Monday at 08:01")]
    [InlineData(null, "1 8 * * *", "Daily at 08:01")]
    public void Legacy_local_time_and_weekdays_round_trip_through_canonical_cron(string? weekday, string expression, string summary)
    {
        var dto = new JobScheduleDto(true, "Africa/Johannesburg", "08:01",
            weekday is null ? Enum.GetNames<DayOfWeek>() : ["Monday"]);
        var policy = JobSchedulePolicy.FromInput(dto, null);
        Assert.Equal(expression, policy.CronExpression);
        Assert.Equal(summary, policy.Describe());

        const string options = """
            {"executionPolicy":{"expectedRuntimeSeconds":120},"scheduleAuthority":{"principalId":"synthetic-operator"}}
            """;
        var merged = JobSchedulePolicy.MergeOptionsJson(options, policy);
        var stored = Assert.IsType<JobSchedulePolicy>(JobSchedulePolicy.FromOptionsJson(merged));
        Assert.Equal(dto.TimeOfDay, stored.ToDto().TimeOfDay);
        Assert.Equal(JobScheduleActivation.PendingActivation, stored.ToDto().Activation);
        Assert.Contains("expectedRuntimeSeconds", merged);
        Assert.Contains("synthetic-operator", merged);

        var disabled = JobSchedulePolicy.MergeOptionsJson(merged, stored with { Enabled = false });
        var result = JobSchedulePolicy.FromOptionsJson(disabled)!.ToDto();
        Assert.False(result.Enabled);
        Assert.Equal(JobScheduleActivation.Disabled, result.Activation);
        Assert.Equal(expression, result.CronExpression);
        Assert.Equal(dto.TimeZoneId, result.TimeZoneId);
    }

    [Fact]
    public void Arbitrary_cron_never_fabricates_daily_fields()
    {
        var cron = JobSchedulePolicy.FromInput(new(true, "UTC", CronExpression: "*/30 * * * * *"), null);
        var dto = cron.ToDto();
        Assert.Null(dto.TimeOfDay);
        Assert.Null(dto.DaysOfWeek);
        Assert.DoesNotContain("TimeOfDay", System.Text.Json.JsonSerializer.Serialize(dto));
        Assert.DoesNotContain("DaysOfWeek", System.Text.Json.JsonSerializer.Serialize(dto));
        Assert.Null(JobSchedulePolicy.FromOptionsJson("{nope"));
    }

    [Theory]
    [InlineData("0,59 * * * * *", 30)]
    [InlineData("0 0,59 * * * *", 120)]
    [InlineData("0 0,59 0,23 * * *", 120)]
    [InlineData("0 0 31 FEB *", 30)]
    [InlineData("@hourly", 30)]
    [InlineData("0 0 * * * 2026", 30)]
    [InlineData("H * * * *", 30)]
    [InlineData("0 0 * * MON#2", 30)]
    [InlineData("0 0 L * *", 30)]
    [InlineData("99 * * * *", 30)]
    public void Invalid_or_too_close_calendar_expressions_return_structured_validation(string cron, int minimum)
    {
        var error = Assert.Throws<JobScheduleValidationException>(() => Preview(cron, "UTC", January, minimum));
        Assert.Equal("schedule.cronExpression", error.Field);
    }

    [Fact]
    public void Rejects_unknown_named_zone_and_oversized_expression()
    {
        Assert.Equal("schedule.timeZoneId", Assert.Throws<JobScheduleValidationException>(() =>
            Preview(JobSchedulePresets.Hourly, "Synthetic/Unknown", January)).Field);
        Assert.Equal("schedule.cronExpression", Assert.Throws<JobScheduleValidationException>(() =>
            Preview(new string('1', JobScheduleCron.MaximumExpressionLength + 1), "UTC", January)).Field);
    }

    [Theory]
    [InlineData("0")]
    [InlineData("7")]
    [InlineData("sun")]
    public void Sunday_has_both_numeric_aliases_and_day_fields_must_both_match(string sunday)
    {
        var preview = Preview($"0  0  15 * {sunday}", "UTC", January);
        Assert.EndsWith(sunday.ToUpperInvariant(), preview.CronExpression);
        Assert.All(preview.NextOccurrences, time =>
        {
            Assert.Equal(15, time.Utc.Day);
            Assert.Equal(DayOfWeek.Sunday, time.Utc.DayOfWeek);
        });
    }

    [Fact]
    public void Dst_preview_forwards_nonexistent_local_time_and_preserves_interval_repetition()
    {
        var spring = new DateTimeOffset(2026, 3, 8, 6, 59, 58, TimeSpan.Zero);
        var forwarded = Preview("30 2 * * *", "America/New_York", spring).NextOccurrences[0];
        Assert.Equal(spring.AddSeconds(2), forwarded.Utc);
        Assert.Equal(TimeSpan.FromHours(-4), forwarded.Local.Offset);
        Assert.Equal(3, forwarded.Local.Hour);
        Assert.Throws<JobScheduleValidationException>(() => Preview("15 */5 * * * *", "America/New_York", spring));

        var fall = new DateTimeOffset(2026, 11, 1, 5, 59, 59, TimeSpan.Zero);
        var repeated = Preview(JobSchedulePresets.Every30Seconds, "America/New_York", fall);
        Assert.Equal(fall.AddSeconds(1), repeated.NextOccurrences[0].Utc);
        Assert.Equal(TimeSpan.FromHours(-5), repeated.NextOccurrences[0].Local.Offset);

        var fixedTime = Preview("30 1 * * *", "America/New_York", fall.AddHours(-1));
        Assert.Equal(1, fixedTime.NextOccurrences[0].Utc.Day);
        Assert.Equal(2, fixedTime.NextOccurrences[1].Utc.Day);
    }

    private static JobSchedulePreviewDto Preview(string cron, string zone, DateTimeOffset now, int minimum = 30) =>
        new JobScheduleCron(Options.Create(new JobScheduleSettings { MinimumIntervalSeconds = minimum }))
            .Preview(new(true, zone, CronExpression: cron), now);
}
