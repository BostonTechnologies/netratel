using NetRatel.Infrastructure.Services;

namespace NetRatel.API.Services.Jobs;

public sealed class JobRetentionWorker(IServiceScopeFactory scopes, TimeProvider clock, ILogger<JobRetentionWorker> logger)
    : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var after = 0;
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(30), clock);
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15), clock);
            using var budget = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken, deadline.Token);
            try
            {
                await using var discovery = scopes.CreateAsyncScope();
                var tenants = await discovery.ServiceProvider.GetRequiredService<JobRetentionStore>().NextTenantsAsync(after, budget.Token);
                foreach (var tenant in tenants)
                {
                    budget.Token.ThrowIfCancellationRequested();
                    after = tenant;
                    await MaintainTenantAsync(tenant, budget.Token, stoppingToken);
                }
                if (tenants.Length == 0) after = 0;
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { return; }
            catch (Exception error) { logger.LogWarning(error, "Job retention pass was interrupted."); }
        }
    }

    private async Task MaintainTenantAsync(int tenant, CancellationToken ct, CancellationToken stoppingToken)
    {
        try
        {
            await using var scope = scopes.CreateAsyncScope();
            var counts = await scope.ServiceProvider.GetRequiredService<JobRetentionStore>().MaintainAsync(tenant, ct);
            if (counts is { } batch && batch.OutputLogs + batch.OutputPayloads + batch.Observations + batch.RunDetails > 0)
                logger.LogInformation("Job retention for tenant {TenantId} deleted {Logs} output lines and {Observations} observations, and expired {Payloads} output payloads and {Runs} run detail records.",
                    tenant, batch.OutputLogs, batch.Observations, batch.OutputPayloads, batch.RunDetails);
        }
        catch (Exception error) when (!stoppingToken.IsCancellationRequested)
        {
            logger.LogWarning(error, "Job retention batch failed for tenant {TenantId}.", tenant);
            await using var recovery = scopes.CreateAsyncScope();
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(3), clock);
            using var recoveryToken = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token, stoppingToken);
            await recovery.ServiceProvider.GetRequiredService<JobRetentionStore>().RecordFailureAsync(tenant, recoveryToken.Token);
        }
    }
}
