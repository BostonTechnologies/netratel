using System.Collections.Generic;

namespace NetRatel.Web.Components.ScriptLibrary;

public class ScriptTreeNode
{
    public required string Name { get; init; }
    public required string FullPath { get; init; } // always ends with "/" for folders
    public bool IsFolder { get; init; }
    public int? TenantId { get; init; }
    public bool IsScope { get; init; }
    public string ExpansionKey => ScopeKey(TenantId, FullPath);
    public static string ScopeKey(int? tenantId, string path) => $"{tenantId?.ToString() ?? "shared"}:{path}";
    public ulong? Id { get; init; } // only for files
    public string? Icon { get; init; }
    public bool IsExpanded { get; set; }
    public int ScriptCount { get; set; }
    public List<ScriptTreeNode> Children { get; } = new();
}
