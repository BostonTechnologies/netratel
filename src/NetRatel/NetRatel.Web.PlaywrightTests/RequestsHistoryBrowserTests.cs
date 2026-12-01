using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Playwright;
using NetRatel.Shared.Contracts.Requests;
using NetRatel.Web.Services.Requests;

namespace NetRatel.Web.PlaywrightTests;

[Collection(PlaywrightCollection.Name)]
[Trait("category", "manual-integration")]
public sealed class RequestsHistoryBrowserTests(ClientsManagementBrowserFixture browserFixture) : IClassFixture<ClientsManagementBrowserFixture>
{
    [Fact]
    public async Task Synthetic_history_renders_twenty_rows_and_loads_the_next_page()
    {
        await using var fixture = await ClientsManagementFixtureHost.StartAsync(services =>
        {
            services.AddSingleton<ClientDirectoryFixtureHttpClientFactory>();
            services.AddSingleton<IHttpClientFactory, RequestsFixture>();
            services.AddScoped<RequestApiService>();
            services.AddScoped<IRequestStreamService, RequestStreamService>();
        });
        await using var context = await browserFixture.Browser.NewContextAsync(new()
        { ViewportSize = new() { Width = 1366, Height = 768 } });
        var page = await context.NewPageAsync();
        var rows = page.Locator(".request-row");
        var pagination = page.GetByRole(AriaRole.Navigation, new() { Name = "Request pages" });

        var clock = Stopwatch.StartNew();
        await page.GotoAsync(fixture.BaseAddress + "/requests?tenantId=17", new() { WaitUntil = WaitUntilState.DOMContentLoaded });
        await Assertions.Expect(rows).ToHaveCountAsync(20);
        await Assertions.Expect(pagination.GetByRole(AriaRole.Status)).ToHaveTextAsync("1–20 of 622");
        var initialMilliseconds = clock.ElapsedMilliseconds;
        await Assertions.Expect(rows.First).ToContainTextAsync("#622 - Synthetic job");

        var evidence = Environment.GetEnvironmentVariable("NETRATEL_PLAYWRIGHT_ARTIFACT_ROOT") ?? "TestResults/playwright";
        Directory.CreateDirectory(evidence);
        await page.ScreenshotAsync(new() { Path = Path.Combine(evidence, "requests-first-page.png") });
        clock.Restart();
        await pagination.GetByRole(AriaRole.Button, new() { Name = "Next" }).ClickAsync();
        await Assertions.Expect(pagination.GetByRole(AriaRole.Status)).ToHaveTextAsync("21–40 of 622");
        await Assertions.Expect(rows).ToHaveCountAsync(20);
        var nextMilliseconds = clock.ElapsedMilliseconds;
        await Assertions.Expect(rows.First).ToContainTextAsync("#602 - Synthetic job");
        await File.WriteAllTextAsync(Path.Combine(evidence, "requests-page-readiness.json"), JsonSerializer.Serialize(new
        {
            backend = "synthetic in-process HTTP adapter",
            total = 622,
            firstPageRows = 20,
            initialMilliseconds,
            nextMilliseconds
        }));
    }

    private sealed class RequestsFixture(ClientDirectoryFixtureHttpClientFactory other) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => name == "OrchestratorApi"
            ? new HttpClient(new HistoryHandler()) { BaseAddress = new("https://requests-fixture.example.test") }
            : other.CreateClient(name);
    }

    private sealed class HistoryHandler : HttpMessageHandler
    {
        private const int Total = 622;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var uri = request.RequestUri!;
            if (uri.AbsolutePath == "/api/v1/requests/stream")
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                { Content = new StringContent(": fixture\n\n", System.Text.Encoding.UTF8, "text/event-stream") });

            Assert.Equal("/api/v1/requests/history", uri.AbsolutePath);
            var query = QueryHelpers.ParseQuery(uri.Query);
            Assert.Equal("17", query["tenantId"].ToString());
            var page = int.Parse(query["page"].ToString(), CultureInfo.InvariantCulture);
            var size = int.Parse(query["pageSize"].ToString(), CultureInfo.InvariantCulture);
            Assert.Equal(20, size);
            var remaining = Total - (page - 1) * size;
            var rows = Enumerable.Range(0, Math.Min(size, remaining)).Select(offset => new RequestHistoryRow(
                remaining - offset, "synthetic-source", "fixture-node.example.test", "42", null, "Success", DateTimeOffset.UnixEpoch,
                17, null, 42, "Synthetic job", "Synthetic request completed.")).ToArray();
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            { Content = JsonContent.Create(new RequestHistoryPage(rows, page, size, Total, new(Total, 0, Total, 0))) });
        }
    }
}
