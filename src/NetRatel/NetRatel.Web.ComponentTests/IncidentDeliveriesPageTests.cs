using System.Net.Http.Json;
using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using MudBlazor.Services;
using NetRatel.Shared.Contracts.Flows;
using NetRatel.Shared.Contracts.RatelDesk;
using NetRatel.Web.Components.Pages.Flows;
using NetRatel.Web.Services.Flows;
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

    private sealed class DeliveryTransport : HttpMessageHandler, IHttpClientFactory
    {
        public HttpMethod? ProbeMethod { get; private set; }
        public HttpClient CreateClient(string name) => new(this, disposeHandler: false) { BaseAddress = new("https://lab.example") };

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("/health", StringComparison.Ordinal))
                return Task.FromResult(new HttpResponseMessage { Content = JsonContent.Create(new IncidentDeliveryHealthDto(
                    1, 0, 0, 0, null, null, null, null, 0, [])) });
            if (request.RequestUri.AbsolutePath.EndsWith("/verification", StringComparison.Ordinal))
            {
                ProbeMethod = request.Method;
                return Task.FromResult(new HttpResponseMessage { Content = JsonContent.Create(new RatelDeskConnectionTestResult(
                    RatelDeskConnectionTestStatus.MappingValidated, "receiver-mapping-verified")) });
            }
            var row = new IncidentDeliveryRowDto(new(Guid.NewGuid(), Guid.NewGuid()), Guid.NewGuid(), "Disk warning",
                Guid.NewGuid(), 1, Guid.NewGuid(), 6, 9, Guid.NewGuid(), Guid.NewGuid(), null, null, null, "Lab disk",
                null, null, Guid.NewGuid(), 1, "Lab connector", 2, "receiver-ready", null, null, FlowActionStatus.Failed,
                "connector-disabled", "Connector disabled", 0, null, DateTimeOffset.UtcNow, false, null, null, null);
            return Task.FromResult(new HttpResponseMessage { Content = JsonContent.Create(new IncidentDeliveryPageDto([row], 1, 0, 20, false, false)) });
        }
    }
}
