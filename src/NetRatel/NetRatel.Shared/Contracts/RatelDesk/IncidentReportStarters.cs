using AutomationTrace.Contracts;

namespace NetRatel.Shared.Contracts.RatelDesk;

public static partial class IncidentReportRenderer
{
    public static IncidentReportDefinition Starter(string sourceKind) => sourceKind switch
    {
        "sensor" => new("sensor", "{{alert.ruleName}} · {{alert.state}}",
            """
            <h2>{{alert.ruleName}}</h2>
            <p><strong>{{alert.state}}</strong> · {{alert.sensorType}} service</p>
            <p>{{alert.sensorReason}}</p>
            <p data-if="alert.expected">Expected {{alert.expected}}.</p>
            <table>
              <tr data-if="alert.severity"><th>Severity</th><td>{{alert.severity}}</td></tr>
              <tr><th>Alert condition</th><td>{{alert.condition}}</td></tr>
              <tr><th>Consecutive readings</th><td>{{alert.sensorConsecutiveCount}}</td></tr>
              <tr data-if="alert.sensorThreshold"><th>Breach threshold</th><td>{{alert.sensorThreshold}} checks</td></tr>
              <tr data-if="alert.sensorInterval"><th>Poll interval</th><td>{{alert.sensorInterval}} s</td></tr>
              <tr data-if="alert.sensorLatency"><th>Latency</th><td>{{alert.sensorLatency}} ms</td></tr>
              <tr data-if="alert.sensorDnsAnswers"><th>DNS answers</th><td>{{alert.sensorDnsAnswers}}</td></tr>
              <tr data-if="alert.sensorCertificateExpiresAtUtc"><th>Certificate expiry</th><td>{{alert.sensorCertificateExpiresAtUtc}}</td></tr>
              <tr data-if="alert.lastSuccessAtUtc"><th>Last success</th><td>{{alert.lastSuccessAtUtc}}</td></tr>
              <tr data-if="alert.firstFailureAtUtc"><th>First failure</th><td>{{alert.firstFailureAtUtc}}</td></tr>
              <tr><th>Observed</th><td>{{alert.observedAtUtc}}</td></tr>
              <tr data-if="alert.raisedAtUtc"><th>Raised</th><td>{{alert.raisedAtUtc}}</td></tr>
            </table>
            """,
            """
            <h2>Probe evidence</h2>
            <p>{{alert.ruleName}} · {{alert.sensorLocation}}</p>
            <table>
              <tr><th>Result</th><td>{{alert.sensorStatus}}</td></tr>
              <tr><th>Reason</th><td>{{alert.sensorFailure}}</td></tr>
              <tr data-if="alert.sensorHttpStatus"><th>HTTP status</th><td>{{alert.sensorHttpStatus}}</td></tr>
              <tr data-if="alert.occurrenceId"><th>Occurrence</th><td>{{alert.occurrenceId}}</td></tr>
            </table>
            <p data-if="alert.occurrenceLink">{{alert.occurrenceLink}}</p>
            <table data-history="5" />
            """),
        "monitoring" => new("monitoring", "{{alert.ruleName}} · {{alert.resource}}",
            """
            <h2>{{alert.ruleName}}</h2>
            <p><strong>{{alert.severity}}</strong> · {{alert.state}}</p>
            <p>Monitoring detected a breach on {{alert.resource}}.</p>
            <table>
              <tr><th>Metric</th><td>{{alert.metric}}</td></tr>
              <tr data-if="alert.formattedValue"><th>Observed value</th><td>{{alert.formattedValue}}</td></tr>
              <tr data-if="alert.condition"><th>Alert condition</th><td>{{alert.condition}}</td></tr>
              <tr data-if="alert.recoveryCondition"><th>Recovery</th><td>{{alert.recoveryCondition}}</td></tr>
              <tr data-if="alert.diskFreeBytes"><th>Free space</th><td>{{alert.diskFreeBytes|gib}}</td></tr>
              <tr data-if="alert.diskTotalBytes"><th>Capacity</th><td>{{alert.diskTotalBytes|gib}}</td></tr>
              <tr data-if="alert.firstFailureAtUtc"><th>First failure</th><td>{{alert.firstFailureAtUtc}}</td></tr>
              <tr data-if="alert.lastSuccessAtUtc"><th>Last success</th><td>{{alert.lastSuccessAtUtc}}</td></tr>
              <tr><th>Observed</th><td>{{alert.observedAtUtc}}</td></tr>
              <tr><th>Raised</th><td>{{alert.raisedAtUtc}}</td></tr>
            </table>
            """,
            """
            <h2>Monitoring evidence</h2>
            <p>{{alert.ruleName}} · {{alert.resource}}</p>
            <table>
              <tr><th>Monitored client</th><td>{{alert.clientName}}</td></tr>
              <tr data-if="alert.tenantName"><th>Tenant</th><td>{{alert.tenantName}}</td></tr>
              <tr data-if="alert.occurrenceId"><th>Occurrence</th><td>{{alert.occurrenceId}}</td></tr>
            </table>
            <p data-if="alert.occurrenceLink">{{alert.occurrenceLink}}</p>
            """),
        _ => throw new ArgumentException("Select a sensor or monitoring report.")
    };

    public static IReadOnlyList<string> Samples(string sourceKind) => sourceKind switch
    {
        "sensor" => ["HTTP 503", "TCP refused", "DNS failure", "ICMP timeout", "TLS expiry", "High latency", "Policy denied", "Probe unavailable"],
        "monitoring" => ["Disk space", "CPU", "Memory", "Service stopped", "Client offline"],
        _ => throw new ArgumentException("Select a sensor or monitoring report.")
    };

    // Synthetic data has no live target, credential, destination or clickable link.
    private static (AutomationIncidentContext Context, IncidentReportEvidence Evidence) Sample(string? sourceKind, string? sample)
    {
        ArgumentNullException.ThrowIfNull(sourceKind);
        var samples = Samples(sourceKind);
        sample ??= samples[0];
        if (!samples.Contains(sample, StringComparer.Ordinal)) throw new ArgumentException("Select a sample for this report source.");
        var observed = new DateTimeOffset(2026, 10, 9, 14, 32, 0, TimeSpan.Zero);
        var raised = observed.AddSeconds(1);
        var context = new AutomationIncidentContext(AutomationTraceContract.AlertContextVersion, sourceKind,
            null, null, null, null, "10000000-0000-4000-8000-000000000001", "10000000-0000-4000-8000-000000000002",
            "Failed", null, null, null, [], 0, "available", [])
        { AlertSource = new("10000000-0000-4000-8000-000000000003", null) };
        if (sourceKind == "monitoring")
        {
            IncidentMonitoringEvidence Metric(string rule, string resource, string metric, string value, string threshold,
                string recovery, double? number = null, IncidentDiskEvidence? disk = null) =>
                new("Example tenant", "West worker", null, rule, resource, metric, "Critical", "Firing", number,
                    value, threshold, recovery, observed, raised, disk);
            var monitoring = sample switch
            {
                "CPU" => Metric("High CPU utilization", "Application worker", "CPU", "96%", "Above 90% for 5 minutes", "Below 80%", 96),
                "Memory" => Metric("Memory pressure", "Application worker", "Memory", "93%", "Above 90% for 10 minutes", "Below 85%", 93),
                "Service stopped" => Metric("Queue processor stopped", "Queue processor", "Service", "Stopped", "Not running for 2 minutes", "Running"),
                "Client offline" => Metric("Client unavailable", "Application worker", "Client availability", "Offline", "No heartbeat for 5 minutes", "Online"),
                _ => Metric("Low disk space", "Data volume", "Disk free space", "4%", "Below 10% for 5 minutes", "Above 15%", 4,
                    new(100UL << 30, 4UL << 30, "ext4"))
            };
            return (context with { Monitoring = monitoring }, new(raised, monitoring.Severity, Priority: 2));
        }

        var (protocol, availability, status, name) = sample switch
        {
            "TCP refused" => ("TCP", "Down", "ConnectionRefused", "Message broker"),
            "DNS failure" => ("DNS", "Down", "NameNotFound", "Store address"),
            "ICMP timeout" => ("ICMP", "Down", "TimedOut", "Office gateway"),
            "TLS expiry" => ("TLS", "Down", "CertificateExpired", "Store certificate"),
            "High latency" => ("HTTP", "Up", "None", "Checkout API"),
            "Policy denied" => ("HTTP", "Unknown", "PolicyDenied", "Checkout API"),
            "Probe unavailable" => ("HTTP", "Unknown", "ExecutorUnavailable", "Checkout API"),
            _ => ("HTTP", "Down", "UnexpectedStatus", "Checkout API")
        };
        int? http = sample switch { "HTTP 503" => 503, "High latency" => 200, _ => null };
        double? latency = sample switch { "HTTP 503" => 241, "High latency" => 982, _ => null };
        var condition = availability switch
        {
            "Up" => "Latency above 750 ms",
            "Unknown" => "No confirmed readings",
            _ => "Consecutive failed checks"
        };
        var sensor = new IncidentSensorEvidence("Example tenant", name, protocol, null, "Server", availability, status, 3, 3, 60,
            condition, observed, latency, http, protocol == "DNS" ? 0 : null, protocol == "TLS" ? observed.AddDays(-1) : null);
        var history = new IncidentReportReading[]
        {
            new(observed, availability, http, latency),
            new(observed.AddMinutes(-1), availability, http, latency + 6),
            new(observed.AddMinutes(-2), availability, http, latency + 17),
            new(observed.AddMinutes(-3), "Up", protocol == "HTTP" ? 200 : null, 128)
        };
        return (context with { Sensor = sensor }, new(raised, "Critical", history,
            availability == "Down" ? observed.AddMinutes(-2) : null, observed.AddMinutes(-3),
            sample == "HTTP 503" ? "HTTP 200–299" : null, 2));
    }
}
