using System.Diagnostics;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using Akka.Actor;
using Akka.Cluster;
using Akka.Cluster.Sharding;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using NetRatel.Akka.Configuration;
using NetRatel.API.Gateway;
using NetRatel.API.Services.Jobs;
using NetRatel.API.Services.RemoteSupport;
using NetRatel.Infrastructure.Persistence;
using NetRatel.Shared.Contracts;

namespace NetRatel.API.Services.ClusterOperations;

internal sealed class ClusterMonitor(IServiceScopeFactory scopes, IServiceProvider services, IConfiguration config,
    InventoryPipeline inventory, HealthCheckService health, RuntimeSignals signals, TimeProvider time,
    ILogger<ClusterMonitor> logger) : BackgroundService
{
    private readonly NetRatelAkkaOptions _options = services.GetService<NetRatelAkkaOptions>() ?? new();
    private readonly string _incarnation = Guid.NewGuid().ToString("N");
    private readonly long _started = Stopwatch.GetTimestamp();
    private readonly Lock _gate = new();
    private readonly Queue<ReplicaPoint> _recent = new();
    private readonly Queue<ReplicaPoint> _minutes = new();
    private readonly Queue<ClusterTransition> _events = new();
    private TaskCompletionSource _changed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Dictionary<int, ReplicaPoint[]> _history = new();
    private ClusterSnapshot? _current;
    private bool _localPulseExchanged;
    private PipelineCounters? _previous;
    private long _sequence;
    private int _streams;
    private DatabaseSample? _database;
    private DateTimeOffset _nextInspection;
    private int? _shards;

    internal bool IsIngressReady()
    {
        lock (_gate)
        {
            return IsIngressReady(_current, time.GetUtcNow(), _localPulseExchanged);
        }
    }

    internal static bool IsIngressReady(ClusterSnapshot? snapshot, DateTimeOffset now, bool localPulseExchanged)
    {
        if (snapshot is null || !localPulseExchanged) return false;
        var local = snapshot.Replicas.FirstOrDefault(replica => replica.Id == snapshot.Observer);
        return local is { Ready: true, DatabaseConnected: true } && local.Fresh(now);
    }

    internal ClusterSnapshot? Read(int minutes, bool history)
    {
        lock (_gate)
        {
            if (_current is null || !history) return _current;
            if (_history.TryGetValue(minutes, out var cached)) return _current with { History = cached };
            var cutoff = _current.At.AddMinutes(-minutes);
            var bucket = minutes switch { 15 => 1, 60 => 30, _ => 300 };
            var data = (minutes == 15 ? _recent : _minutes.Concat(_recent))
                .Where(p => p.At >= cutoff)
                .GroupBy(p => (p.Id, p.At.ToUnixTimeSeconds() / bucket)).Select(g => g.Last())
                .OrderBy(p => p.At).TakeLast(12000).ToArray();
            if (minutes is 15 or 60 or 1440) _history[minutes] = data;
            return _current with { History = data };
        }
    }

    internal async Task<bool> WaitForChangeAsync(ClusterWindowQuery window, CancellationToken ct)
    {
        Task signal;
        lock (_gate)
        {
            if (_current?.Observer != window.Observer || _current.Sequence != window.AfterSequence ||
                window.Incarnation != _incarnation) return true;
            signal = _changed.Task;
        }
        try
        {
            await signal.WaitAsync(TimeSpan.FromSeconds(window.Seconds), time, ct);
            return true;
        }
        catch (TimeoutException) { return false; }
    }

    internal bool TrySubscribe()
    {
        if (Interlocked.Increment(ref _streams) <= 64) return true;
        Unsubscribe();
        return false;
    }

    internal void Unsubscribe() => Interlocked.Decrement(ref _streams);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(8), time);
        do
        {
            try { await CollectAsync(stoppingToken); }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception e)
            {
                lock (_gate) _localPulseExchanged = false;
                logger.LogWarning("Cluster observation unavailable ({Failure})", e.GetType().Name);
            }
        } while (await timer.WaitForNextTickAsync(stoppingToken));
    }

    private static string Identity(string key) => "api-" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key)))[..10].ToLowerInvariant();

    internal static ClusterMember[] Membership(Cluster cluster)
    {
        var state = cluster.State;
        return state.Members.Take(128).Select(m => new ClusterMember(Identity(m.Address.ToString()),
            m.Status.ToString(), state.Unreachable.Contains(m), m.Address.Equals(state.Leader),
            m.Roles.Order().Take(16).ToArray(), state.SeenBy.Contains(m.Address))).ToArray();
    }

    internal async Task CollectAsync(CancellationToken ct)
    {
        var now = time.GetUtcNow();
        var system = services.GetService<ActorSystem>();
        var cluster = _options.Cluster.IsClustered && system != null ? Cluster.Get(system) : null;
        var peers = services.GetService<RemoteSupportV3ReplicaPeers>();
        var relay = services.GetService<RemoteSupportV3ReplicaRelay>();
        var id = Identity(cluster?.SelfAddress.ToString() ?? config["ClusterOperations:ReplicaId"] ??
            peers?.Replica.ToString() ?? Environment.MachineName);
        var members = cluster == null ? [] : Membership(cluster);
        var assembly = typeof(ClusterMonitor).Assembly;
        var version = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+')[0] ?? "Unknown";
        var digest = config["ClusterOperations:ImageDigest"];
        if (digest is not { Length: 71 } || !digest.StartsWith("sha256:", StringComparison.Ordinal) || !digest[7..].All(char.IsAsciiHexDigit)) digest = null;
        var counters = inventory.Read();
        var elapsed = (now - _current?.At)?.TotalSeconds;
        double? Rate(long value, long? prior) => prior.HasValue && elapsed > 0 ? (value - prior.Value) / elapsed : null;
        var work = new InventorySample(Rate(counters.Discovery, _previous?.Discovery), Rate(counters.Staged, _previous?.Staged),
            Rate(counters.Finalized, _previous?.Finalized) * 60, counters.Retried, counters.Rejected, counters.DatabaseErrors,
            counters.Busy, counters.Workers, counters.RequestSlots, counters.LastWriteMs, counters.Capacity, counters.ByteCapacity);
        bool? ready = null;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(6));
        var token = deadline.Token;
        try
        {
            var report = await health.CheckHealthAsync(token).WaitAsync(TimeSpan.FromSeconds(2), ct);
            if (report.Entries.Count > 0) ready = report.Status == HealthStatus.Healthy;
        }
        catch (Exception e) when (e is TimeoutException or OperationCanceledException) { ready = false; }
        if (cluster != null && system != null && now >= _nextInspection)
        {
            _shards = null;
            var sharding = ClusterSharding.Get(system);
            foreach (var region in sharding.ShardTypeNames.Take(1))
            {
                try
                {
                    var stats = await sharding.ShardRegion(region).Ask<ShardRegionStats>(GetShardRegionStats.Instance, TimeSpan.FromSeconds(1), token);
                    if (!stats.Failed.Any()) _shards = stats.Stats.Count;
                }
                catch (Exception e) when (e is TimeoutException or OperationCanceledException or AskTimeoutException)
                { logger.LogDebug("Shard observation unavailable ({Failure})", e.GetType().Name); }
            }
        }

        var local = signals.Sample(new(id, _incarnation, now, version, ReleaseProvenance.Read(assembly).Commit,
            digest, Stopwatch.GetElapsedTime(_started).TotalSeconds, ready, false, null,
            services.GetService<AgentGatewayAuthenticationLeaseRegistry>()?.ActiveLeases,
            services.GetService<JobRunExecutionRegistry>()?.ActiveCount, _shards,
            relay == null ? "Disabled" : now.ToUnixTimeSeconds() - relay.LastSuccess <= 60 ? "Forwarded recently" : "Configured",
            relay?.Failures, 0, 0, 0, null, 0, 0, null, 0, 0, null, null, null, null, null, null, null, null, work));
        ReplicaSample[] replicas;
        var localPulseExchanged = false;
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<OrchestratorDbContext>();
        try
        {
            var start = Stopwatch.GetTimestamp();
            await db.Database.OpenConnectionAsync(token);
            await db.Database.ExecuteSqlRawAsync("SELECT 1", token);
            local = local with { DatabaseConnected = true, DbMs = Stopwatch.GetElapsedTime(start).TotalMilliseconds };
            var deployment = Identity($"{_options.ActorSystemName}:{_options.Cluster.IsClustered}") + "/";
            replicas = await ClusterStore.ExchangeAsync(db, deployment, local, token);
            localPulseExchanged = true;
            if (now >= _nextInspection)
            {
                _nextInspection = now.AddSeconds(40);
                _database = null;
                try { _database = await ClusterStore.InspectAsync(db, now, token); }
                catch (Exception e) when (!ct.IsCancellationRequested)
                { logger.LogWarning("Cluster database diagnostics unavailable ({Failure})", e.GetType().Name); }
            }
        }
        catch (Exception e) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning("Cluster pulse exchange unavailable ({Failure})", e.GetType().Name);
            _database = null;
            replicas = [local, .. (_current?.Replicas ?? []).Where(r => r.Id != id && (now - r.At).TotalMinutes < 10)];
        }
        finally { await db.Database.CloseConnectionAsync(); }

        _previous = counters;
        var desired = config.GetValue<int?>("ClusterOperations:ExpectedReplicas");
        inventory.Observe(_database?.MaxConnections - _database?.Reserved,
            Math.Max(desired ?? 0, Math.Max(members.Length, replicas.Count(r => r.Fresh(now)))),
            local.PoolUsed, local.PoolMax, local.PoolWaiting);
        var target = config["ClusterOperations:DesiredVersion"];
        Publish(new(++_sequence, now, _options.ActorSystemName, _options.Cluster.IsClustered, desired is > 0 ? desired : null,
            target is { Length: > 0 and <= 64 } && target.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-') ? target : null,
            id, members, replicas, _database, []), localPulseExchanged);
    }

    internal void Publish(ClusterSnapshot sample, bool localPulseExchanged = false)
    {
        lock (_gate)
        {
            var now = sample.At;
            void Add(string id, string text, bool attention = false)
            {
                _events.Enqueue(new(now, id, text, attention));
                if (_events.Count > 100) _events.Dequeue();
            }
            foreach (var m in sample.Members)
            {
                var old = _current?.Members.FirstOrDefault(item => item.Id == m.Id);
                if (old?.Status != m.Status || old?.Unreachable != m.Unreachable || old?.Leader != m.Leader)
                    Add(m.Id, m.Unreachable ? "Unreachable" : $"Membership · {m.Status}{(m.Leader ? " · Leader" : "")}", m.Unreachable);
            }
            foreach (var m in _current?.Members ?? [])
                if (!sample.Members.Any(item => item.Id == m.Id)) Add(m.Id, "Left membership", true);
            foreach (var r in sample.Replicas)
            {
                var old = _current?.Replicas.FirstOrDefault(item => item.Id == r.Id);
                if (old?.Fresh(_current!.At) != r.Fresh(now)) Add(r.Id, r.Fresh(now) ? "Observation received" : "Telemetry stale", !r.Fresh(now));
                if (!r.Fresh(now) || old?.At == r.At) continue;
                if (old != null && old.Incarnation != r.Incarnation) Add(r.Id, $"Process changed · {old.Version} → {r.Version}");
                if (old?.DatabaseConnected != r.DatabaseConnected) Add(r.Id, r.DatabaseConnected ? "PostgreSQL connected" : "PostgreSQL unavailable", !r.DatabaseConnected);
                if (old?.Ready != r.Ready) Add(r.Id, r.Ready == true ? "Readiness passed" : "Readiness unavailable", r.Ready != true);
                if (old != null && old.RelayErrors < r.RelayErrors) Add(r.Id, "Relay forwarding error", true);
                var point = new ReplicaPoint(r.Id, r.At, r.Cpu, r.WorkingSet, r.ApiP95, r.DbMs, r.Agents, sample.Database?.SizeBytes, r.NetworkRx);
                _recent.Enqueue(point);
                if (old == null || old.At.ToUnixTimeSeconds() / 60 != r.At.ToUnixTimeSeconds() / 60) _minutes.Enqueue(point);
            }
            while (_recent.Count > 16000 || _recent.TryPeek(out var first) && first.At < now.AddMinutes(-16)) _recent.Dequeue();
            while (_minutes.Count > 100000 || _minutes.TryPeek(out var oldest) && oldest.At < now.AddDays(-1)) _minutes.Dequeue();
            _history.Clear();
            _current = sample with { Events = _events.Reverse().Take(32).ToArray() };
            _localPulseExchanged = localPulseExchanged;
            _changed.TrySetResult();
            _changed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        }
    }
}
