using System.Collections.Immutable;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Playwright;
using NetRatel.Shared.Contracts.Monitoring;
using NetRatel.Shared.Contracts.Services;
using NetRatel.Web.Services.Monitoring;

namespace NetRatel.Web.PlaywrightTests;

[Collection(PlaywrightCollection.Name)]
public sealed class MonitoringResponsiveTests(ClientsManagementBrowserFixture browserFixture, ITestOutputHelper testOutputHelper) : IClassFixture<ClientsManagementBrowserFixture>, IAsyncLifetime
{
    private ClientsManagementFixtureHost? _host;
    private readonly FixtureMonitoringApi _api = new();
    [Theory]
    [Trait("Category", "ManualBrowserAcceptance")]
    [InlineData(1280, 800)]
    [InlineData(390, 844)]
    public async Task FilteredPaginationDisclosureAndStickyViewportWorkTogether(int width, int height)
    {
        _api.PagingDataset = true;
        await using var context = await browserFixture.Browser.NewContextAsync(new() { ViewportSize = new() { Width = width, Height = height }, TimezoneId = "Africa/Johannesburg" });
        var page = await context.NewPageAsync(); page.SetDefaultTimeout(30_000);
        await page.GotoAsync(_host!.BaseAddress + "/monitoring?tenantId=1");
        await page.GetByTestId("monitoring-interactive").WaitForAsync(new() { State = WaitForSelectorState.Attached });
        await Assertions.Expect(page.GetByTestId("monitoring-series-row")).ToHaveCountAsync(20);
        await Assertions.Expect(page.GetByTestId("monitoring-detail-row")).ToHaveCountAsync(0);
        await Assertions.Expect(page.GetByTestId("monitoring-state-firing")).ToContainTextAsync("150");
        await Assertions.Expect(page.GetByTestId("monitoring-series-row").First).ToContainTextAsync("Client 260");
        Assert.Equal(20, _api.QueryReads.Last().MaximumCount);
        var disclosure = page.GetByTestId("monitoring-alert-details").First;
        await disclosure.FocusAsync(); await page.Keyboard.PressAsync("Enter");
        await Assertions.Expect(disclosure).ToHaveAttributeAsync("aria-expanded", "true");
        await Assertions.Expect(disclosure).ToBeFocusedAsync();
        await Assertions.Expect(page.GetByTestId("monitoring-detail-row")).ToHaveCountAsync(1);
        Assert.Equal(4, await page.GetByTestId("monitoring-detail-row").Locator(".monitoring-detail-card").CountAsync());
        var scroll = page.GetByTestId("monitoring-table-scroll");
        await scroll.EvaluateAsync("e => e.scrollIntoView({block:'start'})");
        await scroll.EvaluateAsync("e => e.scrollTop=e.scrollHeight");
        await page.WaitForFunctionAsync("""
            () => {
                const scroller=document.querySelector('[data-testid=monitoring-table-scroll]'), head=scroller?.querySelector('thead th'), pager=document.querySelector('[data-testid=monitoring-pager]');
                if(!head || !pager) return false;
                const h=head.getBoundingClientRect(), p=pager.getBoundingClientRect();
                return h.top>=-1 && h.bottom<=innerHeight && p.top>=0 && p.bottom<=innerHeight+1;
            }
            """);
        if (width < 650)
        {
            Assert.True(await page.GetByTestId("monitoring-detail-row").Locator(".monitoring-alert-details").EvaluateAsync<bool>("e => e.getBoundingClientRect().width<=innerWidth-24"));
        }
        await scroll.EvaluateAsync("e => e.scrollTop=0");
        await disclosure.FocusAsync(); await page.Keyboard.PressAsync("Space");
        await Assertions.Expect(page.GetByTestId("monitoring-detail-row")).ToHaveCountAsync(0);
        await page.GetByTestId("monitoring-next-series").ClickAsync();
        await Assertions.Expect(page.GetByTestId("monitoring-pager")).ToContainTextAsync("21–40");
        await page.GetByTestId("monitoring-previous-series").ClickAsync();
        await Assertions.Expect(page.GetByTestId("monitoring-pager")).ToContainTextAsync("1–20");
        foreach (var size in new[] { 50, 100 })
        {
            await page.GetByTestId("monitoring-page-size").SelectOptionAsync(size.ToString());
            await Assertions.Expect(page.GetByTestId("monitoring-series-row")).ToHaveCountAsync(size);
            Assert.Equal(size, _api.QueryReads.Last().MaximumCount);
            await Assertions.Expect(page.GetByTestId("monitoring-previous-series")).ToBeDisabledAsync();
        }
        await page.GetByTestId("monitoring-filters").Locator("summary").ClickAsync();
        await page.GetByTestId("monitoring-client-search").FillAsync("beta-host-260");
        await page.Locator(".monitoring-computer-option").Filter(new() { HasText = "Client 260" }).ClickAsync();
        await Assertions.Expect(page.GetByTestId("monitoring-client-search")).ToHaveValueAsync(new System.Text.RegularExpressions.Regex("Client 260"));
        await page.GetByTestId("monitoring-severity").SelectOptionAsync("Warning");
        await page.GetByTestId("monitoring-from").FillAsync("2026-11-07");
        await page.GetByTestId("monitoring-to").FillAsync("2026-11-07");
        await page.GetByTestId("monitoring-filters").Locator("summary").ClickAsync();
        await Assertions.Expect(page.GetByTestId("monitoring-filters")).Not.ToHaveAttributeAsync("open", "");
        await page.GetByTestId("monitoring-filters").Locator("summary").ClickAsync();
        await page.GetByTestId("monitoring-client-search").FocusAsync();
        await page.Keyboard.PressAsync("Escape");
        await Assertions.Expect(page.GetByTestId("monitoring-filters")).Not.ToHaveAttributeAsync("open", "");
        await Assertions.Expect(page.GetByTestId("monitoring-filters").Locator("summary")).ToBeFocusedAsync();
        await page.GetByTestId("monitoring-search").FillAsync("/backup/");
        await Assertions.Expect(page.GetByTestId("monitoring-series-row")).ToHaveCountAsync(100);
        Assert.Equal(_api.PagingAgent, _api.QueryReads.Last().ClientId);
        Assert.Equal(DateTimeOffset.Parse("2026-11-06T22:00:00Z"), _api.QueryReads.Last().FromUtc);
        await Assertions.Expect(page.GetByTestId("monitoring-filter-chips")).ToContainTextAsync("5 active filters");
        await page.ReloadAsync();
        await page.GetByTestId("monitoring-interactive").WaitForAsync(new() { State = WaitForSelectorState.Attached });
        await Assertions.Expect(page.GetByTestId("monitoring-page-size")).ToHaveValueAsync("100");
        await Assertions.Expect(page.GetByTestId("monitoring-series-row")).ToHaveCountAsync(100);
        await page.GetByTestId("monitoring-clear-filters").ClickAsync();
        await Assertions.Expect(page.GetByTestId("monitoring-filter-chips")).ToHaveCountAsync(0);
        Assert.Equal(1, _api.QueryReads.Last().TenantId); Assert.Null(_api.QueryReads.Last().ClientId);
        Assert.Equal(0, _api.Writes);
        Assert.False(await page.Locator("#blazor-error-ui").IsVisibleAsync());
        var evidence = EvidenceRoot(); Directory.CreateDirectory(evidence);
        await page.ScreenshotAsync(new() { Path = Path.Combine(evidence, $"monitoring-paging-{width}-{height}.png"), Animations = ScreenshotAnimations.Disabled });
    }
    [Theory]
    [Trait("Category", "ManualBrowserAcceptance")]
    [InlineData(1280, 800)]
    [InlineData(390, 844)]
    public async Task Workspace_tabs_and_metric_point_inspection_keep_their_geometry(int width, int height)
    {
        await using var context = await browserFixture.Browser.NewContextAsync(new() { ViewportSize = new() { Width = width, Height = height } });
        var page = await context.NewPageAsync();
        await page.GotoAsync(_host!.BaseAddress + "/monitoring?tenantId=1");
        await page.GetByTestId("monitoring-interactive").WaitForAsync(new() { State = WaitForSelectorState.Attached });
        var views = page.GetByTestId("monitoring-view-tabs");
        var top = await DocumentTopAsync(views);
        foreach (var name in new[] { "manage", "history", "metrics" })
        {
            var tab = page.GetByTestId("monitoring-tab-" + name);
            await tab.ClickAsync();
            await Assertions.Expect(tab).ToHaveAttributeAsync("aria-selected", "true");
            Assert.InRange(Math.Abs(await DocumentTopAsync(views) - top), 0, 1);
        }
        await Assertions.Expect(page.GetByTestId("metrics-disk-card").GetByTestId("metrics-disk")).ToBeVisibleAsync();
        await Assertions.Expect(page.GetByTestId("metrics-service-card").GetByTestId("metrics-service")).ToBeVisibleAsync();
        var network = page.GetByTestId("metrics-network-card");
        await Assertions.Expect(network.GetByTestId("metrics-interface")).ToHaveValueAsync("eth0");
        var canvas = network.Locator("canvas");
        await canvas.WaitForAsync();
        var dimensions = await ChartDimensionsAsync(network);
        await canvas.HoverAsync();
        await Assertions.Expect(network.GetByRole(AriaRole.Status)).ToContainTextAsync("coverage");
        Assert.Equal(dimensions, await ChartDimensionsAsync(network));
        await canvas.PressAsync("ArrowRight");
        await Assertions.Expect(network.GetByRole(AriaRole.Status)).ToContainTextAsync("coverage");
        Assert.Equal(dimensions, await ChartDimensionsAsync(network));
        await page.Mouse.MoveAsync(0, 0);
        await Assertions.Expect(network.GetByRole(AriaRole.Status)).ToContainTextAsync("Hover over the chart");
        Assert.Equal(dimensions, await ChartDimensionsAsync(network));
        var evidence = EvidenceRoot();
        Directory.CreateDirectory(evidence);
        await page.ScreenshotAsync(new() { Path = Path.Combine(evidence, $"monitoring-metrics-{width}.png"), FullPage = true, Animations = ScreenshotAnimations.Disabled });
        testOutputHelper.WriteLine($"Monitoring view strip at {width} px: {top:F1} px. Card and canvas dimensions: {dimensions}.");

        var tabs = page.GetByTestId("signals-workspace-tabs");
        Task<double[]> MeasureTabsAsync() => tabs.Locator("a").EvaluateAllAsync<double[]>("""
            links => links.flatMap(link => {
                const { x, y, width, height } = link.getBoundingClientRect();
                return [x + window.scrollX, y + window.scrollY, width, height, Number(getComputedStyle(link).fontWeight)];
            })
            """);
        var initial = await MeasureTabsAsync();
        Assert.Equal(15, initial.Length);
        Assert.InRange(Math.Abs(initial[2] - initial[7]), 0, .1);
        Assert.InRange(Math.Abs(initial[2] - initial[12]), 0, .1);
        foreach (var tab in new[] { "Flows", "Sensors", "Monitoring" })
        {
            await tabs.GetByRole(AriaRole.Link, new() { Name = tab, Exact = true }).ClickAsync();
            await Assertions.Expect(tabs.Locator("[aria-current=page]")).ToHaveTextAsync(tab);
            await Assertions.Expect(page.GetByRole(AriaRole.Combobox, new() { Name = "Tenant", Exact = true })).ToBeVisibleAsync();
            var current = await MeasureTabsAsync();
            Assert.Equal(initial.Length, current.Length);
            for (var index = 0; index < current.Length; index++)
                Assert.InRange(Math.Abs(current[index] - initial[index]), 0, .75);
        }
        await Assertions.Expect(page.GetByTestId("monitoring-tenant")).ToHaveAttributeAsync("data-tenant-id", "1");
        await Assertions.Expect(page.GetByTestId("monitoring-tab-metrics")).ToHaveAttributeAsync("aria-selected", "true");
        await page.GetByTestId("monitoring-tenant").GetByRole(AriaRole.Combobox).ClickAsync();
        await page.GetByRole(AriaRole.Option, new() { Name = "Other tenant", Exact = true }).ClickAsync();
        await tabs.GetByRole(AriaRole.Link, new() { Name = "Flows", Exact = true }).ClickAsync();
        await Assertions.Expect(page.GetByTestId("flows-no-access")).ToContainTextAsync("Choose an authorized tenant");
        Assert.Contains("tenantId=2", page.Url);
        await Assertions.Expect(page.GetByTestId("flow-tenant")).ToHaveAttributeAsync("data-tenant-id", "0");
        Assert.False(await page.Locator("#blazor-error-ui").IsVisibleAsync());
    }

    [Fact]
    [Trait("Category", "ManualBrowserAcceptance")]
    public async Task Signals_navigation_opens_Flows_when_Monitoring_access_is_unavailable()
    {
        _api.AllowMonitoring = false;
        await using var context = await browserFixture.Browser.NewContextAsync(new() { ViewportSize = new() { Width = 1366, Height = 900 } });
        var page = await context.NewPageAsync();
        await page.GotoAsync(_host!.BaseAddress + "/monitoring?tenantId=1");
        await page.GetByTestId("monitoring-interactive").WaitForAsync(new() { State = WaitForSelectorState.Attached });
        var menu = page.GetByRole(AriaRole.Navigation, new() { Name = "Primary navigation", Exact = true });
        var entry = menu.GetByRole(AriaRole.Link, new() { Name = "Monitoring", Exact = true });
        await Assertions.Expect(entry).ToHaveAttributeAsync("href", "/flows");
        await entry.ClickAsync();
        await Assertions.Expect(page.GetByTestId("flow-tenant")).ToHaveAttributeAsync("data-tenant-id", "1");
        await Assertions.Expect(menu.Locator("a.active")).ToHaveTextAsync("Monitoring");
    }

    private static Task<double> DocumentTopAsync(ILocator element) => element.EvaluateAsync<double>("e => e.getBoundingClientRect().top + window.scrollY");

    private static Task<string> ChartDimensionsAsync(ILocator card) => card.EvaluateAsync<string>("""
        card => JSON.stringify([card, card.querySelector('canvas')].map(e => {
            const rect = e.getBoundingClientRect();
            return [rect.width, rect.height];
        }))
        """);

    [Theory]
    [InlineData(1280, 800, "light", 1d)]
    [InlineData(1280, 800, "dark", 1d)]
    [InlineData(390, 844, "system", 1d)]
    [InlineData(390, 844, "light", 1d)]
    [InlineData(195, 422, "light", 2d)] // 200% zoom equivalent, physical390×844; every CSS unit reflows.
    [InlineData(640, 400, "dark", 2d)] // 200% zoom equivalent, physical1280×800.
    public async Task MonitoringAndEditorsRemainReachableAndPreserveErrors(int width, int height, string theme, double scale)
    {
        await using var context = await browserFixture.Browser.NewContextAsync(new() { ViewportSize = new() { Width = width, Height = height }, DeviceScaleFactor = (float)scale });
        var page = await context.NewPageAsync(); page.SetDefaultTimeout(30_000);
        await page.GotoAsync(_host!.BaseAddress + "/monitoring"); await page.GetByTestId("monitoring-interactive").WaitForAsync(new() { State = WaitForSelectorState.Attached });
        await page.GetByTestId("monitoring-series-row").First.WaitForAsync();
        await SetTheme(page, theme);
        if (width >= 1280 && await page.GetByTestId("app-navigation-drawer").EvaluateAsync<bool>("e => e.classList.contains('mud-drawer--closed')")) await page.GetByTestId("navigation-toggle").ClickAsync();
        if (width >= 1280) await Assertions.Expect(page.GetByTestId("app-navigation-drawer")).ToBeVisibleAsync();
        Assert.Equal(0, _api.Writes);
        Assert.False(await page.EvaluateAsync<bool>("() => document.documentElement.scrollWidth > innerWidth + 1"));
        Assert.Equal("16px", await page.EvaluateAsync<string>("() => getComputedStyle(document.documentElement).fontSize"));
        await Assertions.Expect(page.GetByTestId("monitoring-series-row")).ToHaveCountAsync(1);
        await Assertions.Expect(page.GetByTestId("monitoring-state-firing")).ToHaveAttributeAsync("aria-pressed", "true");
        await page.GetByTestId("monitoring-state-all").ClickAsync();
        await Assertions.Expect(page.GetByTestId("monitoring-series-row").Last).ToHaveAttributeAsync("data-health", "Unknown");

        var serviceButton = page.GetByTestId("client-tools-launcher").First.Locator(".mud-fab-menu-container > button");
        await page.EvaluateAsync("""
            () => {
                const launcher=document.querySelector('[data-testid="client-tools-launcher"] .mud-fab-menu-container > button');
                window.__monitoringServicesFocus={launcher, events:[],nativeRestoreDepth:0,opened:false,manualRestoresBeforeRemoval:[]};
                const describe=e=>({tag:e?.tagName,id:e?.id,testId:e?.dataset?.testid,label:e?.getAttribute?.('aria-label'),text:e?.textContent?.trim().slice(0,60),connected:e?.isConnected});
                for(const name of ['saveFocus','restoreFocus','focus']) {
                    const original=window.mudElementRef[name];
                    window.mudElementRef[name]=function(element,...args) {
                        window.__monitoringServicesFocus.events.push({kind:'mud.'+name,at:performance.now(),target:describe(element),saved:describe(element?.mudblazor_savedFocus),active:describe(document.activeElement),dialogs:document.querySelectorAll('.mud-dialog').length});
                        if(name==='restoreFocus') window.__monitoringServicesFocus.nativeRestoreDepth++;
                        try { return original.call(this,element,...args); }
                        finally { if(name==='restoreFocus') window.__monitoringServicesFocus.nativeRestoreDepth--; }
                    };
                }
                const originalFocus=HTMLElement.prototype.focus;
                HTMLElement.prototype.focus=function(...args) {
                    const trace=window.__monitoringServicesFocus;
                    if(this===trace.launcher&&trace.opened&&trace.nativeRestoreDepth===0&&document.getElementById(trace.dialogId))
                        trace.manualRestoresBeforeRemoval.push({at:performance.now(),dialogId:trace.dialogId});
                    return originalFocus.apply(this,args);
                };
                for(const kind of ['focusin','focusout']) document.addEventListener(kind,e=>{
                    const trace=window.__monitoringServicesFocus;
                    trace.events.push({kind,at:performance.now(),target:describe(e.target),related:describe(e.relatedTarget),launcherConnected:trace.launcher.isConnected});
                },true);
            }
            """);
        await serviceButton.FocusAsync(); await Assertions.Expect(serviceButton).ToBeFocusedAsync();
        await page.Keyboard.PressAsync("Enter");
        await page.GetByRole(AriaRole.Menuitem, new() { NameRegex = new System.Text.RegularExpressions.Regex("^Services for ") }).First.ClickAsync();
        await page.GetByTestId("client-services-dialog").WaitForAsync(); await page.GetByTestId("service-row").First.WaitForAsync();
        await page.GetByTestId("client-services-dialog").EvaluateAsync("e => {const trace=window.__monitoringServicesFocus;trace.dialogId=e.closest('.mud-dialog').id;trace.opened=true}");
        await page.WaitForFunctionAsync("""
            () => { const e = document.querySelector('[data-testid="client-services-dialog"]');
                if (!e) return false; const dialog=e.closest('.mud-dialog')??e, r=e.getBoundingClientRect();
                if(dialog.getAnimations({subtree:true}).some(a=>a.playState==='running') ||
                    Math.abs(r.x)>1 || Math.abs(r.y)>1 || r.width<innerWidth*.99 || r.height<innerHeight*.99) {
                    e.__netratelViewportFrames=0; return false;
                }
                return (e.__netratelViewportFrames=(e.__netratelViewportFrames??0)+1)>=8; }
            """);
        var dialogWidth = await page.GetByTestId("client-services-dialog").EvaluateAsync<double>("e => e.getBoundingClientRect().width");
        Assert.InRange(dialogWidth, width - 2, width + 2);
        var evidenceRoot = EvidenceRoot(); Directory.CreateDirectory(evidenceRoot);
        var servicesGeometry = await page.GetByTestId("client-services-dialog").EvaluateAsync<string>("e => JSON.stringify({viewport:[innerWidth,innerHeight],rect:e.getBoundingClientRect().toJSON(),position:getComputedStyle(e).position,transform:getComputedStyle(e).transform},null,2)");
        await File.WriteAllTextAsync(Path.Combine(evidenceRoot, $"monitoring-services-{width}-{height}-{theme}-dpr{scale}.json"), servicesGeometry);
        await page.ScreenshotAsync(new() { Path = Path.Combine(evidenceRoot, $"monitoring-services-{width}-{height}-{theme}-dpr{scale}.png"), Animations = ScreenshotAnimations.Disabled });
        try
        {
            await page.GetByTestId("close-services").ClickAsync();
            await page.GetByTestId("client-services-dialog").WaitForAsync(new() { State = WaitForSelectorState.Detached });
            await Assertions.Expect(serviceButton).ToBeFocusedAsync();
            Assert.Equal(0, await page.EvaluateAsync<int>("() => window.__monitoringServicesFocus.manualRestoresBeforeRemoval.length"));
        }
        finally
        {
            var trace = await page.EvaluateAsync<string>("""
                () => { const trace=window.__monitoringServicesFocus,e=document.activeElement;
                    return JSON.stringify({active:{tag:e?.tagName,id:e?.id,testId:e?.dataset?.testid,label:e?.getAttribute?.('aria-label')},
                      launcherConnected:trace.launcher.isConnected,launcherIsOriginal:trace.launcher===document.querySelector('[data-testid="client-tools-launcher"] .mud-fab-menu-container > button'),
                      dialogCount:document.querySelectorAll('.mud-dialog').length,manualRestoresBeforeRemoval:trace.manualRestoresBeforeRemoval,events:trace.events},null,2); }
                """);
            await File.WriteAllTextAsync(Path.Combine(evidenceRoot, $"monitoring-services-focus-{width}-{height}-{theme}-dpr{scale}.json"), trace);
        }

        await page.GetByTestId("monitoring-tab-manage").ClickAsync();
        await page.GetByTestId("monitoring-new-rule").FocusAsync(); await page.Keyboard.PressAsync("Enter");
        var editor = page.GetByTestId("monitoring-editor"); await editor.WaitForAsync();
        await page.GetByTestId("monitoring-rule-name").FillAsync("SQL CPU draft");
        await page.GetByTestId("monitoring-client-choice").First.CheckAsync();
        await page.GetByTestId("monitoring-reason").FillAsync("explicit operator choice");
        await page.GetByTestId("monitoring-save").ClickAsync();
        await Assertions.Expect(page.GetByTestId("monitoring-editor-error")).ToContainTextAsync("conflict");
        await Assertions.Expect(page.GetByTestId("monitoring-rule-name")).ToHaveValueAsync("SQL CPU draft");
        await Assertions.Expect(page.GetByTestId("monitoring-dirty")).ToContainTextAsync("Unsaved");
        Assert.Equal(1, _api.Writes);
        Assert.Equal(1, await page.GetByTestId("monitoring-save").CountAsync());
        Assert.Equal(1, await page.GetByTestId("monitoring-cancel").CountAsync());
        foreach (var control in await editor.Locator("input,select,textarea,button").AllAsync())
        {
            await control.EvaluateAsync("e => e.scrollIntoView({block:'center',inline:'nearest'})");
            var reachable = await control.EvaluateAsync<bool>("e => { const r=e.getBoundingClientRect(); return r.left>=-1 && r.right<=innerWidth+1 && r.top>=-1 && r.bottom<=innerHeight+1; }");
            Assert.True(reachable, "Every editor control must be reachable within the viewport.");
        }
        Assert.False(await editor.EvaluateAsync<bool>("e => e.scrollWidth > e.clientWidth + 1"));
        var evidence = EvidenceRoot(); Directory.CreateDirectory(evidence);
        await page.ScreenshotAsync(new() { Path = Path.Combine(evidence, $"monitoring-{width}-{height}-{theme}-dpr{scale}.png"), Animations = ScreenshotAnimations.Disabled });
        await page.GetByTestId("monitoring-cancel").ClickAsync(); await editor.WaitForAsync(new() { State = WaitForSelectorState.Hidden });
        await Assertions.Expect(page.GetByTestId("monitoring-new-rule")).ToBeFocusedAsync();
        Assert.Equal(1, _api.Writes);
        Assert.False(await page.Locator("#blazor-error-ui").IsVisibleAsync());
        if (theme == "system") { await page.EmulateMediaAsync(new() { ColorScheme = ColorScheme.Light }); await page.Locator("html[data-netratel-theme='light']").WaitForAsync(); }
    }
    [Theory]
    [Trait("Category", "ManualBrowserAcceptance")]
    [InlineData(1366, 768, "light")]
    [InlineData(1366, 768, "dark")]
    [InlineData(390, 844, "light")]
    public async Task CompactMonitoringShowsIdentityReasonAndSelectionsAcrossHundredsOfClients(int width, int height, string theme)
    {
        await using var context = await browserFixture.Browser.NewContextAsync(new() { ViewportSize = new() { Width = width, Height = height } });
        var page = await context.NewPageAsync();
        await page.GotoAsync(_host!.BaseAddress + "/monitoring");
        await page.GetByTestId("monitoring-interactive").WaitForAsync(new() { State = WaitForSelectorState.Attached });
        await page.GetByTestId("monitoring-series-row").First.WaitForAsync();
        await SetTheme(page, theme);
        await Assertions.Expect(page.GetByTestId("monitoring-series-row").First).ToContainTextAsync("SQL Server");
        await Assertions.Expect(page.GetByTestId("monitoring-series-row").First).ToContainTextAsync("sql-host-001");
        await Assertions.Expect(page.GetByTestId("monitoring-series-row").First).ToContainTextAsync("192.0.2.17");
        Assert.False(await page.EvaluateAsync<bool>("() => document.documentElement.scrollWidth > innerWidth + 1"));
        var evidence = EvidenceRoot(); Directory.CreateDirectory(evidence);
        await page.ScreenshotAsync(new() { Path = Path.Combine(evidence, $"beta3-monitoring-active-{width}-{theme}.png"), Animations = ScreenshotAnimations.Disabled });
        await page.GetByTestId("monitoring-ack").First.ClickAsync();
        await page.GetByTestId("monitoring-reason").FillAsync("Investigating while fresh samples arrive");
        _api.AdvanceTelemetry();
        await Assertions.Expect(page.GetByTestId("monitoring-save")).ToHaveTextAsync("Acknowledge");
        await page.GetByTestId("monitoring-save").ClickAsync();
        await page.GetByTestId("monitoring-editor").WaitForAsync(new() { State = WaitForSelectorState.Hidden });
        await Assertions.Expect(page.GetByTestId("monitoring-series-row").First).ToContainTextAsync("Acknowledged");
        await page.GetByTestId("monitoring-tab-history").ClickAsync();
        await Assertions.Expect(page.GetByTestId("monitoring-history-row").First).ToContainTextAsync("Beta operator");
        await Assertions.Expect(page.GetByTestId("monitoring-history-row").First).ToContainTextAsync("Investigating while fresh samples arrive");
        await page.ScreenshotAsync(new() { Path = Path.Combine(evidence, $"beta3-monitoring-history-{width}-{theme}.png"), Animations = ScreenshotAnimations.Disabled });
        await page.GetByTestId("monitoring-tab-manage").ClickAsync();
        await page.GetByTestId("monitoring-new-rule").ClickAsync();
        await page.GetByTestId("monitoring-rule-name").FillAsync("Beta.3 readable target draft");
        var picker = page.GetByTestId("monitoring-target-picker");
        await Assertions.Expect(picker).ToContainTextAsync("300 matching clients");
        await page.GetByTestId("monitoring-client-choice").First.CheckAsync();
        await page.GetByTestId("monitoring-next-clients").ClickAsync();
        await Assertions.Expect(picker.Locator(".target-picker-client").First).ToContainTextAsync("Client 025");
        await Assertions.Expect(page.GetByTestId("monitoring-client-choice")).ToHaveCountAsync(25);
        await page.GetByTestId("monitoring-client-choice").First.CheckAsync();
        await Assertions.Expect(picker.Locator(".target-picker-selection")).ToContainTextAsync("2 clients");
        var search = picker.GetByLabel("Search clients by name, hostname or reported IP");
        await search.FillAsync("beta-host-299");
        await Assertions.Expect(picker).ToContainTextAsync("1 matching clients");
        await page.GetByTestId("monitoring-client-choice").First.CheckAsync();
        await Assertions.Expect(picker.Locator(".target-picker-selection")).ToContainTextAsync("3 clients");
        await Assertions.Expect(picker.Locator(".target-picker-chips")).ToContainTextAsync("Client 299");
        await Assertions.Expect(picker.Locator(".target-picker-chips")).ToContainTextAsync("SQL Server");
        Assert.Equal(1, _api.Writes);
        await page.ScreenshotAsync(new() { Path = Path.Combine(evidence, $"beta3-monitoring-rule-drawer-{width}-{theme}.png"), Animations = ScreenshotAnimations.Disabled });
        await page.GetByTestId("monitoring-cancel").ClickAsync();
        await page.GetByTestId("manage-tab-groups").ClickAsync();
        await page.GetByTestId("monitoring-new-group").ClickAsync();
        await page.GetByTestId("monitoring-group-name").FillAsync("Beta.3 bounded group draft");
        await page.GetByTestId("monitoring-client-choice").First.CheckAsync();
        await page.GetByTestId("monitoring-next-clients").ClickAsync();
        await Assertions.Expect(page.GetByTestId("monitoring-target-picker").Locator(".target-picker-client").First).ToContainTextAsync("Client 025");
        await page.GetByTestId("monitoring-client-choice").First.CheckAsync();
        await Assertions.Expect(page.GetByTestId("monitoring-target-picker").Locator(".target-picker-selection")).ToContainTextAsync("2 clients");
        await page.ScreenshotAsync(new() { Path = Path.Combine(evidence, $"beta3-monitoring-group-drawer-{width}-{theme}.png"), Animations = ScreenshotAnimations.Disabled });
        await page.GetByTestId("monitoring-cancel").ClickAsync();
        Assert.False(await page.Locator("#blazor-error-ui").IsVisibleAsync());
    }

    [Fact]
    public async Task ClearAndBypassHaveDistinctSemanticsAndHistory()
    {
        var browser = browserFixture.Browser;
        var fixture = _host ?? throw new InvalidOperationException("Monitoring fixture was not initialized.");
        var page = await browser.NewPageAsync();
        var startupDiagnostics = new ClientsManagementResponsiveTests.BrowserStartupDiagnostics(page);
        Exception? testFailureInFlight = null;
        try
        {
            var response = await page.GotoAsync(fixture.BaseAddress + "/monitoring");
            Assert.NotNull(response);
            Assert.True(response.Ok, $"Monitoring fixture returned HTTP {response.Status}.");
            await page.GetByTestId("monitoring-interactive").WaitForAsync(new() { State = WaitForSelectorState.Attached });
            await page.GetByTestId("monitoring-clear").First.WaitForAsync();
            var oldOccurrence = _api.Active.Occurrence!.OccurrenceId;
            await page.GetByTestId("monitoring-clear").First.ClickAsync();
            await Assertions.Expect(page.GetByTestId("monitoring-editor")).ToContainTextAsync("new full breach window");
            await page.GetByTestId("monitoring-save").ClickAsync();
            await Assertions.Expect(page.GetByTestId("monitoring-editor-error")).ToContainTextAsync("reason");
            Assert.Equal(0, _api.Writes);
            await page.GetByTestId("monitoring-reason").FillAsync("validated manually"); await page.GetByTestId("monitoring-save").ClickAsync();
            await page.GetByTestId("monitoring-editor").WaitForAsync(new() { State = WaitForSelectorState.Hidden });
            Assert.Equal(MonitoringPhase.Cleared, _api.Active.Phase);
            _api.Refire(); await page.GetByTestId("monitoring-refresh").ClickAsync(); await page.GetByTestId("monitoring-bypass").First.WaitForAsync();
            Assert.NotEqual(oldOccurrence, _api.Active.Occurrence!.OccurrenceId);
            await page.GetByTestId("monitoring-bypass").First.ClickAsync();
            await Assertions.Expect(page.GetByTestId("monitoring-editor")).ToContainTextAsync("evaluation continues");
            await page.GetByTestId("monitoring-reason").FillAsync("SQL maintenance"); await page.GetByTestId("monitoring-save").ClickAsync();
            await page.GetByTestId("monitoring-editor").WaitForAsync(new() { State = WaitForSelectorState.Hidden });
            await Assertions.Expect(page.GetByTestId("monitoring-series-row").First).ToContainTextAsync("Suppressed");
            await Assertions.Expect(page.GetByTestId("monitoring-series-row").First).ToHaveAttributeAsync("data-health", "Breach");
            await page.GetByTestId("monitoring-tab-history").ClickAsync();
            await Assertions.Expect(page.GetByTestId("monitoring-history-row").First).ToContainTextAsync("Manually cleared");
        }
        catch (Exception exception)
        {
            testFailureInFlight = exception;
            try
            {
                await new ClientsManagementResponsiveTests(browserFixture, testOutputHelper).CaptureFailureDiagnosticsBestEffortAsync(
                    browser,
                    page,
                    startupDiagnostics,
                    fixture,
                    "monitoring-clear-and-bypass-semantics",
                    page.ViewportSize?.Width ?? 0,
                    page.ViewportSize?.Height ?? 0,
                    100,
                    exception);
            }
            catch (Exception diagnosticsError)
            {
                testOutputHelper.WriteLine("Secondary diagnostics failure: {0}", diagnosticsError);
            }
            throw;
        }
        finally
        {
            try { await page.CloseAsync(); }
            catch (Exception cleanupError) when (testFailureInFlight is not null)
            {
                testOutputHelper.WriteLine("Secondary browser cleanup failure: {0}", cleanupError);
            }
        }
    }
    [Fact]
    public async Task DelayedOldTenantReadIsCancelledAndCannotReplaceNewTenant()
    {
        var delayed = new TaskCompletionSource<MonitoringConfigurationDto>();
        _api.DelayedTenantOne = delayed;
        var page = await browserFixture.Browser.NewPageAsync();
        try
        {
            await page.GotoAsync(_host!.BaseAddress + "/monitoring");
            await page.GetByTestId("monitoring-tenant").WaitForAsync();
            await page.GetByTestId("monitoring-tenant").GetByRole(AriaRole.Combobox).ClickAsync();
            await page.GetByRole(AriaRole.Option, new() { Name = "Other tenant", Exact = true }).ClickAsync();
            await page.GetByTestId("monitoring-empty").WaitForAsync();
            Assert.True(_api.DelayedReadToken.IsCancellationRequested);
            delayed.SetResult(_api.Configuration(1));
            await Assertions.Expect(page.GetByTestId("monitoring-tenant")).ToHaveAttributeAsync("data-tenant-id", "2");
            await Assertions.Expect(page.GetByTestId("monitoring-series-row")).ToHaveCountAsync(0);
            Assert.Equal(0, _api.Writes);
        }
        finally { await page.CloseAsync(); }
    }
    [Fact]
    public async Task OutstandingSavePreventsDuplicateBrowserSubmission()
    {
        var delayed = new TaskCompletionSource<MonitoringConfigurationDto>(); _api.DelayedRuleSave = delayed;
        var page = await browserFixture.Browser.NewPageAsync();
        try
        {
            await page.GotoAsync(_host!.BaseAddress + "/monitoring"); await page.GetByTestId("monitoring-tab-manage").WaitForAsync();
            await page.GetByTestId("monitoring-tab-manage").ClickAsync(); await page.GetByTestId("monitoring-new-rule").ClickAsync();
            await page.GetByTestId("monitoring-rule-name").FillAsync("SQL CPU"); await page.GetByTestId("monitoring-client-choice").First.CheckAsync();
            await page.GetByTestId("monitoring-reason").FillAsync("explicit change");
            await page.GetByTestId("monitoring-save").ClickAsync();
            await Assertions.Expect(page.GetByTestId("monitoring-save")).ToBeDisabledAsync();
            await page.GetByTestId("monitoring-save").EvaluateAsync("e => e.click()");
            Assert.Equal(1, _api.Writes);
            delayed.SetException(new HttpRequestException("Configuration conflict; draft retained"));
            await Assertions.Expect(page.GetByTestId("monitoring-editor-error")).ToContainTextAsync("conflict");
            await Assertions.Expect(page.GetByTestId("monitoring-rule-name")).ToHaveValueAsync("SQL CPU");
        }
        finally { delayed.TrySetResult(_api.Configuration(1) with { Revision = 2 }); await page.CloseAsync(); }
    }
    [Theory]
    [Trait("Category", "ManualBrowserAcceptance")]
    [InlineData(1280, 800)]
    [InlineData(390, 400)]
    public async Task DirectSaveRetainsTenantDraftAndVisibleFooterThenReadsBackFlow(int width, int height)
    {
        await using var context = await browserFixture.Browser.NewContextAsync(new() { ViewportSize = new() { Width = width, Height = height } });
        var page = await context.NewPageAsync();
        await page.GotoAsync(_host!.BaseAddress + "/monitoring?tenantId=1");
        await page.GetByTestId("monitoring-interactive").WaitForAsync(new() { State = WaitForSelectorState.Attached });
        await page.GetByTestId("monitoring-tab-manage").ClickAsync();
        await page.GetByTestId("monitoring-new-rule").ClickAsync();
        var name = page.GetByTestId("monitoring-rule-name");
        await name.FillAsync("Direct group CPU"); await name.PressAsync("Enter");
        await page.GetByTestId("monitoring-target-picker").GetByTestId("monitoring-next-clients").ClickAsync();
        await page.GetByTestId("monitoring-target-picker").GetByRole(AriaRole.Button, new() { Name = "First page", Exact = true }).ClickAsync();
        await page.GetByTestId("monitoring-target-picker").GetByRole(AriaRole.Tab, new() { Name = "Groups", Exact = true }).ClickAsync();
        await page.GetByTestId("monitoring-target-picker").GetByLabel("SQL servers").CheckAsync();
        await page.GetByTestId("monitoring-metric").SelectOptionAsync("ServiceExpectedState");
        await page.GetByTestId("monitoring-inventory-client").SelectOptionAsync("11111111-1111-1111-1111-111111111111");
        await page.GetByTestId("monitoring-more-inventory").ClickAsync();
        await page.GetByTestId("monitoring-metric").SelectOptionAsync("CpuUsagePercent");
        await page.GetByTestId("monitoring-flow").SelectOptionAsync(_api.FlowVersion.ToString());
        var editor = page.GetByTestId("monitoring-editor");
        var buttonTypes = await editor.Locator("form button").EvaluateAllAsync<string[]>("buttons => buttons.map(e => e.type)");
        Assert.NotEmpty(buttonTypes); Assert.All(buttonTypes, type => Assert.Equal("button", type));
        Assert.False(await editor.Locator("form").EvaluateAsync<bool>("e => e.dispatchEvent(new Event('submit', {bubbles:true,cancelable:true}))"));
        // Start at the bottom. Do not scroll the footer error into view before measuring it.
        await editor.Locator(".monitoring-editor-body").EvaluateAsync("e => e.scrollTop=e.scrollHeight");
        await page.GetByTestId("monitoring-save").ClickAsync();
        var error = page.GetByTestId("monitoring-editor-error");
        await Assertions.Expect(error).ToContainTextAsync("512");
        Assert.True(await error.EvaluateAsync<bool>("e => { const r=e.getBoundingClientRect(); return r.top>=0 && r.bottom<=innerHeight && r.left>=0 && r.right<=innerWidth; }"));
        Assert.True(await page.GetByTestId("monitoring-save").EvaluateAsync<bool>("e => { const r=e.getBoundingClientRect(); return r.top>=0 && r.bottom<=innerHeight; }"));
        var errorEvidence = EvidenceRoot(); Directory.CreateDirectory(errorEvidence);
        await page.ScreenshotAsync(new() { Path = Path.Combine(errorEvidence, $"monitoring-save-error-{width}-{height}.png") });
        testOutputHelper.WriteLine(await error.EvaluateAsync<string>("e => JSON.stringify({viewport:[innerWidth,innerHeight],error:e.getBoundingClientRect().toJSON(),save:document.querySelector('[data-testid=monitoring-save]').getBoundingClientRect().toJSON()})"));
        await Assertions.Expect(page.GetByTestId("monitoring-reason")).ToBeFocusedAsync();
        await Assertions.Expect(name).ToHaveValueAsync("Direct group CPU");
        Assert.Contains("tenantId=1", page.Url); Assert.Contains("view=manage", page.Url);
        await Assertions.Expect(page.GetByTestId("monitoring-tab-manage")).ToHaveAttributeAsync("aria-selected", "true");
        var reason = page.GetByTestId("monitoring-reason");
        await reason.FillAsync("first line"); await reason.PressAsync("Enter"); await reason.PressAsync("x");
        await Assertions.Expect(reason).ToHaveValueAsync("first line\nx");
        await page.GetByTestId("monitoring-save").ClickAsync(); // deterministic API failure preserves all edits
        await Assertions.Expect(error).ToContainTextAsync("conflict");
        Assert.True(await error.EvaluateAsync<bool>("e => { const r=e.getBoundingClientRect(); return r.top>=0 && r.bottom<=innerHeight; }"));
        await Assertions.Expect(reason).ToHaveValueAsync("first line\nx");
        await Assertions.Expect(page.GetByTestId("monitoring-flow")).ToHaveValueAsync(_api.FlowVersion.ToString());
        _api.PersistRules = true;
        var occurrence = _api.Active.Occurrence;
        await page.GetByTestId("monitoring-save").ClickAsync();
        await editor.WaitForAsync(new() { State = WaitForSelectorState.Detached });
        await Assertions.Expect(page.GetByTestId("monitoring-save-success")).ToContainTextAsync("saved successfully");
        var saved = _api.Configuration(1).Rules.Single(rule => rule.Name == "Direct group CPU");
        Assert.Empty(saved.Targets.AgentIds); Assert.Single(saved.Targets.GroupIds); Assert.Equal(_api.FlowVersion, saved.PublishedFlowVersionId);
        var edit = page.Locator("[data-testid=manage-table-rules] tbody tr").Filter(new() { HasText = "Direct group CPU" }).GetByTestId("monitoring-edit-rule");
        await edit.ClickAsync();
        await Assertions.Expect(name).ToHaveValueAsync(saved.Name);
        await Assertions.Expect(page.GetByTestId("monitoring-breach")).ToHaveValueAsync("90");
        await Assertions.Expect(page.GetByTestId("monitoring-flow")).ToHaveValueAsync(_api.FlowVersion.ToString());
        await page.GetByTestId("monitoring-flow").SelectOptionAsync(_api.SecondFlowVersion.ToString());
        await reason.FillAsync("flow binding only"); await page.GetByTestId("monitoring-save").ClickAsync();
        await editor.WaitForAsync(new() { State = WaitForSelectorState.Detached });
        var changed = _api.Configuration(1).Rules.Single(rule => rule.RuleId == saved.RuleId);
        Assert.Equal(saved.EvaluationRevision, changed.EvaluationRevision); Assert.Null(_api.LastRuleWrite!.ResetPolicy);
        Assert.Equal(occurrence, _api.Active.Occurrence); Assert.Equal(0, _api.PreviewCalls);
        await edit.ClickAsync();
        await Assertions.Expect(page.GetByTestId("monitoring-flow")).ToHaveValueAsync(_api.SecondFlowVersion.ToString());
        Assert.Contains("tenantId=1", page.Url); Assert.Contains("view=manage", page.Url);
        var evidence = EvidenceRoot(); Directory.CreateDirectory(evidence);
        await page.ScreenshotAsync(new() { Path = Path.Combine(evidence, $"monitoring-direct-save-{width}-{height}.png") });
        await page.GetByTestId("monitoring-cancel").ClickAsync();
        await page.GetByTestId("manage-tab-bypasses").ClickAsync();
        await page.GetByTestId("monitoring-new-bypass").ClickAsync();
        await page.GetByTestId("monitoring-more-scope").ClickAsync();
        await Assertions.Expect(page.GetByTestId("monitoring-editor")).ToBeVisibleAsync();
        Assert.Contains("tenantId=1", page.Url); Assert.Contains("view=manage", page.Url);
        Assert.False(await page.Locator("#blazor-error-ui").IsVisibleAsync());
    }
    private static async Task SetTheme(IPage page, string theme)
    {
        var mobile = await page.GetByTestId("mobile-overflow").IsVisibleAsync();
        var menu = page.GetByTestId(mobile ? "mobile-overflow" : "theme-preference-menu");
        await menu.ClickAsync();
        var option = page.GetByTestId($"{(mobile ? "mobile-theme-option" : "theme-option")}-{theme}");
        await option.ClickAsync();
        // The theme handler runs before native menu dismissal restores its activator.
        // Complete that keyboard handoff before focusing the next control.
        await Assertions.Expect(option).ToBeHiddenAsync();
        await Assertions.Expect(menu.Locator("button").First).ToBeFocusedAsync();
        if (theme == "system") await page.EmulateMediaAsync(new() { ColorScheme = ColorScheme.Dark });
        await page.Locator($"html[data-netratel-theme='{(theme == "system" ? "dark" : theme)}']").WaitForAsync();
    }
    private static string EvidenceRoot() => Environment.GetEnvironmentVariable("NETRATEL_PLAYWRIGHT_ARTIFACT_ROOT") ?? Path.GetFullPath("TestResults/playwright");
    public async ValueTask InitializeAsync() => _host = await ClientsManagementFixtureHost.StartAsync(services =>
    {
        services.AddSingleton(_api);
        services.AddSingleton<IMonitoringApiService>(_api);
        services.AddSingleton<NetRatel.Web.Services.Flows.IFlowApiService>(new FixtureFlowApiService(tenantId: 1));
        services.AddScoped(_ => new SensorApiClient(new SensorWorkspaceBrowserTests.SensorFixtureFactory()));
    });
    public async ValueTask DisposeAsync() { if (_host is not null) await _host.DisposeAsync(); }
}

internal sealed class FixtureMonitoringApi : IMonitoringApiService
{
    private static readonly Guid Agent = Guid.Parse("11111111-1111-1111-1111-111111111111");
    private readonly MonitoringRuleDto _cpu;
    private readonly MonitoringRuleDto _disk;
    private readonly MonitoringRuleDto _service;
    private readonly MonitoringGroupDto _group;
    private readonly ImmutableArray<MonitoringClientIdentityDto> _estate;
    private ImmutableArray<MonitoringBypassDto> _bypasses = [];
    private ImmutableArray<MonitoringEventIntent> _history = [];
    public MonitoringSeriesState Active { get; private set; }
    public int Writes { get; private set; }
    public bool PagingDataset { get; set; }
    public bool AllowMonitoring { get; set; } = true;
    public bool ManagementDataset { get; set; }
    public Guid PagingAgent => _estate[260].AgentId;
    public List<MonitoringQueryDto> QueryReads { get; } = [];
    private ulong _revision = 1;
    private ImmutableArray<MonitoringRuleDto> _savedRules = [];
    public bool PersistRules { get; set; }
    public int PreviewCalls { get; private set; }
    public Guid FlowVersion { get; } = Guid.NewGuid();
    public Guid SecondFlowVersion { get; } = Guid.NewGuid();
    public MonitoringRuleWriteDto? LastRuleWrite { get; private set; }
    public TaskCompletionSource<MonitoringConfigurationDto>? DelayedTenantOne { get; set; }
    public TaskCompletionSource<MonitoringConfigurationDto>? DelayedRuleSave { get; set; }
    public CancellationToken DelayedReadToken { get; private set; }
    public FixtureMonitoringApi()
    {
        _estate = Enumerable.Range(0, 300).Select(index => index == 0 ? new MonitoringClientIdentityDto(Agent,
            "SQL Server with a long stable host name", "sql-host-001", "192.0.2.17") :
            new MonitoringClientIdentityDto(Guid.Parse($"{index:x8}-0000-0000-0000-000000000000"), $"Client {index:000}", $"beta-host-{index:000}", $"198.51.{index / 250}.{index % 250 + 1}")).ToImmutableArray();
        _group = new(1, Guid.NewGuid(), 1, "SQL servers", [Agent]);
        _cpu = Rule("SQL CPU", new(MonitoringMetricKind.CpuUsagePercent, MonitoringNumericUnit.Percent, 90, 80, null, null, []));
        _disk = Rule("SQL disk", new(MonitoringMetricKind.DiskFreeSpace, MonitoringNumericUnit.GiB, 5, 8, "/", null, []));
        _service = Rule("SQL selected service", new(MonitoringMetricKind.ServiceExpectedState, null, null, null, "MSSQLSERVER", ClientServicePlatform.Windows, [ClientServiceState.Running]));
        Active = NewOccurrence();
    }
    private MonitoringRuleDto Rule(string name, MonitoringConditionDto condition) => new(1, Guid.NewGuid(), 1, 1, name, true, MonitoringSeverity.Warning,
        new(MonitoringTargetMode.Selected, [], [_group.GroupId]), condition, TimeSpan.FromSeconds(60), TimeSpan.FromSeconds(30), TimeSpan.FromMinutes(2));
    private MonitoringSeriesState NewOccurrence()
    {
        var now = DateTimeOffset.UtcNow;
        var evidence = new MonitoringEvidenceDto(new(1, 100), Guid.NewGuid(), now, now, MonitoringEvidenceQuality.Fresh, MonitoringClassification.Breach, 96, 0.1, null);
        return new(new(1, _cpu.RuleId, Agent, "cpu"), 1, 1, MonitoringPhase.Firing, MonitoringEvidenceQuality.Fresh, evidence.Cursor, evidence,
            Occurrence: new(Guid.NewGuid(), Guid.NewGuid(), now, now.AddSeconds(-60), _cpu, evidence, MonitoringFlowDispatchDisposition.NoFlowSelected), ApplicableBypassIds: []);
    }
    public void Refire() => Active = NewOccurrence();
    public void AdvanceTelemetry() => Active = Active with { StateRevision = Active.StateRevision + 1 };
    public void AttachFlowReceipt(Guid versionId, Guid runId, MonitoringIncidentReceiptDto receipt)
    {
        var occurrence = Active.Occurrence!;
        Active = Active with { Occurrence = occurrence with
        {
            PinnedRule = occurrence.PinnedRule with { PublishedFlowVersionId = versionId },
            FlowDispatchDisposition = MonitoringFlowDispatchDisposition.Completed,
            FlowOutcome = new(runId, MonitoringFlowOutcomeKind.Succeeded, DateTimeOffset.UtcNow, "incident-created", receipt)
        } };
    }
    public Task<IReadOnlyList<MonitoringTenantDto>> GetTenantsAsync(CancellationToken token = default) =>
        Task.FromResult<IReadOnlyList<MonitoringTenantDto>>(AllowMonitoring ? [new(1, "SQL tenant"), new(2, "Other tenant")] : []);
    public Func<int, CancellationToken, Task<MonitoringPermissionsDto>>? ReadPermissions { get; set; }

    public Task<MonitoringPermissionsDto> GetPermissionsAsync(int tenantId, CancellationToken token = default) =>
        ReadPermissions?.Invoke(tenantId, token) ?? Task.FromResult(new MonitoringPermissionsDto(tenantId, true, true, true, true, true, true));
    private static readonly MetricCollectionStatus MetricStatus =
        new(false, null, null, null, null, null, 2, 1000, 10000, 0, 0, null, 0, 0, 0, null, null);
    public Task<MetricHistorySettings> GetMetricsSettingsAsync(int tenantId, Guid? agentId = null, CancellationToken token = default) =>
        Task.FromResult(new MetricHistorySettings(MetricHistoryPolicy.Default, MetricStatus, []));
    public Task<MetricCatalogue> GetMetricCatalogueAsync(int tenantId, Guid agentId, string? cursor = null, CancellationToken token = default) =>
        Task.FromResult(new MetricCatalogue([NetworkSeries(agentId)], null, MetricStatus, ClientOnline: false));
    public Task<MetricHistoryResponse> QueryMetricsAsync(int tenantId, Guid agentId, MetricHistoryRange range, CancellationToken token = default)
    {
        var shortPoint = new MetricHistoryStatistics(1, 512, range.FromUtc, 512, 512, 512, 60_000_000, "128000",
            null, null, MetricHistoryQuality.None, null);
        var middle = range.FromUtc + (range.ToExclusiveUtc - range.FromUtc) / 2;
        var longPoint = shortPoint with { Quality = MetricHistoryQuality.PartialCoverage | MetricHistoryQuality.Reset |
            MetricHistoryQuality.Missing | MetricHistoryQuality.Legacy | MetricHistoryQuality.Failed };
        return Task.FromResult(new MetricHistoryResponse(range.FromUtc, range.ToExclusiveUtc, 60, range.FromUtc.AddDays(-1),
            range.FromUtc.AddDays(-1), "available", MetricStatus,
            [new(NetworkSeries(agentId), shortPoint,
                [new(range.FromUtc, middle, shortPoint), new(middle, range.ToExclusiveUtc, longPoint)], [], false)]));
    }
    private static MetricSeriesDescription NetworkSeries(Guid agentId) =>
        new(1, agentId, MetricHistoryKind.NetworkRx, "eth0", "eth0", "B/s", DateTimeOffset.UtcNow.AddDays(-14),
            DateTimeOffset.UtcNow, MetricHistoryQuality.None, false);

    public MonitoringConfigurationDto Configuration(int tenantId)
    {
        if (ManagementDataset && tenantId == 1)
        {
            var groups = Enumerable.Range(0, 107).Select(index => _group with { GroupId = Guid.Parse($"{index + 1:x8}-1111-4111-8111-111111111111"), Name = $"Group {index:000}" }).ToImmutableArray();
            var rules = Enumerable.Range(0, 107).Select(index => _cpu with { RuleId = Guid.Parse($"{index + 1:x8}-2222-4222-8222-222222222222"), Name = $"Rule {index:000}" }).ToImmutableArray();
            var bypasses = Enumerable.Range(0, 107).Select(index => new MonitoringBypassDto(Guid.Parse($"{index + 1:x8}-3333-4333-8333-333333333333"), 1, null, null, null, Guid.Parse("44444444-4444-4444-8444-444444444444"), $"Maintenance {index:000}", DateTimeOffset.UtcNow.AddMinutes(-index), null)).ToImmutableArray();
            return new(1, _revision, rules, groups, bypasses, DateTimeOffset.UtcNow);
        }
        return new(tenantId, _revision, tenantId == 1 ? new[] { _cpu, _disk, _service }.Concat(_savedRules).ToImmutableArray() : [], tenantId == 1 ? [_group] : [], tenantId == 1 ? _bypasses : [], DateTimeOffset.UtcNow);
    }
    public Task<MonitoringConfigurationDto> GetConfigurationAsync(int tenantId, CancellationToken token = default)
    {
        if (tenantId == 1 && DelayedTenantOne is not null) { DelayedReadToken = token; return DelayedTenantOne.Task; }
        return Task.FromResult(Configuration(tenantId));
    }
    public Task<MonitoringSummaryDto> GetSummaryAsync(int tenantId, CancellationToken token = default) => Task.FromResult(
        PagingDataset && tenantId == 1 ? new MonitoringSummaryDto(tenantId, 200, 150, 0, 1, 0, 0, DateTimeOffset.UtcNow, 150) :
        new MonitoringSummaryDto(tenantId, 2, Active.Occurrence?.EndedAtUtc is null ? 1 : 0, 0, 1, 0, Active.Suppressed ? 1 : 0, DateTimeOffset.UtcNow, Active.Phase == MonitoringPhase.Firing ? 1 : 0));
    public Task<MonitoringSeriesPageDto> GetSeriesAsync(int tenantId, string? cursor = null, CancellationToken token = default) => Task.FromResult(new MonitoringSeriesPageDto(tenantId == 1 ? [Active,
        new(new(1, _disk.RuleId, Agent, "disk:/"), 1, 1, MonitoringPhase.Healthy, MonitoringEvidenceQuality.Unknown)] : [], null, tenantId == 1 ? [_estate[0]] : []));
    public async Task<MonitoringSeriesPageDto> GetSeriesAsync(MonitoringQueryDto query, string? cursor = null, CancellationToken token = default)
    {
        QueryReads.Add(query);
        var baseline = await GetSeriesAsync(query.TenantId, cursor, token);
        IEnumerable<MonitoringSeriesState> source = baseline.Items;
        if (PagingDataset && query.TenantId == 1)
        {
            source = Enumerable.Range(0, 200).Select(index => Active with
            {
                Series = Active.Series with { AgentId = PagingAgent, ResourceKey = $"disk:/backup/{index:000}" },
                Phase = index < 50 ? MonitoringPhase.Healthy : MonitoringPhase.Firing,
                EvidenceQuality = index == 50 ? MonitoringEvidenceQuality.Unknown : MonitoringEvidenceQuality.Fresh,
                Occurrence = index < 50 ? null : Active.Occurrence! with { OccurrenceId = Guid.Parse($"{index:x8}-0000-0000-0000-000000000000"), RaisedAtUtc = DateTimeOffset.Parse("2026-11-07T10:00:00Z") }
            });
        }
        var rows = source.Where(row => (query.View switch
        {
            MonitoringView.Firing => row.Phase == MonitoringPhase.Firing && row.Occurrence is { EndedAtUtc: null },
            MonitoringView.Active => row.Occurrence is { EndedAtUtc: null } || row.Phase == MonitoringPhase.Pending || row.EvidenceQuality == MonitoringEvidenceQuality.Unknown,
            MonitoringView.Unknown => row.EvidenceQuality == MonitoringEvidenceQuality.Unknown,
            MonitoringView.Pending => row.Phase == MonitoringPhase.Pending,
            MonitoringView.Suppressed => row.Suppressed,
            _ => true
        }) && (query.ClientId is null || row.Series.AgentId == query.ClientId) &&
            (query.Severity is null || row.Occurrence?.PinnedRule.Severity == query.Severity) &&
            (query.Text is null || row.Series.ResourceKey.Contains(query.Text, StringComparison.OrdinalIgnoreCase) || row.Occurrence?.PinnedRule.Name.Contains(query.Text, StringComparison.OrdinalIgnoreCase) == true) &&
            (query.FromUtc is null || row.Occurrence?.RaisedAtUtc >= query.FromUtc) && (query.ToExclusiveUtc is null || row.Occurrence?.RaisedAtUtc < query.ToExclusiveUtc)).ToArray();
        var offset = cursor is null ? 0 : int.Parse(cursor, System.Globalization.CultureInfo.InvariantCulture);
        var items = rows.Skip(offset).Take(query.MaximumCount).ToImmutableArray();
        var identities = PagingDataset && query.TenantId == 1 ? _estate.Where(identity => identity.AgentId == PagingAgent).ToImmutableArray() : baseline.ClientIdentities;
        return new(items, offset + items.Length < rows.Length ? (offset + items.Length).ToString() : null, identities, MatchingCount: rows.LongLength);
    }
    public Task<MonitoringEventPageDto> GetEventsAsync(MonitoringQueryDto query, string? cursor = null, CancellationToken token = default) => GetEventsAsync(query.TenantId, cursor, token);
    public Task<MonitoringEventPageDto> GetEventsAsync(int tenantId, string? cursor = null, CancellationToken token = default) => Task.FromResult(new MonitoringEventPageDto(tenantId == 1 ? _history : [], null, tenantId == 1 ? [_estate[0]] : []));
    public Task<MonitoringClientPageDto> GetClientsAsync(int tenantId, string? cursor = null, CancellationToken token = default) => SearchClientsAsync(tenantId, null, cursor, token);
    public Task<MonitoringClientPageDto> SearchClientsAsync(int tenantId, string? search, string? cursor = null, CancellationToken token = default)
    {
        var matched = tenantId == 1 ? _estate.Where(identity => string.IsNullOrWhiteSpace(search) || identity.DisplayName.Contains(search, StringComparison.OrdinalIgnoreCase) ||
            identity.Hostname?.Contains(search, StringComparison.OrdinalIgnoreCase) == true || identity.ReportedAddress?.Contains(search, StringComparison.OrdinalIgnoreCase) == true).ToArray() : [];
        var offset = cursor is null ? 0 : int.Parse(cursor, System.Globalization.CultureInfo.InvariantCulture);
        var items = matched.Skip(offset).Take(25).Select(identity => new MonitoringClientDto(identity.AgentId, identity.DisplayName,
            ClientServicePlatform.Windows, MonitoringTargetSupport.Supported, "fixture", identity)).ToImmutableArray();
        return Task.FromResult(new MonitoringClientPageDto(items, offset + items.Length < matched.Length ? (offset + items.Length).ToString(System.Globalization.CultureInfo.InvariantCulture) : null, matched.Length));
    }
    public Task<IReadOnlyList<MonitoringClientIdentityDto>> GetClientIdentitiesAsync(int tenantId, IReadOnlyCollection<Guid> ids, CancellationToken token = default) =>
        Task.FromResult<IReadOnlyList<MonitoringClientIdentityDto>>(tenantId == 1 ? _estate.Where(item => ids.Contains(item.AgentId)).ToArray() : []);
    public Task<IReadOnlyList<MonitoringPublishedFlowDto>> GetPublishedFlowsAsync(int tenantId, CancellationToken token = default) => Task.FromResult<IReadOnlyList<MonitoringPublishedFlowDto>>([new(FlowVersion, "Incident from alert", 1), new(SecondFlowVersion, "Incident from alert", 2)]);
    public Task<MonitoringTargetPreviewDto> PreviewTargetsAsync(int tenantId, MonitoringTargetPreviewRequest request, CancellationToken token = default) { PreviewCalls++; return Task.FromResult(new MonitoringTargetPreviewDto([Agent], _revision, [new(Agent, "SQL Server", MonitoringTargetSupport.Supported, "cpu_telemetry_available", Identity: _estate[0])], 1)); }
    public Task<MonitoringConfigurationDto> SaveRuleAsync(int tenantId, MonitoringRuleWriteDto request, CancellationToken token = default) {
        Writes++; LastRuleWrite = request;
        if (DelayedRuleSave is not null) return DelayedRuleSave.Task;
        if (!PersistRules) throw new HttpRequestException("Configuration conflict; edits retained.");
        _revision++;
        _savedRules = _savedRules.Where(rule => rule.RuleId != request.Rule.RuleId).Append(request.Rule).ToImmutableArray();
        return Task.FromResult(Configuration(tenantId));
    }
    public Task<MonitoringConfigurationDto> SaveGroupAsync(int tenantId, MonitoringGroupWriteDto request, CancellationToken token = default) { Writes++; _revision++; return Task.FromResult(Configuration(tenantId)); }
    public Task<MonitoringConfigurationDto> SaveBypassAsync(int tenantId, Guid bypassId, MonitoringBypassWriteDto request, CancellationToken token = default)
    {
        Writes++; _revision++; var bypass = new MonitoringBypassDto(bypassId, tenantId, request.RuleId, request.AgentId, request.ResourceKey, Guid.NewGuid(), request.Reason, DateTimeOffset.UtcNow, request.ExpiresAtUtc, request.GroupId);
        _bypasses = _bypasses.Add(bypass); Active = Active with { Suppressed = true, ApplicableBypassIds = [bypassId] }; return Task.FromResult(Configuration(tenantId));
    }
    public Task<MonitoringConfigurationDto> DeleteAsync(int tenantId, string collection, Guid entityId, MonitoringDeleteDto request, CancellationToken token = default) { Writes++; _revision++; return Task.FromResult(Configuration(tenantId)); }
    public Task AcknowledgeAsync(int tenantId, MonitoringSeriesState series, string reason, CancellationToken token = default)
    {
        if (Active.Occurrence?.OccurrenceId != series.Occurrence?.OccurrenceId || Active.Occurrence?.EndedAtUtc is not null)
            throw new HttpRequestException("Occurrence changed; review current state.");
        if (Active.Occurrence?.AcknowledgedAtUtc is not null) return Task.CompletedTask;
        Writes++; var now = DateTimeOffset.UtcNow; var actor = Guid.Parse("aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa");
        Active = Active with { StateRevision = Active.StateRevision + 1, OperatorRevision = Active.OperatorRevision + 1,
            Occurrence = Active.Occurrence! with { AcknowledgedAtUtc = now, AcknowledgedBy = actor, ClientIdentity = _estate[0] } };
        _history = _history.Add(new(Guid.NewGuid(), MonitoringEventKind.AlertAcknowledged, Active.Series, Active.Occurrence.OccurrenceId,
            now, _cpu, Active.LatestEvidence!, Reason: reason, OperatorId: actor, OperatorDisplayName: "Beta operator", ClientIdentity: _estate[0]));
        return Task.CompletedTask;
    }
    public Task ClearAsync(int tenantId, MonitoringSeriesState series, string reason, CancellationToken token = default)
    {
        Writes++; var now = DateTimeOffset.UtcNow; var occurrence = Active.Occurrence! with { EndedAtUtc = now, ClosureDisposition = MonitoringClosureDisposition.ManuallyCleared };
        _history = _history.Add(new(Guid.NewGuid(), MonitoringEventKind.AlertCleared, Active.Series, occurrence.OccurrenceId, now, _cpu, Active.LatestEvidence!, MonitoringClosureDisposition.ManuallyCleared, reason, Guid.Parse("aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa"), "Beta operator", _estate[0]));
        Active = Active with { Phase = MonitoringPhase.Cleared, Occurrence = occurrence }; return Task.CompletedTask;
    }
}
