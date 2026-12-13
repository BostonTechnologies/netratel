using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging;

namespace NetRatel.Infrastructure.Persistence;

/// <summary>Prevents provider logs from repeating outages already reported at request boundaries.</summary>
public sealed class DatabaseAvailabilityLoggerFactory(ILoggerFactory hostFactory) : ILoggerFactory
{
    public ILogger CreateLogger(string categoryName) => new DatabaseLogger(hostFactory.CreateLogger(categoryName));
    public void AddProvider(ILoggerProvider provider) => hostFactory.AddProvider(provider);
    public void Dispose() { /* The host owns the underlying logger factory. */ }

    private sealed class DatabaseLogger(ILogger logger) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => logger.BeginScope(state);
        public bool IsEnabled(LogLevel logLevel) => logger.IsEnabled(logLevel);

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            // EF's connection event logs without the exception. The connection interceptor
            // has the exception and reports failures outside the availability categories.
            if (eventId == RelationalEventId.ConnectionError ||
                (exception is not null && DatabaseExceptionClassifier.ClassifyRequestFailure(exception).HasValue))
                return;

            logger.Log(logLevel, eventId, state, exception, formatter);
        }
    }
}
