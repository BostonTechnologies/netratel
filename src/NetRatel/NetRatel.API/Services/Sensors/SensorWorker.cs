using System.Threading.Channels;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using NetRatel.Infrastructure.Persistence;
using NetRatel.Shared.Contracts.Sensors;

namespace NetRatel.API.Services.Sensors;

public sealed class SensorTestQueue
{
    private readonly Channel<SensorTestRequest> _requests = Channel.CreateBounded<SensorTestRequest>(8);
    internal IAsyncEnumerable<SensorTestRequest> ReadAllAsync(CancellationToken ct) => _requests.Reader.ReadAllAsync(ct);

    public async Task<SensorProbeResult> EnqueueAsync(int tenantId, SensorSettings settings, SensorAuthority authority, CancellationToken ct)
    {
        var completion = new TaskCompletionSource<SensorProbeResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!_requests.Writer.TryWrite(new(tenantId, settings, authority, completion, ct)))
            throw new SensorStoreException(SensorStoreFailure.Capacity, "sensor_test_capacity_exceeded");
        return await completion.Task.WaitAsync(ct).ConfigureAwait(false);
    }
}

internal sealed record SensorTestRequest(int TenantId, SensorSettings Settings, SensorAuthority Authority,
    TaskCompletionSource<SensorProbeResult> Completion, CancellationToken CancellationToken);

public sealed class SensorWorker(IServiceScopeFactory scopes, TimeProvider timeProvider, SensorTestQueue tests,
    IOptionsMonitor<SensorRuntimeOptions> options, ILogger<SensorWorker> logger) : BackgroundService
{
    private readonly Channel<SensorPollLease> _leases = Channel.CreateBounded<SensorPollLease>(32);
    private int _serverWork;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var server = Parallel.ForEachAsync(_leases.Reader.ReadAllAsync(stoppingToken), new ParallelOptions
        {
            CancellationToken = stoppingToken, MaxDegreeOfParallelism = 32
        }, RunAsync);
        var test = Parallel.ForEachAsync(tests.ReadAllAsync(stoppingToken), new ParallelOptions
        {
            CancellationToken = stoppingToken, MaxDegreeOfParallelism = 2
        }, TestAsync);

        try { await ScheduleAsync(stoppingToken).ConfigureAwait(false); }
        finally
        {
            _leases.Writer.TryComplete();
            try { await Task.WhenAll(server, test).ConfigureAwait(false); }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                logger.LogDebug("Sensor background work stopped.");
            }
        }
    }

    private async Task ScheduleAsync(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1), timeProvider);
        var maintenanceAt = DateTimeOffset.MinValue;
        do
        {
            try
            {
                await using var scope = scopes.CreateAsyncScope();
                if (scope.ServiceProvider.GetRequiredService<OrchestratorDbContext>().Database.IsNpgsql())
                {
                    var store = scope.ServiceProvider.GetRequiredService<SensorStore>();
                    var settings = options.CurrentValue;
                    var available = Math.Max(0, settings.ServerParallelism - Volatile.Read(ref _serverWork));
                    var budget = new SensorPollBudget(settings.GlobalParallelism, settings.TenantParallelism,
                        settings.TargetParallelism, available, 16);
                    var leases = await store.AdmitDueAsync(budget, ct).ConfigureAwait(false);
                    foreach (var lease in leases) Enqueue(lease);
                    if (timeProvider.GetUtcNow() >= maintenanceAt)
                    {
                        await store.PruneAsync(settings.TenantRetentionDays, ct).ConfigureAwait(false);
                        maintenanceAt = timeProvider.GetUtcNow().AddSeconds(30);
                    }
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
            catch (Exception error)
            {
                SensorTelemetry.Failed();
                logger.LogWarning("Sensor scheduler iteration failed with {FailureType}.", error.GetType().Name);
            }
        }
        while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false));
    }

    private void Enqueue(SensorPollLease lease)
    {
        Interlocked.Increment(ref _serverWork);
        SensorTelemetry.Active(1);
        SensorTelemetry.Lag((timeProvider.GetUtcNow() - lease.SlotUtc).TotalMilliseconds);
        if (_leases.Writer.TryWrite(lease)) return;
        Interlocked.Decrement(ref _serverWork);
        SensorTelemetry.Active(-1);
        SensorTelemetry.Failed();
    }

    private async ValueTask RunAsync(SensorPollLease lease, CancellationToken ct)
    {
        try
        {
            await using var scope = scopes.CreateAsyncScope();
            await scope.ServiceProvider.GetRequiredService<SensorExecutor>().RunServerAsync(lease, ct).ConfigureAwait(false);
        }
        catch (Exception error) when (!ct.IsCancellationRequested)
        {
            SensorTelemetry.Failed();
            logger.LogWarning("Sensor execution failed with {FailureType}. The incomplete lease will expire.", error.GetType().Name);
        }
        finally
        {
            Interlocked.Decrement(ref _serverWork);
            SensorTelemetry.Active(-1);
        }
    }

    private async ValueTask TestAsync(SensorTestRequest request, CancellationToken ct)
    {
        using var bounded = new CancellationTokenSource(TimeSpan.FromSeconds(request.Settings.TimeoutSeconds + 5), timeProvider);
        using var work = CancellationTokenSource.CreateLinkedTokenSource(ct, request.CancellationToken, bounded.Token);
        try
        {
            await using var scope = scopes.CreateAsyncScope();
            var result = await scope.ServiceProvider.GetRequiredService<SensorExecutor>()
                .TestServerAsync(request.TenantId, request.Settings, request.Authority, work.Token).ConfigureAwait(false);
            request.Completion.TrySetResult(result);
        }
        catch (OperationCanceledException) when (work.IsCancellationRequested)
        {
            request.Completion.TrySetResult(NetRatel.Shared.Sensors.SensorProbeRunner.Unknown(SensorFailure.MissedDeadline));
        }
        catch (Exception error)
        {
            logger.LogWarning("Sensor test could not be completed due to {FailureType}.", error.GetType().Name);
            request.Completion.TrySetResult(NetRatel.Shared.Sensors.SensorProbeRunner.Unknown(SensorFailure.ExecutorUnavailable));
        }
    }
}
