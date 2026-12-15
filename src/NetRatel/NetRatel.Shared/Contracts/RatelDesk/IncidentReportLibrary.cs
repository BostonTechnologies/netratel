using AutomationTrace.Contracts;

namespace NetRatel.Shared.Contracts.RatelDesk;

public sealed record IncidentReportSummary(Guid Id, string Name, string SourceKind, long Version,
    int PublishedRevision, IncidentPresentationReference? Published, bool Retired);

public sealed record IncidentReportDocument(IncidentReportSummary Summary, IncidentReportDefinition Definition);

public sealed record SaveIncidentReport(Guid? Id, string Name, long ExpectedVersion, IncidentReportDefinition Definition);
public sealed record IncidentReportChange(long ExpectedVersion);
public sealed record IncidentReportPreview(IncidentReportDefinition Definition, string? Sample = null);

public sealed record IncidentReportRevisionQuery(int Revision);
public sealed record IncidentReportFieldQuery(string SourceKind);
