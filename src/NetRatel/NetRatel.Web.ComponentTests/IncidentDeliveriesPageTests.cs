using System.Net.Http.Json;
using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using MudBlazor;
using MudBlazor.Services;
using NetRatel.Shared.Contracts.Flows;
using NetRatel.Shared.Contracts.RatelDesk;
using NetRatel.Web.Components.Pages.Flows;
using NetRatel.Web.Services.Flows;
using NetRatel.Web.Services.Monitoring;
using Xunit;

namespace NetRatel.Web.ComponentTests;

public sealed class IncidentDeliveriesPageTests : AsyncBunitContext
{
    [Fact]
    public async Task Historical_and_active_versions_render_with_their_numbers()
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        Services.AddSingleton<IFlowApiService>(new FakeFlowApi());
        Services.AddSingleton<IHttpClientFactory>(new DeliveryTransport());
        Services.AddMudServices(options => options.PopoverOptions.CheckForPopoverProvider = false);

        Services.GetRequiredService<NavigationManager>().NavigateTo("/flows/incident-deliveries?tenantId=17");
        var page = Render<IncidentDeliveriesPage>();

        await page.WaitForAssertionAsync(() => Assert.Contains(page.FindAll(".delivery-sub"), item =>
            item.TextContent.Contains("Published v1 · current v6", StringComparison.Ordinal)));
        Assert.DoesNotContain("v@context", page.Markup);
        Assert.Equal("/monitoring?tenantId=17&alert=12345678-1234-1234-1234-123456789abc&clientId=87654321-1234-1234-1234-123456789abc",
            page.Find("a[href^='/monitoring?']").GetAttribute("href"));
    }

    [Fact]
    public async Task Review_shows_the_delivery_time_and_blocking_reason_without_enabling_confirmation()
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        Services.AddSingleton<IFlowApiService>(new FakeFlowApi());
        Services.AddSingleton<IHttpClientFactory>(new DeliveryTransport());
        Services.AddMudServices(options => options.PopoverOptions.CheckForPopoverProvider = false);
        var dialogs = Render<MudDialogProvider>();
        var page = Render<IncidentDeliveriesPage>();

        await page.WaitForAssertionAsync(() => Assert.Contains("Created 08 Dec 2026 09:01:02 UTC", page.Markup));
        await page.Find("[aria-label='Discard delivery']").ClickAsync(new MouseEventArgs());
        await dialogs.WaitForAssertionAsync(() => Assert.Contains("Audit reason", dialogs.Markup));
        await dialogs.Find("input").InputAsync(new ChangeEventArgs { Value = "Resolve the reviewed failure" });
        await dialogs.FindAll("button").Single(button => button.TextContent.Trim() == "Preview").ClickAsync(new MouseEventArgs());
        await dialogs.WaitForAssertionAsync(() =>
        {
            Assert.Contains("Delivery already resolved by another operator", dialogs.Markup);
            Assert.Contains("Confirm is unavailable", dialogs.Markup);
            Assert.True(dialogs.FindAll("button").Single(button => button.TextContent.Trim() == "Confirm").HasAttribute("disabled"));
        });
    }

    [Fact]
    public async Task Evidence_and_blocked_route_counts_use_compact_controls()
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        Services.AddSingleton<IFlowApiService>(new FakeFlowApi());
        Services.AddSingleton<IHttpClientFactory>(new DeliveryTransport());
        Services.AddSingleton<IMonitoringApiService>(new MonitoringTestApi());
        Services.AddMudServices(options => options.PopoverOptions.CheckForPopoverProvider = false);
        var dialogs = Render<MudDialogProvider>();
        var page = Render<IncidentDeliveriesPage>();

        await page.WaitForAssertionAsync(() =>
        {
            var chips = page.Find("[data-testid=delivery-evidence]");
            Assert.Equal(3, chips.QuerySelectorAll(".mud-chip").Length);
            Assert.Contains("Last successful delivery", chips.TextContent);
            Assert.Contains("Last verified receipt", chips.TextContent);
            Assert.Contains("Last connector verification", chips.TextContent);
            Assert.Contains(chips.QuerySelectorAll("[tabindex='0']"), item =>
                item.GetAttribute("title") == "08 Dec 2026 08:09:10 UTC");
            Assert.Empty(chips.QuerySelectorAll("details"));
            Assert.Contains("1 blocked route", page.Markup);
            Assert.DoesNotContain("Sustained CPU", page.Markup);
        });
        await page.Find("[data-testid=review-incident-routes]").ClickAsync(new MouseEventArgs());
        await dialogs.WaitForAssertionAsync(() =>
        {
            Assert.Contains("Sustained CPU", dialogs.Markup);
            Assert.Contains("Synthetic monitoring flow", dialogs.Markup);
            Assert.Contains("Lab connector", dialogs.Markup);
            Assert.Contains("Proposed repair", dialogs.Markup);
        });
    }

    [Fact]
    public async Task Connector_probe_uses_the_read_only_endpoint_and_displays_its_result()
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        var transport = new DeliveryTransport();
        Services.AddSingleton<IFlowApiService>(new FakeFlowApi());
        Services.AddSingleton<IHttpClientFactory>(transport);
        Services.AddMudServices(options => options.PopoverOptions.CheckForPopoverProvider = false);
        var page = Render<IncidentDeliveriesPage>();

        await page.WaitForAssertionAsync(() => Assert.Single(page.FindAll("[aria-label='Probe current connector']")));
        await page.Find("[aria-label='Probe current connector']").ClickAsync(new MouseEventArgs());

        Assert.Equal(HttpMethod.Get, transport.ProbeMethod);
        await page.WaitForAssertionAsync(() => Assert.Contains("receiver-mapping-verified", page.Markup));
    }

    [Theory]
    [InlineData(System.Net.HttpStatusCode.Forbidden)]
    [InlineData(System.Net.HttpStatusCode.Unauthorized)]
    public async Task A_denied_refresh_removes_deliveries_health_and_details_until_a_new_read_succeeds(System.Net.HttpStatusCode denial)
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        var transport = new DeliveryTransport();
        Services.AddSingleton<IFlowApiService>(new FakeFlowApi());
        Services.AddSingleton<IHttpClientFactory>(transport);
        Services.AddMudServices(options => options.PopoverOptions.CheckForPopoverProvider = false);
        var dialogs = Render<MudDialogProvider>();
        var page = Render<IncidentDeliveriesPage>();
        const string link = "a[href^='/monitoring?']";
        const string health = "[aria-label='Tenant incident delivery health']";
        const string refresh = "[aria-label='Refresh deliveries']";
        await page.WaitForAssertionAsync(() => Assert.Single(page.FindAll(link)));
        Assert.Single(page.FindAll(health));
        await page.Find("input[aria-label^='Select Disk warning']").ChangeAsync(new ChangeEventArgs { Value = true });
        await page.Find("[aria-label='View failure and audit']").ClickAsync(new MouseEventArgs());
        await dialogs.WaitForAssertionAsync(() => Assert.Contains("Incident delivery details", dialogs.Markup));

        transport.ListError = denial;
        await page.Find(refresh).ClickAsync(new MouseEventArgs());
        await page.WaitForAssertionAsync(() => Assert.Contains("You do not have access", page.Markup));
        Assert.Empty(page.FindAll(link));
        Assert.Empty(page.FindAll(health));
        Assert.DoesNotContain("Disk warning", page.Markup);
        await dialogs.WaitForAssertionAsync(() => Assert.DoesNotContain("Incident delivery details", dialogs.Markup));

        transport.ListError = null;
        await page.Find(refresh).ClickAsync(new MouseEventArgs());
        await page.WaitForAssertionAsync(() => Assert.Single(page.FindAll(link)));
        Assert.Single(page.FindAll(health));
        Assert.False(page.Find("input[aria-label^='Select Disk warning']").HasAttribute("checked"));
        Assert.DoesNotContain("You do not have access", page.Markup);
    }

    private sealed class DeliveryTransport : HttpMessageHandler, IHttpClientFactory
    {
        private readonly IncidentDeliveryId _id = new(Guid.NewGuid(), Guid.NewGuid());
        public System.Net.HttpStatusCode? ListError { get; set; }
        public HttpMethod? ProbeMethod { get; private set; }
        public HttpClient CreateClient(string name) => new(this, disposeHandler: false) { BaseAddress = new("https://lab.example") };

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("/health", StringComparison.Ordinal))
            {
                var at = new DateTimeOffset(2026, 12, 8, 8, 9, 10, TimeSpan.Zero);
                var blocked = new MonitoringIncidentRouteIssueDto(Guid.NewGuid(), "Sustained CPU", Guid.NewGuid(), Guid.NewGuid(),
                    1, Guid.NewGuid(), "connector-revision-unavailable") { FlowName = "Synthetic monitoring flow", ConnectorName = "Lab connector" };
                return Task.FromResult(new HttpResponseMessage { Content = JsonContent.Create(new IncidentDeliveryHealthDto(
                    1, 0, 0, 0, null, at, at, at, 1, [blocked])) });
            }
            if (request.RequestUri.AbsolutePath.EndsWith("/verification", StringComparison.Ordinal))
            {
                ProbeMethod = request.Method;
                return Task.FromResult(new HttpResponseMessage { Content = JsonContent.Create(new RatelDeskConnectionTestResult(
                    RatelDeskConnectionTestStatus.MappingValidated, "receiver-mapping-verified")) });
            }
            if (request.RequestUri.AbsolutePath.EndsWith("/preview", StringComparison.Ordinal))
            {
                var blocked = new IncidentDeliveryItemOutcome(_id, false, "delivery-resolved", "Delivery already resolved by another operator");
                return Task.FromResult(new HttpResponseMessage { Content = JsonContent.Create(new[] { blocked }) });
            }
            var row = new IncidentDeliveryRowDto(_id, Guid.NewGuid(), "Disk warning",
                Guid.NewGuid(), 1, Guid.NewGuid(), 6, 9, Guid.NewGuid(), Guid.Parse("12345678-1234-1234-1234-123456789abc"),
                null, Guid.Parse("87654321-1234-1234-1234-123456789abc"), null, "Lab disk",
                null, null, Guid.NewGuid(), 1, "Lab connector", 2, "receiver-ready", null, null, FlowActionStatus.Failed,
                "connector-disabled", "Connector disabled", 0, null, new DateTimeOffset(2026, 12, 8, 9, 1, 2, TimeSpan.Zero), false, null, null, null);
            if (request.RequestUri.AbsolutePath.EndsWith($"/{_id.ActionId:D}", StringComparison.Ordinal))
                return Task.FromResult(new HttpResponseMessage { Content = JsonContent.Create(new IncidentDeliveryDetailsDto(row, [])) });
            if (ListError is { } status) return Task.FromResult(new HttpResponseMessage(status));
            return Task.FromResult(new HttpResponseMessage { Content = JsonContent.Create(new IncidentDeliveryPageDto([row], 1, 0, 20, true, false)) });
        }
    }
}
