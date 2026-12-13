using System.Diagnostics;
using Microsoft.EntityFrameworkCore;
using NetRatel.Infrastructure.Persistence;
using Npgsql;

namespace NetRatel.API.Services;

public sealed record InventoryLimits
{
    public int Workers { get; init; } = 2;
    public int RequestSlots { get; init; } = 8;
    public int QueueCapacity { get; init; } = 2048;
    public int TenantCapacity { get; init; } = 512;
    public long QueueBytes { get; init; } = 2L << 30;
    public long TenantBytes { get; init; } = 512L << 20;
    public long ScanBytes { get; init; } = 64L << 20;

    public InventoryLimits Budget(int poolSize)
    {
        Validate();
        // Keep at least one quarter of a configured pool outside inventory.
        // Include the maintenance connection in the inventory budget.
        var budget = Math.Max(2, poolSize - (poolSize + 3) / 4 - 1);
        var workers = Math.Min(Workers, Math.Max(1, budget / 2));
        return this with { Workers = workers, RequestSlots = Math.Min(RequestSlots, budget - workers) };
    }

    public void Validate()
    {
        if (Workers is < 1 or > 8 || RequestSlots is < 1 or > 64 ||
            QueueCapacity is < 1 or > 65536 || TenantCapacity < 1 || TenantCapacity > QueueCapacity ||
            ScanBytes < 1024 || ScanBytes > TenantBytes || TenantBytes > QueueBytes || QueueBytes > 1L << 40)
            throw new InvalidOperationException("Invalid SoftwareInventory limits.");
    }
}

public sealed record PipelineCounters(long Discovery, long Staged, long Finalized, long Retried, long Rejected,
    long DatabaseErrors, int Busy, int Workers, int RequestSlots, double LastWriteMs, int Capacity, long ByteCapacity);

public sealed class InventoryPipeline(InventoryLimits limits) : IDisposable
{
    private readonly SemaphoreSlim _requests = new(limits.RequestSlots);
    private HashSet<(int, Guid)> _pending = [];
    private long _discovery, _staged, _finalized, _retried, _rejected, _errors;
    private int _busy;
    private int _available = limits.RequestSlots;
    private int _admitted;

    // Pressure samples are advisory. The fixed semaphore remains the upper
    // bound and late/missing samples cannot permanently wedge admission.
    internal void Observe(int? serverSlots, int replicas, int? used, int? maximum, int? waiting)
    {
        var slots = limits.RequestSlots;
        if (serverSlots is int total)
            slots = Math.Min(slots, Math.Max(1, total / Math.Max(1, replicas) / 2 - limits.Workers - 1));
        if (waiting > 0 || used >= maximum * .85)
            slots = 1;
        Volatile.Write(ref _available, slots);
    }
    private double _writeMs;
    public InventoryLimits Limits => limits;
    public bool Pending(int tenant, Guid agent) => Volatile.Read(ref _pending).Contains((tenant, agent));
    internal void Replace(HashSet<(int, Guid)> hints) => Volatile.Write(ref _pending, hints);
    internal void Staged() => Interlocked.Increment(ref _staged);
    internal void Failed() => Interlocked.Increment(ref _errors);
    internal void Started(bool retry)
    {
        if (retry) Interlocked.Increment(ref _retried);
        Interlocked.Increment(ref _busy);
    }
    internal void Finished(bool published, long started)
    {
        Interlocked.Decrement(ref _busy);
        if (published) Interlocked.Increment(ref _finalized);
        Volatile.Write(ref _writeMs, Stopwatch.GetElapsedTime(started).TotalMilliseconds);
    }
    public PipelineCounters Read() => new(_discovery, _staged, _finalized, _retried, _rejected, _errors, _busy,
        limits.Workers, Volatile.Read(ref _available), _writeMs, limits.QueueCapacity, limits.QueueBytes);

    public async Task<IResult> AdmitAsync(HttpContext context, bool discovery, Func<Task<IResult>> work)
    {
        if (discovery) Interlocked.Increment(ref _discovery);
        if (!await _requests.WaitAsync(100, context.RequestAborted)) return Overload(429);
        var position = Interlocked.Increment(ref _admitted);
        try
        {
            if (position > Volatile.Read(ref _available)) return Overload(429);
            return await work();
        }
        catch (InventoryBusyException) { return Overload(429); }
        catch (Exception error) when (error.GetBaseException() is TimeoutException or
            PostgresException { SqlState: "53300" or "55P03" or "57014" } || error is NpgsqlException { IsTransient: true })
        {
            Failed();
            return Overload(503);
        }
        finally { Interlocked.Decrement(ref _admitted); _requests.Release(); }

        IResult Overload(int code)
        {
            Interlocked.Increment(ref _rejected);
            context.Response.Headers.RetryAfter = "5";
            return Results.Problem(statusCode: code, title: "inventory_busy");
        }
    }
    public void Dispose() => _requests.Dispose();
}

public sealed class InventoryFinalizer(IServiceScopeFactory scopes, InventoryPipeline pipeline,
    ILogger<InventoryFinalizer> log) : BackgroundService
{
    protected override Task ExecuteAsync(CancellationToken stoppingToken) =>
        Task.WhenAll(Enumerable.Range(0, pipeline.Limits.Workers + 1).Select(i => LoopAsync(i == 0, stoppingToken)));

    private async Task LoopAsync(bool maintenance, CancellationToken ct)
    {
        var lastTenant = 0;
        while (!ct.IsCancellationRequested)
        {
            var wait = maintenance ? 5000 : 2000;
            try
            {
                await using var scope = scopes.CreateAsyncScope();
                var db = scope.ServiceProvider.GetRequiredService<OrchestratorDbContext>();
                if (!db.Database.IsNpgsql()) return;
                var service = scope.ServiceProvider.GetRequiredService<SoftwareInventoryService>();
                if (maintenance)
                {
                    // Shared, bounded cross-replica hints. Heartbeats never open a connection.
                    var pending = await db.Set<SoftwareInventoryScanRecord>().AsNoTracking()
                        .Where(s => s.Status == "Pending").OrderByDescending(s => s.RequestedAtUtc)
                        .Select(s => new { s.TenantId, s.AgentId }).Take(16384).ToListAsync(ct);
                    pipeline.Replace(pending.Select(x => (x.TenantId, x.AgentId)).ToHashSet());
                    await service.ExpireAbandonedAsync(ct);
                }
                else if (await service.ClaimAsync(lastTenant, ct) is { } claim)
                {
                    lastTenant = claim.TenantId;
                    var started = Stopwatch.GetTimestamp();
                    pipeline.Started(claim.Attempts > 1);
                    var published = false;
                    try { published = await service.FinishAsync(claim, ct); }
                    finally { pipeline.Finished(published, started); }
                    wait = 0;
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
            catch (Exception error)
            {
                pipeline.Failed();
                log.LogWarning("Inventory worker paused after {Failure}. Uncommitted claims recover on lease expiry.", error.GetType().Name);
                wait = 10000;
            }
            if (wait > 0) await Task.Delay(wait, ct);
        }
    }
}
