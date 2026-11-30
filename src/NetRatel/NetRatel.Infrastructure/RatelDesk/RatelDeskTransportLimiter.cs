namespace NetRatel.Infrastructure.RatelDesk;

/// <summary>Fixed memory bounds: eight operations globally, two per tenant, one per connector (stripes may conservatively share a slot).</summary>
public sealed class RatelDeskTransportLimiter
{
    private readonly SemaphoreSlim _global = new(8, 8);
    private readonly SemaphoreSlim[] _tenants = Enumerable.Range(0, 64).Select(_ => new SemaphoreSlim(2, 2)).ToArray();
    private readonly SemaphoreSlim[] _connectors = Enumerable.Range(0, 128).Select(_ => new SemaphoreSlim(1, 1)).ToArray();
    private readonly SemaphoreSlim[] _queueReaders = Enumerable.Range(0, 128).Select(_ => new SemaphoreSlim(1, 1)).ToArray();

    public Task<IDisposable?> TryAcquireAsync(int tenantId, Guid connectorId, CancellationToken cancellationToken) =>
        AcquireAsync(tenantId, ConnectorStripe(tenantId, connectorId), TimeSpan.Zero, cancellationToken);

    public async Task<IDisposable?> TryAcquireQueueReadAsync(int tenantId, Guid connectorId, CancellationToken ct)
    {
        var stripe = ConnectorStripe(tenantId, connectorId);
        var immediate = await AcquireAsync(tenantId, stripe, TimeSpan.Zero, ct).ConfigureAwait(false);
        if (immediate is not null) return immediate;
        // Allow one pending queue reader per stripe, without holding the global or tenant capacity.
        var pending = _queueReaders[stripe];
        if (!await pending.WaitAsync(0, ct).ConfigureAwait(false)) return null;
        try { return await AcquireAsync(tenantId, stripe, TimeSpan.FromSeconds(2), ct).ConfigureAwait(false); }
        finally { pending.Release(); }
    }

    private int ConnectorStripe(int tenantId, Guid connectorId) =>
        (int)((uint)HashCode.Combine(tenantId, connectorId) % (uint)_connectors.Length);

    private async Task<IDisposable?> AcquireAsync(int tenantId, int stripe, TimeSpan connectorWait, CancellationToken ct)
    {
        var tenant = _tenants[(uint)tenantId % (uint)_tenants.Length];
        var slot = _connectors[stripe];
        if (!await slot.WaitAsync(connectorWait, ct).ConfigureAwait(false)) return null;
        var globalAcquired = false;
        var leaseGranted = false;
        try
        {
            globalAcquired = await _global.WaitAsync(0, ct).ConfigureAwait(false);
            leaseGranted = globalAcquired && await tenant.WaitAsync(0, ct).ConfigureAwait(false);
            return leaseGranted ? new Lease(slot, tenant, _global) : null;
        }
        finally
        {
            if (!leaseGranted)
            {
                if (globalAcquired) _global.Release();
                slot.Release();
            }
        }
    }
    private sealed class Lease(SemaphoreSlim slot, SemaphoreSlim tenant, SemaphoreSlim global) : IDisposable
    {
        private int _disposed;
        public void Dispose() { if (Interlocked.Exchange(ref _disposed, 1) == 0) { tenant.Release(); global.Release(); slot.Release(); } }
    }
}
