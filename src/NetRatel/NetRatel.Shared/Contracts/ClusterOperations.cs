namespace NetRatel.Shared.Contracts;

public sealed record ClusterSnapshot(long Sequence, DateTimeOffset At, string Name, bool Clustered, int? Desired,
    string? DesiredVersion, string Observer, ClusterMember[] Members, ReplicaSample[] Replicas,
    DatabaseSample? Database, ClusterTransition[] Events, ReplicaPoint[]? History = null);

public sealed record ClusterMember(string Id, string Status, bool Unreachable, bool Leader, string[] Roles, bool Seen);

public sealed record ReplicaSample(string Id, string Incarnation, DateTimeOffset At, string Version, string? Commit,
    string? Digest, double UptimeSeconds, bool? Ready, bool DatabaseConnected, double? DbMs, int? Agents, int? Jobs,
    int? Shards, string? Relay, long? RelayErrors, long RemoteViews, long Forwards, long Credits,
    double? Cpu, int Processors, long WorkingSet, long? MemoryLimit, long Heap, long PendingThreads,
    long? NetworkRx, long? NetworkTx, long? NetworkErrors, double? ApiP95, double? ErrorPercent, int? PoolUsed,
    int? PoolMax, int? PoolWaiting, InventorySample Inventory)
{
    public bool Fresh(DateTimeOffset now) => (now - At).TotalSeconds is >= -10 and <= 30;
}

public sealed record InventorySample(double? DiscoveryRate, double? StageRate, double? FinalRate,
    long Retries, long Rejected, long DatabaseErrors, int Busy, int Workers, int Slots, double LastWriteMs,
    int Capacity, long ByteCapacity);

public sealed record DatabaseSample(DateTimeOffset At, string Version, bool Standby, int Replicas, double? LagSeconds,
    long SizeBytes, int Connections, int MaxConnections, int Reserved, int LockWaits, int LongQueries, bool? SchemaCurrent,
    int Queued, int Processing, long StagedBytes, double? OldestSeconds, int RunningJobs, int RunningFlows, int LiveEdges, string? WalLevel = null);

public sealed record ReplicaPoint(string Id, DateTimeOffset At, double? Cpu, long Memory, double? Latency, double? DatabaseMs,
    int? Agents, long? DatabaseBytes, long? NetworkRx);
public sealed record ClusterTransition(DateTimeOffset At, string Id, string Description, bool Attention);
