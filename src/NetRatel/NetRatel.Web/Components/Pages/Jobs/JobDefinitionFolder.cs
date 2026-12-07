using NetRatel.Shared.Contracts.Jobs;

namespace NetRatel.Web.Components.Pages.Jobs;

public sealed class JobDefinitionFolder(string key, string name, int? tenantId, string? path, bool isTenant = false)
{
    public string Key { get; } = key;
    public string Name { get; } = name;
    public int? TenantId { get; } = tenantId;
    public string? Path { get; } = path;
    public bool IsTenant { get; } = isTenant;
    public int Count { get; private set; }
    public List<JobDefinitionListItem> Jobs { get; } = [];
    public IEnumerable<JobDefinitionFolder> Children => _children.Values.OrderBy(folder => folder.Name, StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, JobDefinitionFolder> _children = new(StringComparer.OrdinalIgnoreCase);

    public static IReadOnlyList<JobDefinitionFolder> Build(JobDefinitionPage page)
    {
        var names = page.Tenants.ToDictionary(tenant => tenant.Id, tenant => tenant.Name);
        var roots = new Dictionary<string, JobDefinitionFolder>();
        foreach (var count in page.Folders.OrderBy(folder => folder.FolderPath, StringComparer.Ordinal))
        {
            var key = count.TenantId?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "unassigned";
            var name = count.TenantId is { } id ? names.GetValueOrDefault(id, $"Tenant {id}") : "Unassigned";
            if (!roots.TryGetValue(key, out var root))
            {
                root = new(key, name, count.TenantId, null, isTenant: true);
                roots.Add(key, root);
            }

            root.Count += count.Count;
            root.Resolve(count.FolderPath, count.Count);
        }

        foreach (var job in page.Items)
        {
            var key = job.TenantId?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "unassigned";
            if (roots.TryGetValue(key, out var root)) root.Resolve(job.FolderPath, 0).Jobs.Add(job);
        }

        return roots.Values.OrderBy(root => root.TenantId is null).ThenBy(root => root.Name, StringComparer.OrdinalIgnoreCase).ToArray();
    }

    private JobDefinitionFolder Resolve(string path, int count)
    {
        var parts = path.Split(['/', '\\'], StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        var index = TenantId.HasValue && parts.Length > 0 && parts[0].Equals(Name, StringComparison.OrdinalIgnoreCase) ? 1 : 0;
        var folder = this;
        for (; index < parts.Length; index++)
        {
            var part = parts[index];
            if (!folder._children.TryGetValue(part, out var child))
            {
                var folderPath = "/" + string.Join("/", parts, 0, index + 1) + "/";
                child = new(folder.Key + "/" + part.ToUpperInvariant(), part, TenantId, folderPath);
                folder._children.Add(part, child);
            }
            child.Count += count;
            folder = child;
        }
        return folder;
    }

    public IEnumerable<JobDefinitionFolder> Descendants() => Children.SelectMany(child => child.Descendants()).Prepend(this);
}
