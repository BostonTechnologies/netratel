using System.Data.Common;
using System.Diagnostics.Metrics;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging;

namespace NetRatel.Infrastructure.Persistence;

public sealed class DatabaseCheckoutMetricsInterceptor(ILogger<DatabaseCheckoutMetricsInterceptor> logger) : DbConnectionInterceptor
{
    private static readonly Meter Meter = new("NetRatel.DatabaseAvailability");
    private static readonly Histogram<double> Checkout = Meter.CreateHistogram<double>("netratel.db.checkout.duration", "s");

    public override void ConnectionOpened(DbConnection connection, ConnectionEndEventData eventData) =>
        Record(eventData.Duration, "opened");

    public override Task ConnectionOpenedAsync(DbConnection connection, ConnectionEndEventData eventData, CancellationToken cancellationToken = default)
    {
        Record(eventData.Duration, "opened");
        return Task.CompletedTask;
    }

    public override void ConnectionFailed(DbConnection connection, ConnectionErrorEventData eventData) =>
        RecordFailure(eventData);

    public override Task ConnectionFailedAsync(DbConnection connection, ConnectionErrorEventData eventData, CancellationToken cancellationToken = default)
    {
        RecordFailure(eventData);
        return Task.CompletedTask;
    }

    private void RecordFailure(ConnectionErrorEventData eventData)
    {
        Record(eventData.Duration, "failed");
        if (eventData.Exception is not OperationCanceledException &&
            !DatabaseExceptionClassifier.ClassifyRequestFailure(eventData.Exception).HasValue)
            logger.LogError(eventData.Exception, "The application database connection failed.");
    }

    private static void Record(TimeSpan duration, string outcome) =>
        Checkout.Record(duration.TotalSeconds, new KeyValuePair<string, object?>("outcome", outcome));
}
