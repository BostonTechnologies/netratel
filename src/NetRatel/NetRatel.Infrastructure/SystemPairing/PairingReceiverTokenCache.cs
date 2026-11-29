using Microsoft.Extensions.Caching.Memory;

namespace NetRatel.Infrastructure.SystemPairing;

/// <summary>Short-lived receiver tokens for an exact live pairing revision and scope.</summary>
public sealed class PairingReceiverTokenCache(TimeProvider clock) : IDisposable
{
    private readonly MemoryCache _cache = new(new MemoryCacheOptions { SizeLimit = 256 });
    private readonly object _gate = new();

    internal async Task<string> GetAsync(PairingBusinessProfile profile, string scope, PairingTransport transport, CancellationToken ct)
    {
        var key = (profile.MappingId, profile.Revision, profile.PairRevision, profile.AuthorityHash, profile.Peer.ApiOrigin,
            profile.Peer.InstallationId, profile.Credential.ClientId, scope);
        Slot slot;
        lock (_gate)
        {
            slot = _cache.GetOrCreate(key, entry =>
            {
                entry.Size = 1;
                entry.AbsoluteExpirationRelativeToNow = TimeSpan.FromMinutes(2);
                return new Slot();
            })!;
        }

        await slot.Gate.WaitAsync(ct);
        try
        {
            var now = clock.GetUtcNow();
            if (slot.Token is { } token && slot.ReuseUntilUtc > now)
                return token;
            var fresh = await transport.IssueTokenAsync(profile.Peer, profile.Credential, scope, ct);
            // Start the age at issuance request and leave time for the next protected operation.
            slot.ReuseUntilUtc = now.AddSeconds(Math.Clamp(fresh.LifetimeSeconds, 0, 70) - 10);
            slot.Token = slot.ReuseUntilUtc > clock.GetUtcNow() ? fresh.Value : null;
            return fresh.Value;
        }
        finally { slot.Gate.Release(); }
    }

    public void Dispose() => _cache.Dispose();

    private sealed class Slot
    {
        public SemaphoreSlim Gate { get; } = new(1, 1);
        public string? Token { get; set; }
        public DateTimeOffset ReuseUntilUtc { get; set; }
    }
}
