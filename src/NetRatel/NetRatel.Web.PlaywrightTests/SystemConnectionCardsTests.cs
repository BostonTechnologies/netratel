using Microsoft.Extensions.DependencyInjection;
using Microsoft.Playwright;
using NetRatel.Shared.SystemPairing;
using NetRatel.Web.Services.Pairing;

namespace NetRatel.Web.PlaywrightTests;

[Collection(PlaywrightCollection.Name)]
[Trait("category", "manual-integration")]
public sealed class SystemConnectionCardsTests(ClientsManagementBrowserFixture browser) : IClassFixture<ClientsManagementBrowserFixture>
{
    [Theory]
    [InlineData(1366, 920, "light", 1)]
    [InlineData(1366, 920, "dark", 1)]
    [InlineData(390, 844, "light", 1)]
    [InlineData(390, 844, "dark", 1)]
    [InlineData(1366, 920, "light", 2)]
    public async Task Card_states_and_actions_fit_the_workspace(int width, int height, string theme, int zoom)
    {
        var api = new PairingFixture();
        await using var host = await ClientsManagementFixtureHost.StartAsync(services => services.AddSingleton<IPairingApiClient>(api));
        await using var context = await browser.Browser.NewContextAsync(new()
        { ViewportSize = new() { Width = width, Height = height } });
        await context.AddInitScriptAsync($"localStorage.setItem('netratel.theme.preference', '{theme}');");
        var page = await context.NewPageAsync();
        await page.GotoAsync(host.BaseAddress + "/account/integration-credentials");
        await page.GetByTestId("integration-credentials-client-ready").WaitForAsync(new() { State = WaitForSelectorState.Attached });
        await page.Locator($"html[data-netratel-theme='{theme}']").WaitForAsync();
        if (width == 390)
        {
            var scrim = page.Locator(".mud-drawer-overlay--open .mud-overlay-scrim");
            if (await scrim.IsVisibleAsync()) await scrim.ClickAsync(new() { Position = new() { X = width - 10, Y = height / 2f } });
        }
        if (zoom == 2)
        {
            var cdp = await context.NewCDPSessionAsync(page);
            await cdp.SendAsync("Emulation.setDeviceMetricsOverride", new()
            { ["width"] = width / 2, ["height"] = height / 2, ["deviceScaleFactor"] = 2, ["mobile"] = false });
        }
        var panel = page.GetByTestId("system-connections");
        var cards = panel.GetByTestId("connection-card");
        await Assertions.Expect(cards).ToHaveCountAsync(5);
        await Assertions.Expect(cards.Nth(0)).ToContainTextAsync("Sample workspace");
        await Assertions.Expect(cards.Nth(1)).ToContainTextAsync("Not tested");
        await Assertions.Expect(cards.Nth(2)).ToContainTextAsync("Peer returned an unavailable tenant");
        await Assertions.Expect(cards.Nth(3).GetByTestId("connection-test")).ToBeDisabledAsync();
        await Assertions.Expect(cards.Nth(4)).ToContainTextAsync("Stale");
        await Assertions.Expect(cards.Nth(0).GetByRole(AriaRole.Group,
            new() { Name = "NetRatel tenant maps to RatelDesk organization" })).ToContainTextAsync("Example service organization");
        var columns = await panel.Locator(".pairing-grid").EvaluateAsync<int>("e => getComputedStyle(e).gridTemplateColumns.split(' ').length");
        Assert.Equal(width >= 1280 && zoom == 1 ? 2 : 1, columns);
        Assert.False(await page.EvaluateAsync<bool>("() => document.documentElement.scrollWidth > innerWidth + 1"));

        var evidence = Environment.GetEnvironmentVariable("NETRATEL_PLAYWRIGHT_ARTIFACT_ROOT") ?? Path.GetFullPath("TestResults/playwright");
        Directory.CreateDirectory(evidence);
        await page.ScreenshotAsync(new()
        {
            Path = Path.Combine(evidence, $"system-connections-{width}x{height}-{theme}-zoom{zoom * 100}.png"),
            FullPage = true, Animations = ScreenshotAnimations.Disabled
        });

        var search = panel.GetByLabel("Search system connections");
        await search.FillAsync("fixture with no matches");
        await Assertions.Expect(panel.GetByText("No matching connections.")).ToBeVisibleAsync();
        await search.FillAsync("Sample workspace");
        await Assertions.Expect(cards).ToHaveCountAsync(1);
        var test = cards.GetByTestId("connection-test");
        await test.FocusAsync();
        await Assertions.Expect(test).ToBeFocusedAsync();
        await test.PressAsync("Enter");
        await Assertions.Expect(cards.GetByTestId("connection-test-result")).ToContainTextAsync("Verified synthetic read");
        Assert.False(await page.Locator("#blazor-error-ui").IsVisibleAsync());
    }

    private sealed class PairingFixture : IPairingApiClient
    {
        private static readonly PairingMetadata Peer = new(PairingProtocol.Contract, "rateldesk", "fixture-installation",
            "Synthetic support", "https://synthetic-regional-support-workspace.example.test", "https://api.example.test", null);
        private static readonly DateTimeOffset Tested = DateTimeOffset.UtcNow.AddMinutes(-2);
        public Task<PairingConnectionDto[]> ListAsync(CancellationToken ct = default) => Task.FromResult(new[]
        {
            Mapped("01", "Sample workspace", "connected", new(true, "Connection passed", Tested)),
            Mapped("02", "North campus", "connected", null),
            Mapped("03", "Regional support configuration with a long name", "connected", new(false, "Peer returned an unavailable tenant", Tested)),
            new PairingConnectionDto("04", "04", null, Peer with { Name = "Incomplete support mapping" }, "paired"),
            Mapped("05", "Changed pairing", "review", new(true, "Last test passed", Tested))
        });
        public Task<PairingDirectories> DirectoryAsync(string pairId, CancellationToken ct = default) => Task.FromResult(new PairingDirectories(
            [new("17", "Operations and synthetic monitoring workspace")], [new("org", "Example service organization")], [new("customer", "Example incident account", "org")]));
        public Task<PairingTestResult> TestAsync(PairingConnectionDto connection, CancellationToken ct = default) =>
            Task.FromResult(new PairingTestResult(true, "Verified synthetic read", Tested));
        public Task<PairingCodeResponse> GenerateCodeAsync(CancellationToken ct = default) => throw new NotSupportedException();
        public Task<PairingConnectionDto> ConnectAsync(PairingConnectRequest request, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<PairingConnectionDto> SaveAsync(PairingMapping mapping, CancellationToken ct = default) => throw new NotSupportedException();
        public Task DeleteAsync(PairingConnectionDto connection, CancellationToken ct = default) => Task.CompletedTask;

        private static PairingConnectionDto Mapped(string id, string name, string state, PairingTestResult? test)
        {
            var mappingId = Guid.Parse($"00000000-0000-0000-0000-0000000000{id}");
            return new(id, id, new(mappingId, id, name, "17", "org", "customer", true, id == "01"), Peer, state, test);
        }
    }
}
