using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using NetRatel.Infrastructure.Persistence;

namespace NetRatel.API.Services.Jobs;

public sealed class JobScheduleWorker(IServiceScopeFactory scopes, TimeProvider timeProvider,
    IOptions<JobScheduleSettings> settings, ILogger<JobScheduleWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var options = settings.Value;
        var poll = TimeSpan.FromSeconds(options.PollIntervalSeconds);
        var maintenanceAt = timeProvider.GetUtcNow();
        var consecutiveErrors = 0;
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await using var scope = scopes.CreateAsyncScope();
                if (!scope.ServiceProvider.GetRequiredService<OrchestratorDbContext>().Database.IsNpgsql())
                    return;

                var store = scope.ServiceProvider.GetRequiredService<JobScheduleStore>();
                var claims = await store.ClaimAsync(stoppingToken);
                await Parallel.ForEachAsync(claims, new ParallelOptions
                {
                    MaxDegreeOfParallelism = options.Parallelism, CancellationToken = stoppingToken
                }, DispatchAsync);

                if (timeProvider.GetUtcNow() >= maintenanceAt)
                {
                    await store.PruneAsync(stoppingToken);
                    await scope.ServiceProvider.GetRequiredService<McpRecurringOAuthAuthority>().ClearExpiredClaimsAsync(stoppingToken);
                    maintenanceAt = timeProvider.GetUtcNow().AddMinutes(5);
                }
                JobScheduleTelemetry.RecordHealthy(await store.ReadBacklogAsync(stoppingToken));
                consecutiveErrors = 0;
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception error)
            {
                consecutiveErrors = Math.Min(consecutiveErrors + 1, 5);
                JobScheduleTelemetry.RecordError();
                logger.LogWarning("Recurring schedule worker iteration failed with {FailureType}.", error.GetType().Name);
            }

            try { await Task.Delay(poll * Math.Max(1, consecutiveErrors), timeProvider, stoppingToken); }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
        }
    }

    private async ValueTask DispatchAsync(JobScheduleClaim claim, CancellationToken ct)
    {
        try
        {
            await using var scope = scopes.CreateAsyncScope();
            await scope.ServiceProvider.GetRequiredService<JobScheduleDispatcher>().DispatchAsync(claim, ct);
        }
        catch (Exception error) when (!ct.IsCancellationRequested)
        {
            JobScheduleTelemetry.RecordError();
            logger.LogWarning("Recurring schedule delivery failed with {FailureType}. A durable claim can be recovered.",
                error.GetType().Name);
        }
    }
}
