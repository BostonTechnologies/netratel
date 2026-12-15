using System.Text.Json.Serialization;

namespace NetRatel.Shared.Contracts.RatelDesk;

/// <summary>One source per action. HTML fragments are the original editable source, never rendered HTML.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record IncidentReportDefinition(string SourceKind, string Subject, string PrimaryHtml,
    string StaffHtml, int SchemaVersion = 1);

public sealed record IncidentReportField(string Path, string Name, string Group, string DataType,
    string? Unit, bool StaffOnly, string? Sample, IReadOnlyList<string> Formats);

public sealed record IncidentReportRendering(string Subject, string PrimaryHtml, string PrimaryText,
    string StaffHtml, string StaffText, IReadOnlyList<string> Diagnostics);

/// <summary>Optional evidence captured with the alert. Never query mutable history at render time.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record IncidentReportEvidence(DateTimeOffset? RaisedAtUtc = null, string? Severity = null,
    IReadOnlyList<IncidentReportReading>? Readings = null, DateTimeOffset? FirstFailureAtUtc = null,
    DateTimeOffset? LastSuccessAtUtc = null, string? Expected = null, int? Priority = null);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record IncidentReportReading(DateTimeOffset ObservedAtUtc, string Outcome,
    int? HttpStatus = null, double? Milliseconds = null);
