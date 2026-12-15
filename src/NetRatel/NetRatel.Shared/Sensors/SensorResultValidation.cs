using NetRatel.Shared.Contracts.Sensors;

namespace NetRatel.Shared.Sensors;

public static class SensorResultValidation
{
    public static SensorFailure? MonitoringFault(SensorProbeResult? result) =>
        result is { Outcome: SensorOutcome.Unknown, Failure: SensorFailure.ExecutorUnavailable or SensorFailure.Unsupported or
            SensorFailure.PolicyDenied or SensorFailure.CredentialUnavailable or SensorFailure.ExecutorPermissionDenied or
            SensorFailure.ExecutionIdentityUnavailable or SensorFailure.ExecutionPermissionDenied or SensorFailure.DelegatedPolicyDenied or
            SensorFailure.ExecutionCredentialUnavailable or SensorFailure.DestinationDenied } ? result.Failure : null;

    public static bool Valid(SensorKind kind, SensorProbeResult result)
    {
        if (result?.Measurements is not { } values || !Enum.IsDefined(result.Outcome) || !Enum.IsDefined(result.Failure))
            return false;
        if (result.Outcome == SensorOutcome.Unknown)
            return result.Failure is >= SensorFailure.ExecutorUnavailable and <= SensorFailure.Overloaded or
                SensorFailure.Cancelled or >= SensorFailure.ExecutorPermissionDenied &&
                values == new SensorMeasurements();
        if ((result.Outcome == SensorOutcome.Up) != (result.Failure == SensorFailure.None) ||
            result.Outcome == SensorOutcome.Down && result.Failure is < SensorFailure.NameNotFound or
                SensorFailure.Cancelled or >= SensorFailure.ExecutorPermissionDenied)
            return false;
        return ValidDuration(values.TotalMilliseconds) &&
            OnlyHttp(kind, values) &&
            (values.ConnectMilliseconds is null || kind is SensorKind.Tcp or SensorKind.Tls && ValidDuration(values.ConnectMilliseconds)) &&
            (values.DnsAnswers is null || kind == SensorKind.Dns && values.DnsAnswers is >= 0 and <= SensorLimits.MaximumDnsAnswers) &&
            (values.RoundTripMilliseconds is null || kind == SensorKind.Icmp && ValidDuration(values.RoundTripMilliseconds)) &&
            (values.CertificateExpiresAtUtc is null && values.CertificateDaysRemaining is null ||
                kind == SensorKind.Tls && values.CertificateExpiresAtUtc is not null &&
                values.CertificateDaysRemaining is >= -1000000 and <= 1000000);
    }

    private static bool OnlyHttp(SensorKind kind, SensorMeasurements values)
    {
        if (kind != SensorKind.Http) return values.HttpStatus is null && values.ResponseBytes is null &&
            values.HeadersMilliseconds is null && !values.ResponseTruncated;
        return (values.HttpStatus is null or >= 100 and <= 599) &&
            (values.ResponseBytes is null or >= 0 and <= SensorLimits.MaximumResponseBytes) &&
            ValidDuration(values.HeadersMilliseconds) &&
            (!values.ResponseTruncated || values.ResponseBytes == SensorLimits.MaximumResponseBytes);
    }

    private static bool ValidDuration(double? value) => value is null or >= 0 and <= SensorLimits.MaximumRecordedDurationMilliseconds;
}
