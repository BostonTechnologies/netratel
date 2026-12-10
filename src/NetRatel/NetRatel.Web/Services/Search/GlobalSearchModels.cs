using NetRatel.Shared.Contracts.Access;

namespace NetRatel.Web.Services.Search;

public sealed record GlobalSearchGroup(
    string Key,
    string Title,
    string Icon,
    string Href,
    IReadOnlyList<GlobalSearchResult> Results,
    string? ContinueHref = null,
    int? TotalCount = null,
    bool IsLoading = false,
    bool TimedOut = false)
{
    public bool Suppressed { get; init; }
}

public sealed record GlobalSearchResult(
    string Section,
    string Title,
    string? Subtitle,
    string? Meta,
    string Href,
    string Icon);

public interface IGlobalSearchService
{
    Task<WorkspaceReadCapabilities?> GetCapabilitiesAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult<WorkspaceReadCapabilities?>(null);
    Task<IReadOnlyList<GlobalSearchGroup>> SearchAsync(string? query, CancellationToken cancellationToken = default);
    IAsyncEnumerable<GlobalSearchGroup> SearchIncrementalAsync(string? query, CancellationToken cancellationToken = default);
}
