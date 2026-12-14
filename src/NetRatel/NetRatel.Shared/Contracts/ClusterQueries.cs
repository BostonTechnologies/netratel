namespace NetRatel.Shared.Contracts;

public interface IClusterQuery
{
    bool IsValid();

    static bool ValidId(string? id) => id is { Length: 14 } && id.StartsWith("api-", StringComparison.Ordinal) &&
        id.AsSpan(4).IndexOfAnyExcept("0123456789abcdef") < 0;
}

public sealed record ClusterNodeQuery(string NodeId) : IClusterQuery
{
    public bool IsValid() => IClusterQuery.ValidId(NodeId);
}

public record ClusterPage(string? NodeId = null, int Skip = 0, int Limit = 8) : IClusterQuery
{
    public virtual bool IsValid() => (NodeId is null || IClusterQuery.ValidId(NodeId)) &&
        Skip is >= 0 and <= 12000 && Limit is >= 1 and <= 8;
}

public sealed record ClusterEventQuery(string? NodeId = null, int Skip = 0, int Limit = 8,
    DateTimeOffset? FromUtc = null, DateTimeOffset? ToExclusiveUtc = null, bool? Attention = null)
    : ClusterPage(NodeId, Skip, Limit)
{
    public override bool IsValid() => base.IsValid() && !(FromUtc >= ToExclusiveUtc);
}

public sealed record ClusterMetricQuery(string[] Metrics, DateTimeOffset FromUtc, DateTimeOffset ToExclusiveUtc,
    string? NodeId = null, int Skip = 0, int Limit = 8, int BucketSeconds = 1)
    : ClusterPage(NodeId, Skip, Limit)
{
    public static IReadOnlyList<string> Names { get; } =
        ["cpu", "memory", "latency", "databaseMs", "agents", "databaseBytes", "networkRx"];

    public override bool IsValid() => base.IsValid() && Metrics is { Length: >= 1 and <= 7 } &&
        Metrics.Distinct().Count() == Metrics.Length && Metrics.All(Names.Contains) &&
        FromUtc < ToExclusiveUtc && ToExclusiveUtc - FromUtc <= TimeSpan.FromDays(1) &&
        BucketSeconds is >= 1 and <= 86400;
}

public sealed record ClusterWindowQuery(string Observer, string Incarnation, int AfterSequence, int Seconds = 10) : IClusterQuery
{
    public bool IsValid() => IClusterQuery.ValidId(Observer) && Guid.TryParseExact(Incarnation, "N", out _) && AfterSequence >= 0 && Seconds is >= 1 and <= 10;
}
