using System.Diagnostics;
using System.Diagnostics.Metrics;
using NetRatel.Infrastructure.Persistence;

namespace NetRatel.API.Services;

public sealed class SoftwareInventoryPollingOptions
{
    public int MinimumSeconds { get; set; } = 60;
    public int MaximumSeconds { get; set; } = 300;

    public bool IsValid() => MinimumSeconds >= 60 && MaximumSeconds >= MinimumSeconds && MaximumSeconds <= 300;
}

/// <summary>Fail-fast inventory concurrency. Entries live only for tenants with admitted requests.</summary>
public sealed class SoftwareInventoryAdmission
{
    private static readonly Meter Meter = new("NetRatel.SoftwareInventory");
    private static readonly Counter<long> Requests = Meter.CreateCounter<long>("netratel.inventory.requests");
    private static readonly UpDownCounter<long> Active = Meter.CreateUpDownCounter<long>("netratel.inventory.active");
    private static readonly Histogram<double> Duration = Meter.CreateHistogram<double>("netratel.inventory.duration", "s");
    private static readonly Histogram<double> LockDuration = Meter.CreateHistogram<double>("netratel.inventory.lock.duration", "s");
    private readonly object _gate = new();
    private readonly Dictionary<int, int> _tenants = new();
    private readonly int _maximum;
    private readonly int _perTenant;
    private int _active;

    public SoftwareInventoryAdmission(NetRatelDatabaseConfiguration? database = null, IConfiguration? configuration = null)
    {
        var poolSize = database?.MaxPoolSize ?? 20;
        _maximum = configuration?.GetValue<int?>("SoftwareInventory:MaximumConcurrency") ?? Math.Max(1, poolSize / 3);
        _perTenant = configuration?.GetValue<int?>("SoftwareInventory:MaximumConcurrencyPerTenant") ?? Math.Max(1, _maximum / 2);
        if (_maximum < 1 || _maximum > Math.Max(1, poolSize - 1) || _perTenant < 1 || _perTenant > _maximum)
            throw new InvalidOperationException("Software inventory concurrency must fit within the database pool and per-tenant capacity must fit within the inventory limit.");
    }

    public IDisposable? TryEnter(int tenant, string operation)
    {
        string outcome;
        lock (_gate)
        {
            var tenantCount = _tenants.GetValueOrDefault(tenant);
            if (tenantCount >= _perTenant) outcome = "tenant_limit";
            else if (_active == _maximum) outcome = "instance_limit";
            else
            {
                _tenants[tenant] = tenantCount + 1;
                _active++;
                outcome = "admitted";
            }
        }
        Requests.Add(1, new TagList { { "operation", operation }, { "outcome", outcome } });
        if (outcome != "admitted") return null;
        Active.Add(1, new TagList { { "operation", operation } });
        return new Permit(this, tenant, operation, Stopwatch.GetTimestamp());
    }

    public static IResult RetryLater(HttpContext http)
    {
        http.Response.Headers.RetryAfter = "3";
        return Results.Problem(statusCode: StatusCodes.Status429TooManyRequests, title: "Software inventory is busy.",
            extensions: new Dictionary<string, object?> { ["code"] = "inventory_admission_limited" });
    }

    internal static void RecordLockDuration(long started) => LockDuration.Record(Stopwatch.GetElapsedTime(started).TotalSeconds);

    private void Release(int tenant, string operation, long start)
    {
        lock (_gate)
        {
            if (_tenants[tenant] == 1) _tenants.Remove(tenant);
            else _tenants[tenant]--;
            _active--;
        }
        Active.Add(-1, new TagList { { "operation", operation } });
        Duration.Record(Stopwatch.GetElapsedTime(start).TotalSeconds, new TagList { { "operation", operation } });
    }

    private sealed class Permit(SoftwareInventoryAdmission owner, int tenant, string operation, long start) : IDisposable
    {
        private SoftwareInventoryAdmission? _owner = owner;
        public void Dispose() => Interlocked.Exchange(ref _owner, null)?.Release(tenant, operation, start);
    }
}
