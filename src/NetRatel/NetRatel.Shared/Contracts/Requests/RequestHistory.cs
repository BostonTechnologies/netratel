using System.Text.Json.Serialization;

namespace NetRatel.Shared.Contracts.Requests;

public enum RequestHistoryStatus { All, Live, Succeeded, Failed }

public sealed record RequestHistoryCounts(int Total, int Live, int Succeeded, int Failed);

public sealed record RequestHistoryRow(
    int Id,
    string SourceSystem,
    string TargetClientIdentity,
    string? JobDefinitionId,
    string? ExecutionId,
    string Status,
    DateTimeOffset Updated,
    int? TargetTenantId,
    [property: JsonNumberHandling(JsonNumberHandling.WriteAsString | JsonNumberHandling.AllowReadingFromString)] ulong? JobRunId,
    [property: JsonNumberHandling(JsonNumberHandling.WriteAsString | JsonNumberHandling.AllowReadingFromString)] ulong? JobId,
    string? JobName,
    string? LatestEvent);

public sealed record RequestHistoryPage(
    IReadOnlyList<RequestHistoryRow> Items,
    int Page,
    int PageSize,
    int TotalMatches,
    RequestHistoryCounts Counts);
