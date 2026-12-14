using NetRatel.Shared.Contracts;

namespace NetRatel.API.Services.ClusterOperations;

internal static class ClusterProjection
{
    private static readonly Dictionary<string, string> Units = new()
    {
        ["cpu"] = "% of process CPU capacity", ["memory"] = "bytes", ["latency"] = "ms (API p95)",
        ["databaseMs"] = "ms", ["agents"] = "leases", ["databaseBytes"] = "bytes (shared)",
        ["networkRx"] = "bytes/s"
    };

    internal static object Read(ClusterSnapshot snapshot, string operation, IClusterQuery? query,
        DateTimeOffset now, int minutes)
    {
        var incarnation = snapshot.Replicas.FirstOrDefault(r => r.Id == snapshot.Observer)?.Incarnation;
        var page = query as ClusterPage ?? new();
        bool Match(string id) => page.NodeId is null || id == page.NodeId;
        var replicas = snapshot.Replicas.Where(r => Match(r.Id)).OrderBy(r => r.Id, StringComparer.Ordinal);
        var db = snapshot.Database;
        var members = snapshot.Members.ToDictionary(m => m.Id);
        bool Healthy(ReplicaSample r) => r.Fresh(now) && r.DatabaseConnected && r.Ready == true &&
            (!snapshot.Clustered || members.GetValueOrDefault(r.Id) is { Status: "Up", Unreachable: false });
        var summary = new
        {
            snapshot.Desired, snapshot.DesiredVersion, observed = snapshot.Replicas.Length,
            fresh = snapshot.Replicas.Count(r => r.Fresh(now)), healthy = snapshot.Replicas.Count(Healthy),
            unreachable = snapshot.Clustered ? snapshot.Members.Count(m => m.Unreachable) : (int?)null,
            versionDrift = snapshot.Replicas.Select(r => r.Version).Distinct().Skip(1).Any() ||
                snapshot.DesiredVersion != null && snapshot.Replicas.Any(r => r.Version != snapshot.DesiredVersion),
            databaseAvailable = db is not null, databaseObservedAt = db?.At,
            databaseStale = db is null ? (bool?)null : now - db.At > TimeSpan.FromSeconds(60)
        };

        object result = operation switch
        {
            "overview" => summary,
            "nodes" => Slice(replicas.Select(r => new
            {
                r.Id, r.Incarnation, r.At, fresh = r.Fresh(now), healthy = Healthy(r), r.Ready, r.Version,
                r.Commit, r.Digest, r.UptimeSeconds, r.DatabaseConnected, r.Cpu, r.Processors,
                workingSetBytes = r.WorkingSet, heapBytes = r.Heap, memoryLimitBytes = r.MemoryLimit,
                r.PendingThreads, networkRxBytesPerSecond = r.NetworkRx, networkTxBytesPerSecond = r.NetworkTx,
                r.NetworkErrors, apiP95Ms = r.ApiP95, r.ErrorPercent
            }), page),
            "node" when query is ClusterNodeQuery node => Detail(snapshot, node.NodeId, now),
            "akka" => new
            {
                available = snapshot.Clustered, leader = snapshot.Members.FirstOrDefault(m => m.Leader)?.Id,
                membership = Slice(snapshot.Members.Where(m => Match(m.Id)).OrderBy(m => m.Id, StringComparer.Ordinal)
                    .Select(m => new { m.Id, m.Status, m.Unreachable, m.Leader, m.Seen,
                        roles = m.Roles.Take(8).Select(role => Bound(role, 32)),
                        rolesTruncated = m.Roles.Length > 8 || m.Roles.Any(role => role.Length > 32),
                        localRegionShards = snapshot.Replicas.FirstOrDefault(r => r.Id == m.Id)?.Shards }), page)
            },
            "database" => new
            {
                shared = db is null ? null : new
                {
                    db.At, db.Version, db.Standby, db.WalLevel, visibleReplicationConnections = db.Replicas,
                    db.LagSeconds, db.SizeBytes, db.Connections, db.MaxConnections, db.Reserved,
                    db.LockWaits, db.LongQueries, db.SchemaCurrent, automaticFailover = "unverified"
                },
                pools = Slice(replicas.Select(r => new { r.Id, r.At, fresh = r.Fresh(now), r.DatabaseConnected,
                    r.DbMs, r.PoolUsed, r.PoolMax, r.PoolWaiting }), page)
            },
            "workloads" => new
            {
                shared = db is null ? null : new { db.At, db.RunningJobs, db.RunningFlows, db.LiveEdges },
                processes = Slice(replicas.Select(r => new { r.Id, r.At, fresh = r.Fresh(now), gatewayLeases = r.Agents,
                    localJobs = r.Jobs, r.Relay, r.RelayErrors, r.RemoteViews, r.Forwards, r.Credits }), page)
            },
            "inventory" => new
            {
                shared = db is null ? null : new { db.At, db.Queued, db.Processing, db.StagedBytes, db.OldestSeconds },
                processes = Slice(replicas.Select(r => new { r.Id, r.At, fresh = r.Fresh(now), r.Inventory }), page),
                units = new { discoveryRate = "per second", stageRate = "per second", finalRate = "per minute" }
            },
            "events" when query is ClusterEventQuery events => new
            {
                newestFirst = true, retentionLimit = 32, atLimit = snapshot.Events.Length == 32,
                transitions = Slice(snapshot.Events.Where(e => Match(e.Id) &&
                    (events.Attention is null || events.Attention == e.Attention) &&
                    !(e.At < events.FromUtc || e.At >= events.ToExclusiveUtc)), page)
            },
            "metrics_query" when query is ClusterMetricQuery metrics => History(snapshot.History ?? [], metrics, minutes),
            "stream_window" when query is ClusterWindowQuery window => new
            {
                changed = snapshot.Sequence != window.AfterSequence || snapshot.Observer != window.Observer || incarnation != window.Incarnation,
                resync = snapshot.Observer != window.Observer || incarnation != window.Incarnation ||
                    snapshot.Sequence < window.AfterSequence || snapshot.Sequence > (long)window.AfterSequence + 1,
                summary, latestEvent = snapshot.Events.FirstOrDefault()
            },
            _ => throw new ArgumentException("Unsupported cluster query.", nameof(operation))
        };
        return new
        {
            operation, cluster = Bound(snapshot.Name, 128), snapshot.Clustered, snapshot.Observer, incarnation,
            snapshot.Sequence, snapshot.At, stale = now - snapshot.At > TimeSpan.FromSeconds(30),
            scope = "instance", historyScope = "observer", nullMeans = "unavailable",
            sourceAtLimit = snapshot.Replicas.Length >= 128 || snapshot.Members.Length >= 128,
            units = Units, result
        };
    }

    private static string Bound(string text, int maximum) => text.Length <= maximum ? text : text[..maximum];

    private static object Detail(ClusterSnapshot snapshot, string nodeId, DateTimeOffset now)
    {
        var sample = snapshot.Replicas.FirstOrDefault(r => r.Id == nodeId);
        return new { available = sample != null, fresh = sample?.Fresh(now), sample,
            units = new { memory = "bytes", network = "bytes/s", apiP95 = "ms", errorPercent = "%" } };
    }

    private static object Slice<T>(IEnumerable<T> source, ClusterPage page)
    {
        var items = source.Skip(page.Skip).Take(page.Limit + 1).ToArray();
        var more = items.Length > page.Limit;
        return new { page.Skip, items = items.Take(page.Limit), truncated = more, nextSkip = more ? page.Skip + page.Limit : (int?)null };
    }

    private static object History(ReplicaPoint[] points, ClusterMetricQuery query, int minutes)
    {
        var samples = points.Where(p => p.At >= query.FromUtc && p.At < query.ToExclusiveUtc &&
            (query.NodeId == null || p.Id == query.NodeId));
        var buckets = samples.GroupBy(p => (p.Id, Index: (p.At.UtcTicks - query.FromUtc.UtcTicks) /
            (TimeSpan.TicksPerSecond * query.BucketSeconds))).OrderBy(g => g.Key.Index).ThenBy(g => g.Key.Id, StringComparer.Ordinal);
        var series = buckets.Skip(query.Skip).Take(query.Limit + 1).Select(group => new
        {
            group.Key.Id, start = query.FromUtc.AddSeconds(group.Key.Index * query.BucketSeconds),
            first = group.Min(p => p.At), last = group.Max(p => p.At), points = group.Count(),
            means = query.Metrics.ToDictionary(metric => metric, metric =>
            {
                var values = group.Select(p => Value(p, metric)).ToArray();
                return new { value = values.Average(), available = values.Count(v => v.HasValue) };
            })
        }).ToArray();
        return new
        {
            minutes, query.BucketSeconds, aggregation = "sample mean by replica, missing buckets omitted",
            sourceBucketSeconds = minutes switch { 15 => 1, 60 => 30, _ => 300 },
            oldestRetained = points.FirstOrDefault()?.At, sourceAtLimit = points.Length == 12000,
            query.Skip, truncated = series.Length > query.Limit,
            nextSkip = series.Length > query.Limit ? query.Skip + query.Limit : (int?)null, items = series.Take(query.Limit)
        };
    }

    private static double? Value(ReplicaPoint p, string metric) => metric switch
    {
        "cpu" => p.Cpu, "memory" => p.Memory, "latency" => p.Latency, "databaseMs" => p.DatabaseMs,
        "agents" => p.Agents, "databaseBytes" => p.DatabaseBytes, "networkRx" => p.NetworkRx,
        _ => throw new ArgumentOutOfRangeException(nameof(metric))
    };
}
