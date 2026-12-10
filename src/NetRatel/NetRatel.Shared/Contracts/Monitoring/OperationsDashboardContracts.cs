using System.Collections.Immutable;
using NetRatel.Shared.Contracts.Jobs;
using NetRatel.Shared.Contracts.Flows;

namespace NetRatel.Shared.Contracts.Monitoring;

/// <summary>Tenant totals and a bounded page use the same persisted monitoring snapshot.</summary>
public sealed record OperationsDashboardDto(int TenantId, long OnlineClients, long OfflineClients,
    long FiringClients, long ActiveOccurrences, long PendingSeries, long UnknownSeries,
    long SuppressedOccurrences, long AlertingClients, ImmutableArray<OperationsAlertClientDto> Clients,
    int Page, int PageSize, DateTimeOffset GeneratedAtUtc)
{
    public bool CanReadClients { get; init; } = true;
    public bool CanReadAlerts { get; init; } = true;
    public bool CanReadJobs { get; init; }
    public IReadOnlyList<OperationsSensorAlertDto> SensorAlerts { get; init; } = [];
    public IncidentDeliveryCountsDto? FailedIncidentDeliveries { get; init; }
    public MonitoringIncidentRouteHealthDto? IncidentRouteHealth { get; init; }
}

public sealed record OperationsSensorAlertDto(Guid OccurrenceId, string Name, MonitoringSeverity Severity);

public sealed record OperationsAlertClientDto(Guid AgentId, MonitoringClientIdentityDto Identity,
    MonitoringSeverity HighestSeverity, long ActiveOccurrences, long AcknowledgedOccurrences,
    long FiringOccurrences, long UnknownOccurrences, long SuppressedOccurrences);

public sealed record OperationsRecentJobDto(long RunId, long JobId, string JobName,
    MonitoringClientIdentityDto? ClientIdentity, JobRunStatusDto Status, DateTimeOffset StartedAtUtc);
