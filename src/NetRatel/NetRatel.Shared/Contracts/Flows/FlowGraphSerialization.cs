using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace NetRatel.Shared.Contracts.Flows;

/// <summary>
/// Schema one retains its historical Web JSON bytes. Schema two has one canonical graph representation
/// across PostgreSQL JSONB, runtime admission, pure preview and recorded viewer verification.
/// </summary>
public static class FlowGraphSerialization
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    public static string Serialize(FlowGraphDto graph) => graph.SchemaVersion == FlowGraphV2Limits.SchemaVersion
        ? FlowJsonCanonical.Serialize(graph) : JsonSerializer.Serialize(graph, Json);
    public static string Hash(FlowGraphDto graph) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(Serialize(graph))));

    /// <summary>Identifies the authored draft before publication resolves and pins bindings.</summary>
    public static string DraftIdentity(string name, FlowGraphDto graph) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(FlowJsonCanonical.Serialize(new { Name = name.Trim(), Graph = graph }))));

    public static bool SameExecution(FlowGraphDto left, FlowGraphDto right) =>
        FlowJsonCanonical.Equal(ExecutionGraph(left), ExecutionGraph(right));

    private static FlowGraphDto ExecutionGraph(FlowGraphDto graph) => graph with
    {
        Viewport = new(),
        Nodes = graph.Nodes.Select(node => node with
        {
            Position = new(0, 0),
            Actions = node.Actions?.Select(action => action with { Name = null }).ToArray(),
            ExecutionAction = node.ExecutionAction is { } action
                ? action with { PinnedSnapshotReference = null } : null
        }).ToArray(),
        Edges = graph.Edges.Select(edge => edge with { Route = null }).ToArray()
    };
}
