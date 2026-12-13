using NetRatel.Shared.Contracts;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Net.NetworkInformation;

namespace NetRatel.API.Services.ClusterOperations;

/// <summary>Process counters only. No route, account or pool identifiers are collected.</summary>
internal sealed class RuntimeSignals : IDisposable
{
    private readonly MeterListener _meters = new();
    private readonly Process _process = Process.GetCurrentProcess();
    private readonly Lock _sync = new();
    private readonly double[] _latency = new double[2048];
    private int _requests, _errors;
    private long _views, _forwards, _credits;
    private int? _used, _maximum, _waiting;
    private (long Rx, long Tx, long Errors)? _network;
    private TimeSpan _cpu;
    private long _last;

    public RuntimeSignals()
    {
        _meters.InstrumentPublished = (instrument, listener) =>
        {
            if (instrument.Meter.Name == "Npgsql" && instrument.Name is "db.client.connection.count" or
                "db.client.connection.max" or "db.client.connection.npgsql.pending_requests" ||
                instrument.Meter.Name == "NetRatel" && instrument.Name is "netratel.remote_support.v3.active_views" or
                "netratel.remote_support.v3.active_replica_forwards" or "netratel.remote_support.v3.render_credits")
                listener.EnableMeasurementEvents(instrument);
        };
        _meters.SetMeasurementEventCallback<int>((i, v, tags, _) => Measure(i.Name, v, tags));
        _meters.SetMeasurementEventCallback<long>((i, v, tags, _) => Measure(i.Name, v, tags));
        _meters.Start();
    }

    private void Measure(string name, long value, ReadOnlySpan<KeyValuePair<string, object?>> tags)
    {
        switch (name)
        {
            case "netratel.remote_support.v3.active_views": Interlocked.Add(ref _views, value); break;
            case "netratel.remote_support.v3.active_replica_forwards": Interlocked.Add(ref _forwards, value); break;
            case "netratel.remote_support.v3.render_credits": Interlocked.Add(ref _credits, value); break;
            case "db.client.connection.count":
                foreach (var tag in tags)
                    if (tag.Key == "db.client.connection.state" && tag.Value as string == "used")
                        _used = (_used ?? 0) + (int)value;
                break;
            case "db.client.connection.max": _maximum = (_maximum ?? 0) + (int)value; break;
            case "db.client.connection.npgsql.pending_requests": _waiting = (_waiting ?? 0) + (int)value; break;
        }
    }

    internal void Record(double milliseconds, bool error)
    {
        lock (_sync)
        {
            _latency[_requests++ % _latency.Length] = milliseconds;
            if (error) _errors++;
        }
    }

    internal ReplicaSample Sample(ReplicaSample template)
    {
        _used = _maximum = _waiting = null;
        _meters.RecordObservableInstruments();
        _process.Refresh();
        var now = Stopwatch.GetTimestamp();
        var seconds = Stopwatch.GetElapsedTime(_last, now).TotalSeconds;
        var cpu = _process.TotalProcessorTime;
        var network = Network();
        var count = Environment.ProcessorCount;
        double? latency = null, error = null;
        lock (_sync)
        {
            if (_requests > 0)
            {
                var length = Math.Min(_requests, _latency.Length);
                Array.Sort(_latency, 0, length);
                latency = _latency[(int)Math.Ceiling(length * .95) - 1];
                error = 100d * _errors / _requests;
                _requests = _errors = 0;
            }
        }
        long? Rate(long? delta) => delta is >= 0 && _last != 0 ? (long)(delta.Value / seconds) : null;
        var sample = template with
        {
            Cpu = _last == 0 ? null : Math.Clamp(100 * (cpu - _cpu).TotalSeconds / (seconds * count), 0, 100),
            Processors = count, WorkingSet = _process.WorkingSet64, MemoryLimit = MemoryLimit(),
            Heap = GC.GetTotalMemory(false), PendingThreads = ThreadPool.PendingWorkItemCount,
            NetworkRx = Rate(network?.Rx - _network?.Rx), NetworkTx = Rate(network?.Tx - _network?.Tx),
            NetworkErrors = network?.Errors, ApiP95 = latency, ErrorPercent = error,
            RemoteViews = _views, Forwards = _forwards, Credits = _credits,
            PoolUsed = _used, PoolMax = _maximum, PoolWaiting = _waiting
        };
        _network = network;
        _cpu = cpu;
        _last = now;
        return sample;
    }

    private static long? MemoryLimit()
    {
        if (!OperatingSystem.IsLinux()) return null;
        try { return long.TryParse(File.ReadAllText("/sys/fs/cgroup/memory.max"), out var limit) ? limit : null; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
    }

    private static (long Rx, long Tx, long Errors)? Network()
    {
        try
        {
            var interfaces = NetworkInterface.GetAllNetworkInterfaces()
                .Where(i => i.NetworkInterfaceType != NetworkInterfaceType.Loopback && i.OperationalStatus == OperationalStatus.Up)
                .Select(i => i.GetIPStatistics()).ToArray();
            return interfaces.Length == 0 ? null : (interfaces.Sum(i => i.BytesReceived), interfaces.Sum(i => i.BytesSent),
                interfaces.Sum(i => i.IncomingPacketsWithErrors + i.OutgoingPacketsWithErrors));
        }
        catch (Exception e) when (e is NetworkInformationException or NotSupportedException or IOException) { return null; }
    }

    public void Dispose()
    {
        _meters.Dispose();
        _process.Dispose();
    }
}
