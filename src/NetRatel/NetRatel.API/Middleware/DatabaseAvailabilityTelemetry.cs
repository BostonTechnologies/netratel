using System.Diagnostics;
using System.Diagnostics.Metrics;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using NetRatel.Infrastructure.Persistence;
using Npgsql;

namespace NetRatel.API.Middleware;

public sealed class DatabaseAvailabilityTelemetry(ILogger<ExceptionNotificationMiddleware> logger, TimeProvider clock)
{
    private static readonly Meter Meter = new("NetRatel.DatabaseAvailability");
    private static readonly Counter<long> Failures = Meter.CreateCounter<long>("netratel.db.request.failures");
    private static readonly TimeSpan ReportInterval = TimeSpan.FromSeconds(30);
    private readonly Incident?[] _incidents = new Incident[Enum.GetValues<DatabaseRequestFailure>().Length];
    private readonly object _gate = new();

    public static string Code(DatabaseRequestFailure failure) => failure switch
    {
        DatabaseRequestFailure.ServerConnectionsExhausted => "database_server_connections_exhausted",
        DatabaseRequestFailure.PoolCheckoutExhausted => "database_pool_checkout_exhausted",
        _ => "database_unavailable"
    };

    public void Record(DatabaseRequestFailure failure, string correlation, string trace)
    {
        var code = Code(failure);
        Failures.Add(1, new TagList { { "failure", code } });
        var now = clock.GetUtcNow();
        Incident? report = null;
        lock (_gate)
        {
            var incident = _incidents[(int)failure] ??= new(now, correlation, trace);
            incident.Last = now;
            incident.Count++;
            if (incident.Count == 1 || now - incident.LastReport >= ReportInterval)
            {
                incident.LastReport = now;
                report = incident with { };
            }
        }
        if (report is not null) Report(code, report, "observed");
    }

    internal void RecordSuccessfulProbe()
    {
        List<(DatabaseRequestFailure Failure, Incident Incident)>? recovered = null;
        lock (_gate)
        {
            for (var index = 0; index < _incidents.Length; index++)
            {
                if (_incidents[index] is not { } incident) continue;
                (recovered ??= []).Add(((DatabaseRequestFailure)index, incident));
                _incidents[index] = null;
            }
        }
        if (recovered is null) return;
        foreach (var (failure, incident) in recovered) Report(Code(failure), incident, "probe_succeeded");
    }

    private void Report(string code, Incident incident, string observation) => logger.LogWarning(
        "Database availability {Observation} {FailureCode} first={FirstUtc} last={LastUtc} count={Count} corr={CorrelationId} trace={TraceId}",
        observation, code, incident.First, incident.Last, incident.Count, incident.Correlation, incident.Trace);

    private sealed record Incident(DateTimeOffset First, string Correlation, string Trace)
    {
        public DateTimeOffset Last { get; set; }
        public DateTimeOffset LastReport { get; set; }
        public long Count { get; set; }
    }
}

public sealed class DatabaseReadinessCheck(NpgsqlDataSource dataSource, DatabaseAvailabilityTelemetry telemetry) : IHealthCheck
{
    public async Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default)
    {
        try
        {
            await using var command = dataSource.CreateCommand("SELECT 1");
            await command.ExecuteScalarAsync(cancellationToken);
            telemetry.RecordSuccessfulProbe();
            return HealthCheckResult.Healthy();
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return HealthCheckResult.Unhealthy("The application database probe reached its deadline.");
        }
        catch (NpgsqlException)
        {
            return HealthCheckResult.Unhealthy("The application database probe did not complete.");
        }
    }
}
