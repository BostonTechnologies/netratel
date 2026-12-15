using System.Globalization;
using System.Xml.Linq;
using AutomationTrace.Contracts;
using NetRatel.Shared.Contracts.Flows;
using NetRatel.Shared.Contracts.Sensors;

namespace NetRatel.Shared.Contracts.RatelDesk;

public static partial class IncidentReportRenderer
{
    private sealed record Binding(IncidentReportField Field, object? Value);

    public static IReadOnlyList<IncidentReportField> Fields(string sourceKind, string? sample = null)
    {
        var (context, evidence) = Sample(sourceKind, sample);
        return Bind(context, evidence).Values.Select(binding => binding.Field).ToArray();
    }

    // Report fields deliberately omit targets, headers, diagnostic/AI output, hostnames and raw URLs.
    // Common Flow paths retain their catalogue labels. Report-only paths require an explicit projection.
    private static Dictionary<string, Binding> Bind(AutomationIncidentContext context, IncidentReportEvidence? evidence)
    {
        var values = new Dictionary<string, Binding>(StringComparer.Ordinal);
        void Add(string group, string path, string label, object? value, string type = "text",
            string? unit = null, bool staff = false)
        {
            var flow = FlowBindingCatalogue.AlertFields.FirstOrDefault(f => f.Path == path);
            if (value is string text)
            {
                if (text.Length > 512) throw new ArgumentException($"The captured {label} value is too long.");
                if (string.IsNullOrWhiteSpace(text)) value = null;
            }
            if (value is double number && !double.IsFinite(number))
                throw new ArgumentException("Captured report measurements must be finite.");
            string[] formats = type switch
            {
                "time" => ["date", "time", "iso"],
                "number" when unit == "bytes" => ["gib", "mib"],
                "number" => ["whole", "decimal"],
                _ => ["upper", "lower"]
            };
            var name = string.IsNullOrEmpty(label) ? flow?.Name ?? path : label;
            values.Add(path, new(new(path, name, group, type, unit, staff, Format(value, null), formats), value));
        }

        var sensor = context.Sensor;
        var monitoring = context.Monitoring;
        Add("Alert", "alert.ruleName", sensor is null ? "Rule name" : "Sensor name", sensor?.SensorName ?? monitoring?.Rule);
        Add("Alert", "alert.source", "Alert source", sensor is null ? "Infrastructure" : "Sensors");
        Add("Alert", "alert.severity", "", monitoring?.Severity ?? evidence?.Severity);
        Add("Alert", "alert.state", "Current state", sensor is null ? monitoring?.State : State(sensor));
        Add("Alert", "alert.condition", "", sensor?.FailureCondition ?? monitoring?.BreachCondition);
        Add("Alert", "alert.expected", "Expected result", evidence?.Expected);
        Add("Timing", "alert.observedAtUtc", "", sensor?.ObservedAtUtc ?? monitoring?.ObservedAtUtc, "time", "UTC");
        Add("Timing", "alert.raisedAtUtc", "", monitoring?.RaisedAtUtc ?? evidence?.RaisedAtUtc, "time", "UTC");
        Add("Timing", "alert.firstFailureAtUtc", "First observed failure", evidence?.FirstFailureAtUtc, "time", "UTC");
        Add("Timing", "alert.lastSuccessAtUtc", "Last successful reading", evidence?.LastSuccessAtUtc, "time", "UTC");
        if (sensor is not null)
        {
            Add("Sensor", "alert.sensorType", "Protocol", sensor.Protocol);
            Add("Sensor", "alert.sensorStatus", "Availability", CoverageLost(sensor) ? "Unknown" : sensor.Availability);
            Add("Sensor", "alert.sensorFailure", "Reason code", sensor.Status, staff: true);
            Add("Sensor", "alert.sensorReason", "What happened", Describe(sensor));
            Add("Sensor", "alert.sensorLocation", "Probe location", sensor.ProbeLocation, staff: true);
            Add("Sensor", "alert.sensorConsecutiveCount", "Consecutive readings", sensor.ConsecutiveFailures, "number", "checks");
            Add("Sensor", "alert.sensorThreshold", "Breach threshold", sensor.FailureThreshold, "number", "checks");
            Add("Sensor", "alert.sensorInterval", "Poll interval", sensor.CheckIntervalSeconds, "number", "s");
            Add("Measurements", "alert.sensorHttpStatus", "HTTP status", sensor.HttpStatus, "number");
            Add("Measurements", "alert.sensorLatency", "Latency", sensor.ResponseMilliseconds, "number", "ms");
            Add("Measurements", "alert.sensorDnsAnswers", "DNS answers", sensor.DnsAnswers, "number");
            Add("Measurements", "alert.sensorCertificateExpiresAtUtc", "Certificate expires", sensor.CertificateExpiresAtUtc, "time", "UTC");
        }
        if (monitoring is not null)
        {
            Add("Infrastructure", "alert.clientName", "Monitored client", monitoring.Client, staff: true);
            Add("Infrastructure", "alert.resource", "Monitored resource", monitoring.Resource);
            Add("Infrastructure", "alert.metric", "", monitoring.Metric);
            Add("Infrastructure", "alert.recoveryCondition", "", monitoring.RecoveryCondition);
            Add("Measurements", "alert.formattedValue", "Observed value", monitoring.DisplayValue ?? Format(monitoring.MeasuredValue, null));
            Add("Measurements", "alert.numericValue", "", monitoring.MeasuredValue, "number");
            Add("Measurements", "alert.diskFreeBytes", "", monitoring.Disk?.FreeBytes, "number", "bytes");
            Add("Measurements", "alert.diskTotalBytes", "", monitoring.Disk?.TotalBytes, "number", "bytes");
        }
        Add("Source & routing", "alert.tenantName", "Tenant", sensor?.Tenant ?? monitoring?.Tenant, staff: true);
        Add("Source & routing", "alert.occurrenceId", "Occurrence ID", context.AlertSource?.OccurrenceId, staff: true);
        Add("Source & routing", "alert.occurrenceLink", "Source link label",
            context.Links.Any(l => l.Kind == "monitoring-occurrence") ? "Open the occurrence from the staff source links." : null, staff: true);
        Add("Source & routing", "mapping.priority", "Mapped priority", evidence?.Priority, "number", staff: true);
        return values;
    }

    private static string? Format(object? value, string? format)
    {
        var culture = CultureInfo.InvariantCulture;
        return value switch
        {
            null => null,
            string text => format switch { "upper" => text.ToUpperInvariant(), "lower" => text.ToLowerInvariant(), _ => text },
            DateTimeOffset time => time.UtcDateTime.ToString(format switch
            {
                "date" => "dd MMM yyyy", "time" => "HH:mm:ss", "iso" => "O", _ => "dd MMM yyyy HH:mm:ss 'UTC'"
            }, culture),
            ulong bytes when format == "gib" => FormattableString.Invariant($"{bytes / 1073741824d:0.##} GiB"),
            ulong bytes when format == "mib" => FormattableString.Invariant($"{bytes / 1048576d:0.##} MiB"),
            IFormattable number => number.ToString(format switch { "whole" => "0", "decimal" => "0.00", _ => "0.##" }, culture),
            _ => throw new ArgumentException("Unsupported evidence type.")
        };
    }

    private static bool CoverageLost(IncidentSensorEvidence sensor) => sensor.Availability == "Unknown" ||
        sensor.Status is nameof(SensorFailure.PolicyDenied) or nameof(SensorFailure.ExecutorUnavailable) or
            nameof(SensorFailure.ExecutorPermissionDenied) or nameof(SensorFailure.CredentialUnavailable) or
            nameof(SensorFailure.MissedDeadline) or nameof(SensorFailure.Overloaded) or nameof(SensorFailure.Unsupported) or
            nameof(SensorFailure.Cancelled);

    private static string State(IncidentSensorEvidence sensor) => CoverageLost(sensor) ? "Monitoring interrupted" :
        sensor.Availability == "Up" ? "Threshold breached" : "Down";

    private static string Describe(IncidentSensorEvidence sensor) => sensor.Status switch
    {
        nameof(SensorFailure.PolicyDenied) => "Policy blocked the check. Availability is unconfirmed.",
        nameof(SensorFailure.ExecutorUnavailable) => "The probe was unavailable. Availability is unconfirmed.",
        nameof(SensorFailure.ExecutorPermissionDenied) => "The probe lacked permission. Availability is unconfirmed.",
        nameof(SensorFailure.CredentialUnavailable) => "The check could not authenticate. Availability is unconfirmed.",
        _ when CoverageLost(sensor) => "No confirmed reading was available.",
        _ when sensor.Availability == "Up" => "The check succeeded but a measured value breached its threshold.",
        nameof(SensorFailure.NameNotFound) => "The requested DNS name was not found.",
        nameof(SensorFailure.DnsServerFailure) => "The DNS server reported a failure.",
        nameof(SensorFailure.ConnectionRefused) => "The endpoint refused the connection.",
        nameof(SensorFailure.TimedOut) => "The check timed out before a response arrived.",
        nameof(SensorFailure.NetworkUnreachable) => "The probe could not reach the network.",
        nameof(SensorFailure.TlsUntrusted) => "The certificate chain was not trusted.",
        nameof(SensorFailure.TlsNameMismatch) => "The certificate name did not match the service.",
        nameof(SensorFailure.CertificateExpired) => "The service certificate expired.",
        nameof(SensorFailure.UnexpectedStatus) when sensor.HttpStatus is { } code =>
            FormattableString.Invariant($"The application returned HTTP {code}{(code == 503 ? " Service Unavailable" : "")}."),
        nameof(SensorFailure.AssertionFailed) => "The response did not match the expected result.",
        nameof(SensorFailure.ResponseLimitExceeded) => "The response exceeded the permitted size.",
        nameof(SensorFailure.RedirectDenied) => "The check rejected a redirect.",
        nameof(SensorFailure.ProtocolError) => "The response did not match the expected protocol.",
        _ => "The check failed."
    };

    private static XElement History(IReadOnlyList<IncidentReportReading> readings, int limit)
    {
        var body = new XElement("tbody");
        foreach (var row in readings.OrderByDescending(r => r.ObservedAtUtc).Take(limit))
        {
            if (row.Outcome is not ("Up" or "Down" or "Unknown") || row.HttpStatus is < 100 or > 599 ||
                row.Milliseconds is { } latency && (!double.IsFinite(latency) || latency < 0))
                throw new ArgumentException("An invalid reading was captured.");
            body.Add(new XElement("tr", new XElement("td", Format(row.ObservedAtUtc, null)),
                new XElement("td", row.Outcome), new XElement("td", Format(row.HttpStatus, null) ?? "—"),
                new XElement("td", Format(row.Milliseconds, null) ?? "—")));
        }
        return new XElement("table", new XElement("thead", new XElement("tr", new XElement("th", "Observed"),
            new XElement("th", "State"), new XElement("th", "HTTP"), new XElement("th", "ms"))), body);
    }
}
