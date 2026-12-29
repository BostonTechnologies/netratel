namespace NetRatel.API.Bootstrap;

/// <summary>Only a previously initialized host waiting for storage registers this worker.</summary>
internal sealed class BootstrapStorageRecovery(BootstrapLifecycleService lifecycle,
    IHostApplicationLifetime lifetime, ILogger<BootstrapStorageRecovery> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // Reuse the startup continuity checks. Never build an operational graph on the restricted host.
        var delay = TimeSpan.FromSeconds(2);
        while (!stoppingToken.IsCancellationRequested)
        {
            var descriptor = await lifecycle.InitializeAsync(stoppingToken).ConfigureAwait(false);
            if (descriptor.State == BootstrapState.Ready)
            {
                logger.LogInformation("Storage continuity verified. Stopping the bootstrap host for supervised restart.");
                lifetime.StopApplication();
                return;
            }
            if (descriptor is not { State: BootstrapState.RecoveryRequired, RecoveryReason: "configured-storage-unavailable" })
                return;
            await Task.Delay(delay, stoppingToken).ConfigureAwait(false);
            delay = TimeSpan.FromSeconds(Math.Min(30, delay.TotalSeconds * 2));
        }
    }
}
