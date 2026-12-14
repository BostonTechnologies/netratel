using System.Net;
using System.Reflection;
using AwesomeAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using NetRatel.API.Services;
using Xunit;

namespace NetRatel.Tests.API;

public sealed class GitHubClientReleaseCatalogTests
{
    [Fact]
    public async Task ListsTheGlibcAndMuslArchivesWithTheirExactRuntimeIds()
    {
        using var client = Client(_ => Json("""
            [{"id":1,"tag_name":"v1.2.3","name":"NetRatel 1.2.3","draft":false,"prerelease":false,"published_at":"2026-08-01T00:00:00Z",
              "assets":[
                {"id":11,"name":"netratel-client-1.2.3-linux-x64.tar.gz","state":"uploaded","size":100},
                {"id":12,"name":"netratel-client-1.2.3-linux-musl-x64.tar.gz","state":"uploaded","size":101},
                {"id":13,"name":"netratel-client-1.2.3-linux-musl-x64.spdx.json","state":"uploaded","size":10}
              ]}]
            """));

        var page = await Catalog(client).ListAsync("stable", 0, false, CancellationToken.None);
        var release = Assert.Single(page.Items);
        Assert.Collection(release.ClientAssets,
            glibc => Assert.Equal((11L, "linux-x64"), (glibc.Id, glibc.RuntimeId)),
            musl => Assert.Equal((12L, "linux-musl-x64"), (musl.Id, musl.RuntimeId)));
    }

    [Fact]
    public async Task StableFilterScansOlderPagesAndDoesNotAdvertiseIncompletePackAsReady()
    {
        var requests = new List<Uri>();
        using var client = Client(request =>
        {
            requests.Add(request.RequestUri!);
            var page = request.RequestUri!.Query.Contains("page=1", StringComparison.Ordinal) ? 1 : 2;
            var response = Json(page == 1
                ? $"[{Release(1, "v0.1.0-rc.9", true, true)}]"
                : $"[{Release(2, "v0.1.0", false, false)}]");
            if (page == 1) response.Headers.TryAddWithoutValidation("Link", "<https://api.github.com/repos/BostonTechnologies/netratel/releases?page=2>; rel=\"next\"");
            return response;
        });
        var catalog = Catalog(client);

        var result = await catalog.ListAsync("stable", 0, false, CancellationToken.None);

        result.Items.Should().ContainSingle();
        result.Items[0].Version.Should().Be("0.1.0");
        result.Items[0].PublicationState.Should().Be("incomplete publication evidence");
        result.Items[0].DetailsUrl.Should().Be("https://github.com/BostonTechnologies/netratel/releases/tag/v0.1.0");
        result.HasMore.Should().BeFalse();
        requests.Should().HaveCount(2);
    }

    [Fact]
    public async Task RefreshUsesEtagAndRetainsCachedReleasesOnNotModifiedAndRateLimit()
    {
        var calls = 0;
        using var client = Client(request =>
        {
            calls++;
            if (calls == 1)
            {
                var first = Json($"[{Release(1, "v0.1.0-rc.9", true, true)}]");
                first.Headers.ETag = new System.Net.Http.Headers.EntityTagHeaderValue("\"one\"");
                return first;
            }
            request.Headers.IfNoneMatch.Should().ContainSingle(x => x.Tag == "\"one\"");
            if (calls == 2) return new HttpResponseMessage(HttpStatusCode.NotModified);
            var limited = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
            limited.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(TimeSpan.FromMinutes(2));
            return limited;
        });
        var catalog = Catalog(client);

        (await catalog.ListAsync("all", 0, false, CancellationToken.None)).Items.Should().HaveCount(1);
        (await catalog.ListAsync("all", 0, true, CancellationToken.None)).Items.Should().HaveCount(1);
        var stale = await catalog.ListAsync("all", 0, true, CancellationToken.None);

        stale.Items.Should().HaveCount(1);
        stale.Warning.Should().Contain("rate limited");
        stale.Items[0].PublicationAsset.Should().NotBeNull();
        stale.Items[0].ChecksumsAsset.Should().NotBeNull();
        (await catalog.ListAsync("all", 0, true, CancellationToken.None)).Items.Should().HaveCount(1);
        calls.Should().Be(3);
    }

    [Fact]
    public async Task DraftMalformedAndMismatchedPrereleaseMetadataAreNotEligible()
    {
        using var client = Client(_ => Json($"[{{\"id\":1,\"draft\":true}},{{\"id\":2,\"draft\":false}}," +
                                            Release(3, "v0.1.0-rc.1", false, true) + "]"));
        var catalog = Catalog(client);

        var result = await catalog.ListAsync("all", 0, false, CancellationToken.None);

        result.Items.Should().ContainSingle();
        result.Items[0].PublicationState.Should().Be("incompatible prerelease metadata");
        result.Items[0].ClientAssets.Should().ContainSingle();
    }

    [Fact]
    public async Task TimeoutKeepsCachedResultsAndBacksOffFurtherRequests()
    {
        var calls = 0;
        using var client = Client(_ =>
        {
            calls++;
            if (calls == 1) return Json($"[{Release(1, "v0.1.0-rc.9", true, true)}]");
            throw new TaskCanceledException("transport timeout");
        });
        var catalog = Catalog(client);
        (await catalog.ListAsync("all", 0, false, CancellationToken.None)).Items.Should().HaveCount(1);

        var stale = await catalog.ListAsync("all", 0, true, CancellationToken.None);
        stale.Items.Should().HaveCount(1);
        stale.Warning.Should().Contain("temporarily unavailable");
        (await catalog.ListAsync("all", 0, true, CancellationToken.None)).Items.Should().HaveCount(1);
        calls.Should().Be(2);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Cold_timeout_allows_only_the_matching_tag_without_claiming_a_complete_catalogue(bool matching)
    {
        var tag = "v" + typeof(GitHubClientReleaseCatalog).Assembly
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()!.InformationalVersion.Split('+')[0];
        var calls = 0;
        using var client = Client(request =>
        {
            if (++calls == 1) throw new TaskCanceledException("metadata timeout");
            Assert.Equal($"/repos/BostonTechnologies/netratel/releases/tags/{tag}", request.RequestUri!.AbsolutePath);
            return Json(Release(42, matching ? tag : "v9.8.7", matching && tag.Contains('-'), true));
        });
        var catalog = Catalog(client);
        for (var attempt = 0; attempt < 2; attempt++)
        {
            var slice = await catalog.DiscoverAsync(0, 20, null, true, default);
            Assert.False(slice.Complete);
            Assert.False(slice.HasMore);
            Assert.Empty(slice.Items);
            Assert.Contains("timed out", slice.Warning);
            Assert.Equal(matching ? tag : null, slice.MatchingRelease?.Tag);
        }
        Assert.Empty((await catalog.ListAsync("all", 0, false, default)).Items);
        Assert.Equal(2, calls);
    }

    [Fact]
    public async Task Matching_tag_rate_limit_survives_the_shorter_list_timeout_backoff()
    {
        var clock = new NetRatel.Tests.Client.GatewayPresenceTestClock();
        var calls = 0;
        using var client = Client(_ =>
        {
            if (++calls == 1) throw new TaskCanceledException("metadata timeout");
            var limited = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
            limited.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(TimeSpan.FromMinutes(2));
            return limited;
        });
        var catalog = new GitHubClientReleaseCatalog(client, new ConfigurationBuilder().Build(), clock,
            NullLogger<GitHubClientReleaseCatalog>.Instance);
        Assert.Contains("rate limited", (await catalog.DiscoverAsync(0, 20, null, true, default)).Warning);
        clock.Advance(TimeSpan.FromMinutes(1));
        Assert.Null((await catalog.DiscoverAsync(0, 20, null, true, default)).MatchingRelease);
        Assert.Equal(2, calls);
    }

    [Fact]
    public async Task ResolvesTheTagToAnImmutableCommitInsteadOfUsingTargetCommitish()
    {
        var expected = new string('a', 40);
        using var client = Client(request =>
        {
            request.RequestUri!.AbsolutePath.Should().Be("/repos/BostonTechnologies/netratel/commits/v1.2.3");
            return Json($"{{\"sha\":\"{expected}\",\"target_commitish\":\"main\"}}");
        });
        var catalog = Catalog(client);

        (await catalog.ResolveTagCommitAsync("v1.2.3", CancellationToken.None)).Should().Be(expected);
        await FluentActions.Invoking(() => catalog.ResolveTagCommitAsync("../admin", CancellationToken.None))
            .Should().ThrowAsync<ArgumentException>();
    }

    [Fact]
    public async Task IdentityLookupUsesTheReleaseEndpointAndConfirmsOnly404AsMissing()
    {
        using var missing = Client(request =>
        {
            request.RequestUri!.AbsolutePath.Should().EndWith("/releases/42");
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });
        Assert.Null(await Catalog(missing).FindAsync(42, default));
        using var unavailable = Client(_ => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
        await Assert.ThrowsAsync<HttpRequestException>(() => Catalog(unavailable).FindAsync(42, default));
        using var forbidden = Client(_ => new HttpResponseMessage(HttpStatusCode.Forbidden));
        await Assert.ThrowsAsync<HttpRequestException>(() => Catalog(forbidden).FindAsync(42, default));
    }

    [Fact]
    public async Task Tag404IsConfirmedMissingWhileAuthenticationFailureIsUnknown()
    {
        using var missing = Client(_ => new HttpResponseMessage(HttpStatusCode.NotFound));
        await Assert.ThrowsAsync<GitHubReleaseMissingException>(() => Catalog(missing).ResolveTagCommitAsync("v1.2.3", default));
        using var auth = Client(_ => new HttpResponseMessage(HttpStatusCode.Unauthorized));
        await Assert.ThrowsAsync<HttpRequestException>(() => Catalog(auth).ResolveTagCommitAsync("v1.2.3", default));
        var page = await Catalog(auth).ListAsync("all", 0, true, default);
        Assert.Contains("authentication", page.Warning);
        Assert.Equal(DateTimeOffset.MinValue, page.RefreshedAtUtc);
    }

    internal static GitHubClientReleaseCatalog Catalog(HttpClient client) => new(
        client, new ConfigurationBuilder().Build(), TimeProvider.System,
        NullLogger<GitHubClientReleaseCatalog>.Instance);

    private static HttpClient Client(Func<HttpRequestMessage, HttpResponseMessage> handler) =>
        new(new StubHandler(handler)) { BaseAddress = new Uri("https://api.github.com/") };

    private static HttpResponseMessage Json(string json) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(json, System.Text.Encoding.UTF8, "application/json")
    };

    private static string Release(long id, string tag, bool prerelease, bool complete) => $$"""
        {"id":{{id}},"tag_name":"{{tag}}","name":"{{tag}}","draft":false,"prerelease":{{prerelease.ToString().ToLowerInvariant()}},
         "published_at":"2026-08-01T00:00:00Z","assets":[
           {"id":11,"name":"netratel-client-{{tag.TrimStart('v')}}-linux-x64.tar.gz","state":"uploaded","size":100,"digest":"sha256:abc"}
           {{(complete ? ",{\"id\":12,\"name\":\"publication.json\",\"state\":\"uploaded\",\"size\":1},{\"id\":13,\"name\":\"SHA256SUMS\",\"state\":\"uploaded\",\"size\":1}" : "")}}
         ]}
        """;

    internal sealed class SyntheticCatalogue(int initialCount = 300) : HttpMessageHandler
    {
        private readonly List<int> _releaseIds = Enumerable.Range(1, initialCount).ToList();
        private readonly HashSet<int> _prereleases = [];
        public List<int> Requests { get; } = [];
        public long BytesTransferred { get; private set; }
        public int NotModified { get; private set; }

        public void Publish(int id, bool prerelease = false)
        {
            _releaseIds.Insert(0, id);
            if (prerelease) _prereleases.Add(id);
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            var parameters = Microsoft.AspNetCore.WebUtilities.QueryHelpers.ParseQuery(request.RequestUri!.Query);
            var size = int.Parse(parameters["per_page"].ToString());
            var page = int.Parse(parameters["page"].ToString());
            Requests.Add(page);
            var ids = _releaseIds.Skip((page - 1) * size).Take(size).ToArray();
            var etag = $"\"{ids.FirstOrDefault()}-{ids.LastOrDefault()}\"";
            if (request.Headers.IfNoneMatch.Any(value => value.Tag == etag))
            {
                NotModified++;
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotModified));
            }

            var json = "[" + string.Join(",", ids.Select(id => _prereleases.Contains(id)
                ? Release(id, $"v3.0.{id}-beta.1", true, true)
                : Release(id, $"v3.0.{id}", false, true))) + "]";
            BytesTransferred += System.Text.Encoding.UTF8.GetByteCount(json);
            var response = Json(json);
            response.Headers.ETag = new(etag);
            if (page * size < _releaseIds.Count)
                response.Headers.TryAddWithoutValidation("Link", $"<https://api.github.com/releases?page={page + 1}>; rel=\"next\"");
            return Task.FromResult(response);
        }
    }

    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> callback) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(callback(request));
    }
}
