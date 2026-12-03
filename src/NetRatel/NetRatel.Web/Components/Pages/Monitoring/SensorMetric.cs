using NetRatel.Shared.Contracts.Sensors;

namespace NetRatel.Web.Components.Pages.Monitoring;

public sealed record SensorMetric(string Name, string Definition, string Unit, double? Value)
{
    public string DisplayValue => Unit == "polls" ? Value?.ToString("N0") ?? "Unavailable" : Format(Value, Unit);

    public static SensorMetric[] DurationSummary(SensorAvailabilityPoint? point) =>
    [
        new("Latest", "Total duration of the latest eligible scheduled poll by slot time.", "ms", point?.LatestDurationMilliseconds),
        new("p50", "Median total duration across eligible scheduled polls.", "ms", point?.P50Milliseconds),
        new("p95", "95th percentile of total duration across eligible scheduled polls.", "ms", point?.P95Milliseconds),
        new("Samples", "Completed, successful scheduled polls with a valid total duration.", "polls", point?.DurationSampleCount)
    ];

    public static string Format(double? value, string unit) => value is { } number
        ? $"{number:0.##} {unit}".TrimEnd() : "Unavailable";

    public static string ChannelName(SensorChannel channel) => channel switch
    {
        SensorChannel.TotalMilliseconds => "Total duration",
        SensorChannel.HeadersMilliseconds => "Time to headers",
        SensorChannel.ConnectMilliseconds => "TCP connect duration",
        SensorChannel.RoundTripMilliseconds => "ICMP round-trip duration",
        SensorChannel.CertificateDaysRemaining => "Certificate days remaining",
        SensorChannel.DnsAnswers => "DNS answer count",
        SensorChannel.HttpStatus => "HTTP status",
        SensorChannel.ResponseBytes => "Response size",
        _ => channel.ToString()
    };

    public static string ChannelUnit(SensorChannel channel) => channel switch
    {
        SensorChannel.TotalMilliseconds or SensorChannel.HeadersMilliseconds or
            SensorChannel.ConnectMilliseconds or SensorChannel.RoundTripMilliseconds => "ms",
        SensorChannel.CertificateDaysRemaining => "days",
        SensorChannel.DnsAnswers => "answers",
        SensorChannel.ResponseBytes => "bytes",
        _ => ""
    };
}
