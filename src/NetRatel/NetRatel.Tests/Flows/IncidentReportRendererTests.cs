using AutomationTrace.Contracts;
using NetRatel.Shared.Contracts.RatelDesk;
using Xunit;
using static NetRatel.Shared.Contracts.RatelDesk.IncidentReportRenderer;

namespace NetRatel.Tests.Flows;

public sealed class IncidentReportRendererTests
{
    [Theory]
    [InlineData("sensor", "HTTP 503", "HTTP 503 Service Unavailable", "HTTP 200–299")]
    [InlineData("sensor", "TCP refused", "refused", "TCP")]
    [InlineData("sensor", "ICMP timeout", "timed out", "ICMP")]
    [InlineData("sensor", "DNS failure", "not found", "DNS answers 0")]
    [InlineData("sensor", "TLS expiry", "expired", "08 Oct 2026")]
    [InlineData("sensor", "Policy denied", "Monitoring interrupted", "unconfirmed")]
    [InlineData("sensor", "Probe unavailable", "probe was unavailable", "unconfirmed")]
    [InlineData("sensor", "High latency", "succeeded", "982 ms")]
    [InlineData("monitoring", "CPU", "96%", "90% for 5 minutes")]
    [InlineData("monitoring", "Memory", "93%", "10 minutes")]
    [InlineData("monitoring", "Disk space", "4 GiB", "100 GiB")]
    [InlineData("monitoring", "Service stopped", "Queue processor", "Stopped")]
    [InlineData("monitoring", "Client offline", "heartbeat", "Offline")]
    public void Starters_explain_the_event_without_exposing_staff_evidence(string source, string sample, string actual, string expected)
    {
        var message = Preview(Starter(source), sample);
        Assert.Contains(actual, message.PrimaryText);
        Assert.Contains(expected, message.PrimaryText);
        Assert.Contains("Occurrence", message.StaffHtml);
        Assert.DoesNotContain("Occurrence", message.PrimaryHtml);
        Assert.DoesNotContain("Occurrence", message.PrimaryText);
        if (sample is "Policy denied" or "Probe unavailable" or "High latency")
            Assert.DoesNotContain("Down", message.PrimaryText);
    }

    [Theory]
    [InlineData("<script>alert(1)</script>")]
    [InlineData("<p>java<strong>script:</strong>danger</p>")]
    [InlineData("<p>&lt;img&gt;</p>")]
    [InlineData("<p onload=\"alert()\">hello</p>")]
    [InlineData("<p style=\"color:red\">hello</p>")]
    [InlineData("<p><img src=\"https://example.test\"/></p>")]
    [InlineData("<p>https<em>://</em>example.test</p>")]
    [InlineData("<p>Bearer fake-token</p>")]
    [InlineData("<p>password&#x3D;fake</p>")]
    [InlineData("<p data-if=\"alert.sensorDnsAnswers\">token=blocked</p>")]
    [InlineData("<p>{{alert.sensorLocation}}</p>")]
    [InlineData("<p data-if=\"alert.sensorLocation\">staff branch</p>")]
    [InlineData("<p data-if=\"alert.sensorDnsAnswers\">{{alert.occurrenceId}}</p>")]
    [InlineData("<p>{{alert.clientName}}</p>")]
    [InlineData("<p>{{alert.sensorLatency|iso}}</p>")]
    [InlineData("<p>{{sensor.targetLabel}}</p>")]
    [InlineData("<p>{{event.stdout}}</p>")]
    [InlineData("<p>{{alert.notFinished</p>")]
    [InlineData("<table data-history=\"11\"/>")]
    [InlineData("<table data-history=\"1\"/><table data-history=\"1\"/>")]
    [InlineData("<!DOCTYPE test [<!ENTITY secret 'text'>]><p>&secret;</p>")]
    public void Rejects_unapproved_access_html_and_directives_even_in_optional_sections(string unsafeBody)
    {
        var report = Starter("sensor") with { PrimaryHtml = "<p>Hello</p>" + unsafeBody };
        Assert.NotEmpty(Validate(report));
        Assert.Throws<ArgumentException>(() => Preview(report));
    }

    [Fact]
    public void Escapes_measurements_and_preserves_optional_evidence_without_substituting_future_data()
    {
        var context = new AutomationIncidentContext(AutomationTraceContract.AlertContextVersion, "sensor", null, null,
            null, null, "flow", "action", "Failed", null, null, null, [], 0, "available", [])
        {
            Sensor = new(null, "Sales < 1% & data", "HTTP", "https://private.example.test", "Private probe",
                "Down", "UnexpectedStatus", 1, null, null, "HTTP response", DateTimeOffset.UnixEpoch, 123.456, 503)
        };
        var report = Starter("sensor") with
        {
            Subject = "Check",
            PrimaryHtml = """
                <p>{{alert.ruleName}} · {{alert.sensorLatency|decimal}} ms</p>
                <p data-if="alert.lastSuccessAtUtc">Last success {{alert.lastSuccessAtUtc}}</p>
                """,
            StaffHtml = """<p>{{alert.sensorLocation}}</p><table data-history="1"/>"""
        };
        var message = Render(report, context);
        Assert.Contains("Sales &lt; 1% &amp; data", message.PrimaryHtml);
        Assert.Equal("Sales < 1% & data · 123.46 ms", message.PrimaryText);
        Assert.Equal("Private probe", message.StaffText);
        Assert.Single(message.Diagnostics);
        var history = new IncidentReportEvidence(Readings:
            [new(DateTimeOffset.UnixEpoch, "Up", 200), new(DateTimeOffset.UnixEpoch.AddSeconds(60), "Down", 503)]);
        var second = Render(report, context, history);
        Assert.Contains("503", second.StaffText);
        Assert.DoesNotContain("200", second.StaffText);
        Assert.Equal(message.PrimaryText, second.PrimaryText);
        Assert.Throws<ArgumentException>(() => Render(report, context with { SourceKind = "monitoring" }));
    }

    [Fact]
    public void Caps_expansion_depth_and_rendered_bytes()
    {
        var report = Starter("sensor");
        Assert.NotEmpty(Validate(report with { Subject = "{{alert.sensorLocation}}" }));
        Assert.NotEmpty(Validate(report with { SchemaVersion = 2 }));
        Assert.NotEmpty(Validate(report with { PrimaryHtml = "<p>" + new string('a', 12_001) + "</p>" }));
        Assert.NotEmpty(Validate(report with { PrimaryHtml = "<p>" + new string('❤', 5_500) + "</p>" }));
        Assert.NotEmpty(Validate(report with { PrimaryHtml = "<p>" + string.Concat(Enumerable.Repeat("{{alert.ruleName}}", 129)) + "</p>" }));
        Assert.NotEmpty(Validate(report with { PrimaryHtml = string.Concat(Enumerable.Repeat("<p>A</p>", 513)) }));
        Assert.NotEmpty(Validate(report with { PrimaryHtml = "<p>" + string.Concat(Enumerable.Repeat("<em>", 12)) + "x" +
            string.Concat(Enumerable.Repeat("</em>", 12)) + "</p>" }));
    }
}
