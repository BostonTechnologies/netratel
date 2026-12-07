using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using NetRatel.Infrastructure.Persistence;
using NetRatel.Shared.Contracts.RatelDesk;

namespace NetRatel.Infrastructure.RatelDesk;

/// <summary>Runs bounded verification on each replica. PostgreSQL gives each connector a single current worker.</summary>
public sealed class RatelDeskReadinessReconciliationWorker(IServiceScopeFactory scopes, TimeProvider time,
    ILogger<RatelDeskReadinessReconciliationWorker> log) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(15), time);
        do
        {
            try
            {
                for (var index = 0; index < 4; index++)
                {
                    await using var claimScope = scopes.CreateAsyncScope();
                    var claim = await claimScope.ServiceProvider.GetRequiredService<RatelDeskConnectorStore>()
                        .ClaimReadinessCheckAsync(stoppingToken).ConfigureAwait(false);
                    if (claim is null) break;
                    await using var work = scopes.CreateAsyncScope();
                    var receiver = work.ServiceProvider.GetRequiredService<RatelDeskConnectorReceiver>();
                    var store = work.ServiceProvider.GetRequiredService<RatelDeskConnectorStore>();
                    var result = await receiver.ReconcileAsync(claim, (observation, ct) =>
                        store.CompleteReadinessCheckAsync(claim, observation,
                            new(RatelDeskConnectionTestStatus.MappingValidated, "receiver-ready", true), ct), stoppingToken).ConfigureAwait(false);
                    if (!result.AutomaticDeliveryAvailable)
                        await store.CompleteReadinessCheckAsync(claim, null, result, stoppingToken).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { return; }
            catch (Exception error) { log.LogWarning("Connector readiness reconciliation was interrupted ({ExceptionType}).", error.GetType().Name); }
        }
        while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false));
    }
}
