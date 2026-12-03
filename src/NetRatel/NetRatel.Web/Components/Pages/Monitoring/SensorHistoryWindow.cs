using MudBlazor;
using NetRatel.Shared.Contracts.Sensors;

namespace NetRatel.Web.Components.Pages.Monitoring;

public readonly record struct SensorHistoryWindow(DateTimeOffset FromUtc, DateTimeOffset ToExclusiveUtc)
{
    public string Display => $"{FromUtc:dd MMM yyyy HH:mm:ss} – {ToExclusiveUtc:dd MMM yyyy HH:mm:ss} UTC";

    public static SensorHistoryWindow Preset(int hours, DateTimeOffset now)
    {
        var end = DateTimeOffset.FromUnixTimeSeconds(now.ToUnixTimeSeconds());
        return new(end.AddHours(-hours), end);
    }

    public static SensorHistoryWindow ForBucket(SensorAvailabilityPoint point) =>
        new(point.FromUtc.ToUniversalTime(), point.ToExclusiveUtc.ToUniversalTime());

    public static bool TryCustom(DateRange? dates, TimeSpan? startTime, TimeSpan? endTime,
        out SensorHistoryWindow window, out string? error)
    {
        window = default;
        if (dates is not { Start: { } start, End: { } end })
        {
            error = "Choose a start date and an end date.";
            return false;
        }
        if (startTime < TimeSpan.Zero || startTime >= TimeSpan.FromDays(1) ||
            endTime < TimeSpan.Zero || endTime >= TimeSpan.FromDays(1) ||
            (endTime is null && end.Date == DateTime.MaxValue.Date))
        {
            error = "Choose a supported UTC start and end time.";
            return false;
        }

        var from = new DateTimeOffset(DateTime.SpecifyKind(start.Date, DateTimeKind.Utc)) + (startTime ?? TimeSpan.Zero);
        var to = new DateTimeOffset(DateTime.SpecifyKind(end.Date, DateTimeKind.Utc)) + (endTime ?? TimeSpan.FromDays(1));
        error = to <= from ? "The exclusive end must be after the start." :
            to - from > TimeSpan.FromDays(SensorLimits.RawRetentionDays)
                ? $"Choose a window of {SensorLimits.RawRetentionDays} days or less." : null;
        if (error is not null) return false;
        window = new(from, to);
        return true;
    }
}
