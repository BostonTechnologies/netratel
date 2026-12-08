using NetRatel.Shared;

namespace NetRatel.Web.Services.Jobs;

public sealed class JobsWorkspaceState
{
    public int? TenantId { get; set; }
    public string? Search { get; set; }
    public ClientEnvironment? Environment { get; set; }
    public string? FolderKey { get; set; }
    public HashSet<string> Expanded { get; } = new(StringComparer.Ordinal);
    public HashSet<string> SeenTenantRoots { get; } = new(StringComparer.Ordinal);
}
