using System.Net;
using System.Reflection;
using System.Collections.Immutable;
using System.Net.Http.Headers;
using System.Globalization;
using System.Text.Json;
using NuGet.Versioning;

namespace NetRatel.API.Services;

public sealed record GitHubClientAsset(long Id, string Name, string RuntimeId, long SizeBytes, string? Sha256Digest);
public sealed record GitHubReleaseEvidenceAsset(long Id, string Name, long SizeBytes, string? Sha256Digest);

public sealed record GitHubClientRelease(
    long Id,
    string Tag,
    string Version,
    string Name,
    DateTimeOffset PublishedAtUtc,
    bool IsPrerelease,
    string DetailsUrl,
    IReadOnlyList<GitHubClientAsset> ClientAssets,
    long TotalClientBytes,
    string PublicationState)
{
    public GitHubReleaseEvidenceAsset? PublicationAsset { get; init; }
    public GitHubReleaseEvidenceAsset? ChecksumsAsset { get; init; }
}

public sealed record GitHubClientReleasePage(
    IReadOnlyList<GitHubClientRelease> Items,
    int Page,
    bool HasMore,
    bool ScanLimitReached,
    DateTimeOffset RefreshedAtUtc,
    string? Warning);

public sealed record GitHubReleaseDiscoverySlice(
    IReadOnlyList<GitHubClientRelease> Items,
    ImmutableDictionary<string, GitHubClientRelease> DiscoveredVersions,
    Guid? DiscoveryId,
    bool HasMore,
    bool Complete,
    bool Restart,
    DateTimeOffset CheckedAtUtc,
    string? Warning)
{
    public int SourceSlotCount { get; init; }
    public GitHubClientRelease? MatchingRelease { get; init; }
}

public interface IGitHubClientReleaseCatalog
{
    Task<GitHubClientReleasePage> ListAsync(string channel, int page, bool refresh, CancellationToken cancellationToken);
    Task<GitHubClientRelease?> FindAsync(long releaseId, CancellationToken cancellationToken);
    Task<string> ResolveTagCommitAsync(string tag, CancellationToken cancellationToken);
    Task<GitHubReleaseDiscoverySlice> DiscoverAsync(int offset, int count, Guid? discoveryId, bool refresh, CancellationToken cancellationToken) =>
        Task.FromResult(new GitHubReleaseDiscoverySlice([], ImmutableDictionary<string, GitHubClientRelease>.Empty,
            null, false, false, false, default, "GitHub discovery is unavailable."));
}

/// <summary>
/// A bounded cache of the fixed official release source. Asset bytes and the
/// publication record are verified by the import path before an item is eligible
/// for deployment; catalogue metadata alone never authorizes publication.
/// </summary>
public sealed class GitHubClientReleaseCatalog(
    HttpClient http,
    IConfiguration configuration,
    TimeProvider clock,
    ILogger<GitHubClientReleaseCatalog> logger) : IGitHubClientReleaseCatalog
{
    private const string Repository = "BostonTechnologies/netratel";
    private const int UpstreamPageSize = 30;
    private const int DisplayPageSize = 20;
    private const int MaxUpstreamPages = 20;
    private static readonly TimeSpan CacheLifetime = TimeSpan.FromMinutes(10);
    private static readonly HashSet<string> SupportedRuntimes = new(StringComparer.Ordinal)
    {
        "win-x64", "win-arm64", "linux-x64", "linux-musl-x64", "osx-x64", "osx-arm64"
    };

    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Dictionary<int, CachedPage> _pages = new();
    private DateTimeOffset _retryAfterUtc;
    private string? _warning;
    private int _consecutiveFailures;
    private Discovery _discovery = new();
    private GitHubClientRelease? _matchingRelease;

    // Workspace offsets count GitHub source rows. Incompatible and duplicate versions
    // consume a slot, so neither sparse filters nor malformed metadata widen a read.
    // The legacy 20-row filtered catalogue and its consumers keep their own contract.
    public async Task<GitHubReleaseDiscoverySlice> DiscoverAsync(int offset, int count, Guid? discoveryId, bool refresh,
        CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(offset);
        if (count is < 0 or > 100) throw new ArgumentOutOfRangeException(nameof(count));
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (refresh || (offset == 0 && discoveryId is null && _discovery.LastPage is { } last &&
                            clock.GetUtcNow() - last.FetchedAtUtc >= CacheLifetime))
                _discovery = new Discovery();
            var discovery = _discovery;
            if ((!refresh && discoveryId is { } id && id != discovery.Id) ||
                (!discovery.Complete && offset > discovery.Slots.Count))
                return DiscoverySlice(discovery, 0, 0, restart: true);

            var end = (long)offset + count;
            if (!discovery.Complete && end > discovery.Slots.Count)
            {
                var pages = new List<CachedPage>();
                var nextSourcePage = discovery.NextPage;
                var needed = end - discovery.Slots.Count;
                while (needed > 0)
                {
                    var cached = await GetUpstreamPageAsync(nextSourcePage, refresh || nextSourcePage > 1, cancellationToken).ConfigureAwait(false);
                    if (cached is null || (_warning is not null && nextSourcePage > 1)) break;
                    pages.Add(cached);
                    nextSourcePage++;
                    needed -= UpstreamPageSize;
                    if (!cached.HasNext) break;
                }

                // A publication or deletion ahead of our boundary can shift REST
                // pages. Check the last known page after fetching the extension.
                // Previously served slices stay coherent until the operator restarts.
                if (pages.Count > 0 && discovery.LastPage is { } previous)
                {
                    var boundary = await GetUpstreamPageAsync(discovery.NextPage - 1, true, cancellationToken).ConfigureAwait(false);
                    if (boundary is null || _warning is not null)
                        return DiscoverySlice(discovery, offset, count);
                    if (!boundary.SourceIds.SequenceEqual(previous.SourceIds) || !boundary.HasNext)
                    {
                        _discovery = new Discovery();
                        return DiscoverySlice(_discovery, 0, 0, restart: true);
                    }
                }

                foreach (var page in pages) discovery.Append(page);
            }

            return DiscoverySlice(discovery, offset, count);
        }
        finally
        {
            _gate.Release();
        }
    }

    private GitHubReleaseDiscoverySlice DiscoverySlice(Discovery discovery, int offset, int count, bool restart = false)
    {
        var end = (long)offset + count;
        return new(discovery.Slots.Skip(offset).Take(count).OfType<GitHubClientRelease>().ToArray(),
            discovery.Versions, discovery.Id, !restart && (end < discovery.Slots.Count ||
                discovery.Slots.Count >= end && !discovery.Complete && _warning is null),
            discovery.Complete && _warning is null, restart, discovery.LastPage?.FetchedAtUtc ?? default,
            restart ? "GitHub release discovery changed. Showing the first page of the new discovery order." : _warning)
        { SourceSlotCount = discovery.Slots.Count, MatchingRelease = _warning is null ? null : _matchingRelease };
    }

    public async Task<GitHubClientReleasePage> ListAsync(string channel, int page, bool refresh, CancellationToken cancellationToken)
    {
        if (page is < 0 or > 29)
            throw new ArgumentOutOfRangeException(nameof(page));
        if (channel is not ("all" or "stable" or "prerelease"))
            throw new ArgumentException("Channel must be all, stable, or prerelease.", nameof(channel));

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var desiredCount = checked((page + 1) * DisplayPageSize + 1);
            var filtered = new List<GitHubClientRelease>();
            var upstreamHasNext = true;
            var scannedPages = 0;
            string? requestWarning = null;
            for (var upstreamPage = 1; upstreamPage <= MaxUpstreamPages && upstreamHasNext && filtered.Count < desiredCount; upstreamPage++)
            {
                var cached = await GetUpstreamPageAsync(upstreamPage, refresh, cancellationToken).ConfigureAwait(false);
                requestWarning ??= _warning;
                if (cached is null)
                    break;
                scannedPages++;
                filtered.AddRange(cached.Releases.Where(item => channel == "all" ||
                    item.IsPrerelease == (channel == "prerelease")));
                upstreamHasNext = cached.HasNext;
            }

            var first = page * DisplayPageSize;
            var items = filtered.Skip(first).Take(DisplayPageSize).ToArray();
            var limitReached = scannedPages == MaxUpstreamPages && upstreamHasNext && filtered.Count < desiredCount;
            var hasMore = filtered.Count > first + items.Length ||
                          upstreamHasNext && scannedPages > 0 && !limitReached;
            var refreshedAt = _pages.Count == 0 ? DateTimeOffset.MinValue : _pages.Values.Min(x => x.FetchedAtUtc);
            return new GitHubClientReleasePage(items, page, hasMore, limitReached, refreshedAt,
                requestWarning ?? _warning ?? (limitReached ? "The scan limit was reached; older matching releases may exist." : null));
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<GitHubClientRelease?> FindAsync(long releaseId, CancellationToken cancellationToken)
    {
        if (releaseId <= 0) return null;
        // Identity lookup must not infer deletion from a filtered/partial catalogue page,
        // cache miss, or failed discovery request.
        using var request = CreateRequest($"repos/{Repository}/releases/{releaseId}");
        using var response = await http.SendAsync(request, cancellationToken).ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.NotFound) return null;
        response.EnsureSuccessStatusCode();
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using var document = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken).ConfigureAwait(false);
        return ParseRelease(document.RootElement)
            ?? throw new InvalidDataException("The selected release is not a published compatible release.");
    }

    private HttpRequestMessage CreateRequest(string path)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, path);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
        request.Headers.Add("X-GitHub-Api-Version", "2022-11-28");
        request.Headers.UserAgent.ParseAdd("NetRatel-ClientReleaseImporter");
        var token = configuration["GitHubReleases:ReadOnlyToken"];
        if (!string.IsNullOrWhiteSpace(token)) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return request;
    }

    public async Task<string> ResolveTagCommitAsync(string tag, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(tag) || tag.Length > 128 ||
            !char.IsLetterOrDigit(tag[0]) ||
            !tag.All(c => char.IsLetterOrDigit(c) || c is '.' or '_' or '-'))
            throw new ArgumentException("The GitHub release tag is invalid.", nameof(tag));
        using var request = new HttpRequestMessage(HttpMethod.Get,
            $"repos/{Repository}/commits/{Uri.EscapeDataString(tag)}");
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
        request.Headers.Add("X-GitHub-Api-Version", "2022-11-28");
        request.Headers.UserAgent.ParseAdd("NetRatel-ClientReleaseImporter");
        var token = configuration["GitHubReleases:ReadOnlyToken"];
        if (!string.IsNullOrWhiteSpace(token))
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        using var response = await http.SendAsync(request, cancellationToken).ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.NotFound)
            throw new GitHubReleaseMissingException("The selected GitHub release tag is confirmed missing.");
        response.EnsureSuccessStatusCode();
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using var document = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken).ConfigureAwait(false);
        var commit = document.RootElement.GetProperty("sha").GetString();
        if (commit is null || commit.Length != 40 || !commit.All(Uri.IsHexDigit))
            throw new InvalidDataException("The GitHub tag did not resolve to a full commit SHA.");
        return commit;
    }

    private async Task<CachedPage?> GetUpstreamPageAsync(int page, bool refresh, CancellationToken cancellationToken)
    {
        var now = clock.GetUtcNow();
        _pages.TryGetValue(page, out var prior);
        if (!refresh && prior is not null && now - prior.FetchedAtUtc < CacheLifetime)
            return prior;
        if (now < _retryAfterUtc)
        {
            _warning ??= "GitHub requests are temporarily deferred; cached releases remain available.";
            return prior;
        }

        using var request = new HttpRequestMessage(HttpMethod.Get,
            $"repos/{Repository}/releases?per_page={UpstreamPageSize}&page={page}");
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
        request.Headers.Add("X-GitHub-Api-Version", "2022-11-28");
        request.Headers.UserAgent.ParseAdd("NetRatel-ClientReleaseCatalog");
        var token = configuration["GitHubReleases:ReadOnlyToken"];
        if (!string.IsNullOrWhiteSpace(token))
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        if (prior?.ETag is not null)
            request.Headers.IfNoneMatch.Add(prior.ETag);

        try
        {
            // Bound the body read too. ResponseHeadersRead stops HttpClient's timer at the headers.
            using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            budget.CancelAfter(TimeSpan.FromSeconds(page == 1 ? 9 : 15));
            if (page == 1) _matchingRelease = null;
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, budget.Token).ConfigureAwait(false);
            if (response.StatusCode == HttpStatusCode.NotModified && prior is not null)
            {
                _consecutiveFailures = 0;
                _warning = null;
                return _pages[page] = prior with { FetchedAtUtc = now };
            }
            if (DeferRateLimitedRequests(response, now)) return prior;
            if (response.StatusCode != HttpStatusCode.OK)
            {
                BackOff(now);
                _warning = response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden
                    ? "GitHub authentication or access failed; cached releases remain available."
                    : "GitHub release metadata is temporarily unavailable; cached releases remain available.";
                logger.LogWarning("GitHub release catalogue returned {StatusCode}", (int)response.StatusCode);
                return prior;
            }
            await using var stream = await response.Content.ReadAsStreamAsync(budget.Token).ConfigureAwait(false);
            using var document = await JsonDocument.ParseAsync(stream, new JsonDocumentOptions { MaxDepth = 32 }, budget.Token).ConfigureAwait(false);
            if (document.RootElement.ValueKind != JsonValueKind.Array)
                throw new JsonException("GitHub release list must be an array.");
            var slots = document.RootElement.EnumerateArray().Select(TryParseRelease).ToArray();
            var sourceIds = document.RootElement.EnumerateArray().Select(ReadSourceId).ToArray();
            var hasNext = response.Headers.TryGetValues("Link", out var links) &&
                          links.Any(x => x.Contains("rel=\"next\"", StringComparison.Ordinal));
            _consecutiveFailures = 0;
            _warning = null;
            return _pages[page] = new CachedPage(slots, sourceIds, hasNext, response.Headers.ETag, now);
        }
        catch (Exception exception) when (exception is HttpRequestException or OperationCanceledException or IOException or JsonException)
        {
            cancellationToken.ThrowIfCancellationRequested();
            logger.LogWarning(exception, "GitHub release catalogue refresh failed");
            var timeout = exception is OperationCanceledException;
            _warning = timeout
                ? "GitHub release metadata is temporarily unavailable. The request timed out. Check API connectivity to api.github.com. Cached releases remain available."
                : "GitHub release metadata is temporarily unavailable. Cached releases remain available.";
            BackOff(clock.GetUtcNow());
            if (page == 1 && timeout && prior is null)
            {
                _matchingRelease = await ReadMatchingReleaseAsync(cancellationToken).ConfigureAwait(false);
                if (_matchingRelease is not null)
                    _warning = "The GitHub release list timed out. Showing the release matching this server and locally retained releases.";
            }
            return prior;
        }
    }

    // Only the interactive workspace may use a single tag as a fallback. Never infer a complete
    // catalogue or make an automation, retention or deletion decision from this partial response.
    private async Task<GitHubClientRelease?> ReadMatchingReleaseAsync(CancellationToken cancellationToken)
    {
        var version = typeof(GitHubClientReleaseCatalog).Assembly
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+')[0];
        if (!NuGetVersion.TryParse(version, out var parsed) || parsed.ToNormalizedString() != version) return null;
        var tag = $"v{version}";
        using var request = CreateRequest($"repos/{Repository}/releases/tags/{Uri.EscapeDataString(tag)}");
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        budget.CancelAfter(TimeSpan.FromSeconds(6));
        try
        {
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, budget.Token).ConfigureAwait(false);
            if (DeferRateLimitedRequests(response, clock.GetUtcNow()) || response.StatusCode != HttpStatusCode.OK) return null;
            await using var stream = await response.Content.ReadAsStreamAsync(budget.Token).ConfigureAwait(false);
            using var document = await JsonDocument.ParseAsync(stream, new JsonDocumentOptions { MaxDepth = 32 }, budget.Token).ConfigureAwait(false);
            var release = TryParseRelease(document.RootElement);
            return release is { Id: > 0, PublicationState: "verification required" } && release.Tag == tag ? release : null;
        }
        catch (Exception error) when (error is HttpRequestException or OperationCanceledException or IOException or JsonException)
        {
            cancellationToken.ThrowIfCancellationRequested();
            logger.LogWarning(error, "GitHub release lookup for the installed server version failed");
            return null;
        }
    }

    private bool DeferRateLimitedRequests(HttpResponseMessage response, DateTimeOffset now)
    {
        if (response.StatusCode != HttpStatusCode.TooManyRequests &&
            !(response.StatusCode == HttpStatusCode.Forbidden && (response.Headers.RetryAfter is not null ||
                response.Headers.TryGetValues("X-RateLimit-Remaining", out var remaining) && remaining.FirstOrDefault() == "0")))
            return false;

        var delay = response.Headers.RetryAfter?.Delta ??
            (response.Headers.RetryAfter?.Date - now) ?? TimeSpan.FromMinutes(1);
        var seconds = delay.TotalSeconds;
        if (response.Headers.TryGetValues("X-RateLimit-Reset", out var values) &&
            long.TryParse(values.FirstOrDefault(), NumberStyles.None, CultureInfo.InvariantCulture, out var resetEpoch) &&
            resetEpoch > now.ToUnixTimeSeconds())
            seconds = Math.Max(seconds, resetEpoch - now.ToUnixTimeSeconds());
        var resume = now.AddSeconds(Math.Clamp(seconds + Random.Shared.NextDouble() * 5, 5, 3600));
        if (resume > _retryAfterUtc) _retryAfterUtc = resume;
        _warning = "GitHub requests are rate limited; cached releases remain available.";
        return true;
    }

    private void BackOff(DateTimeOffset now)
    {
        _consecutiveFailures = Math.Min(_consecutiveFailures + 1, 5);
        var seconds = Math.Min(15 * (1 << _consecutiveFailures), 300) + Random.Shared.NextDouble() * 5;
        _retryAfterUtc = now.AddSeconds(seconds);
    }

    private static GitHubClientRelease? TryParseRelease(JsonElement release)
    {
        try
        {
            return ParseRelease(release);
        }
        catch (Exception exception) when (exception is KeyNotFoundException or InvalidOperationException or FormatException)
        {
            return null;
        }
    }

    private static GitHubClientRelease? ParseRelease(JsonElement release)
    {
        if (release.ValueKind != JsonValueKind.Object ||
            release.GetProperty("draft").GetBoolean() ||
            !release.TryGetProperty("published_at", out var published) || published.ValueKind == JsonValueKind.Null)
            return null;
        var id = release.GetProperty("id").GetInt64();
        var tag = release.GetProperty("tag_name").GetString() ?? string.Empty;
        var textVersion = tag.StartsWith('v') ? tag[1..] : tag;
        if (!NuGetVersion.TryParse(textVersion, out var version) ||
            !string.Equals(version.ToNormalizedString(), textVersion, StringComparison.OrdinalIgnoreCase))
            return null;
        var isPrerelease = release.GetProperty("prerelease").GetBoolean();
        var consistent = isPrerelease == version.IsPrerelease;
        var assets = new List<GitHubClientAsset>();
        foreach (var asset in release.GetProperty("assets").EnumerateArray())
        {
            if (!string.Equals(asset.GetProperty("state").GetString(), "uploaded", StringComparison.Ordinal)) continue;
            var name = asset.GetProperty("name").GetString() ?? string.Empty;
            foreach (var runtime in SupportedRuntimes)
            {
                var stem = $"netratel-client-{version.ToNormalizedString()}-{runtime}";
                if (name is not null && (name == stem + ".zip" || name == stem + ".tar.gz"))
                {
                    assets.Add(new GitHubClientAsset(asset.GetProperty("id").GetInt64(), name, runtime,
                        asset.GetProperty("size").GetInt64(), asset.TryGetProperty("digest", out var digest) ? digest.GetString() : null));
                    break;
                }
            }
        }
        var publicationAsset = ReadEvidenceAsset(release, "publication.json");
        var checksumsAsset = ReadEvidenceAsset(release, "SHA256SUMS");
        var state = !consistent ? "incompatible prerelease metadata" :
            publicationAsset is null || checksumsAsset is null || assets.Count == 0 ? "incomplete publication evidence" :
            assets.Select(x => x.RuntimeId).Distinct(StringComparer.Ordinal).Count() != assets.Count ? "duplicate runtime assets" :
            "verification required";
        return new GitHubClientRelease(id, tag, version.ToNormalizedString(),
            release.GetProperty("name").GetString() ?? tag,
            published.GetDateTimeOffset(), isPrerelease,
            $"https://github.com/{Repository}/releases/tag/{Uri.EscapeDataString(tag)}",
            assets, assets.Sum(x => x.SizeBytes), state)
        {
            PublicationAsset = publicationAsset,
            ChecksumsAsset = checksumsAsset
        };
    }

    private static GitHubReleaseEvidenceAsset? ReadEvidenceAsset(JsonElement release, string name)
    {
        var matches = release.GetProperty("assets").EnumerateArray()
            .Where(asset => asset.GetProperty("name").GetString() == name &&
                asset.GetProperty("state").GetString() == "uploaded")
            .ToArray();
        if (matches.Length != 1) return null;
        var value = matches[0];
        return new GitHubReleaseEvidenceAsset(value.GetProperty("id").GetInt64(), name,
            value.GetProperty("size").GetInt64(),
            value.TryGetProperty("digest", out var digest) ? digest.GetString() : null);
    }

    private static long ReadSourceId(JsonElement item) => item.ValueKind == JsonValueKind.Object &&
        item.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.Number && id.TryGetInt64(out var value) ? value : 0;

    private sealed record CachedPage(GitHubClientRelease?[] Slots, long[] SourceIds, bool HasNext,
        EntityTagHeaderValue? ETag, DateTimeOffset FetchedAtUtc)
    {
        public IEnumerable<GitHubClientRelease> Releases => Slots.OfType<GitHubClientRelease>();
    }

    private sealed class Discovery
    {
        public Guid Id { get; } = Guid.NewGuid();
        public List<GitHubClientRelease?> Slots { get; } = [];
        public ImmutableDictionary<string, GitHubClientRelease> Versions { get; private set; } =
            ImmutableDictionary.Create<string, GitHubClientRelease>(StringComparer.Ordinal);
        public CachedPage? LastPage { get; private set; }
        public int NextPage { get; private set; } = 1;
        public bool Complete { get; private set; }

        public void Append(CachedPage page)
        {
            foreach (var release in page.Slots)
            {
                var unique = release is not null && !Versions.ContainsKey(release.Version);
                Slots.Add(unique ? release : null);
                if (release is not null && unique) Versions = Versions.Add(release.Version, release);
            }

            // Page arithmetic uses the transport's 30 raw slots, even if GitHub
            // yields a short page with a continuation link.
            if (page.HasNext && page.Slots.Length < UpstreamPageSize)
                Slots.AddRange(new GitHubClientRelease?[UpstreamPageSize - page.Slots.Length]);
            LastPage = page;
            NextPage++;
            Complete = !page.HasNext;
        }
    }
}

public sealed class GitHubReleaseMissingException(string message) : IOException(message);
