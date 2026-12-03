using System.Net;
using System.Net.Http.Json;
using Bunit;
using Microsoft.Extensions.DependencyInjection;
using MudBlazor;
using MudBlazor.Services;
using NetRatel.Shared.Contracts.RemoteSupport;
using NetRatel.Web.Components.Dialogs;
using NetRatel.Web.Services.RemoteSupport;
using Xunit;

namespace NetRatel.Web.ComponentTests;

public sealed class RemoteSupportV3DialogTests : AsyncBunitContext
{
    public RemoteSupportV3DialogTests()
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        Services.AddMudServices(options => options.PopoverOptions.CheckForPopoverProvider = false);
        Services.AddSingleton<IHttpClientFactory, InventoryClientFactory>();
        Services.AddScoped<RemoteSupportV3ApiService>();
    }

    [Fact]
    public async Task Compact_request_shows_identity_and_requires_a_target_and_reason()
    {
        var provider = Render<MudDialogProvider>();
        await provider.InvokeAsync(() => Services.GetRequiredService<IDialogService>().ShowAsync<RemoteSupportV3Dialog>(
            "Remote Support", new DialogParameters<RemoteSupportV3Dialog>
            {
                { dialog => dialog.TenantId, 7 },
                { dialog => dialog.AgentId, Guid.NewGuid() },
                { dialog => dialog.HostLabel, "Fixture desktop" },
                { dialog => dialog.TenantLabel, "Fixture tenant" }
            }, RemoteSupportDialogLauncher.CreateOptions()));

        provider.WaitForAssertion(() =>
        {
            Assert.Contains("Fixture desktop", provider.Find(".support-identity").TextContent);
            Assert.Contains("Fixture tenant", provider.Find(".support-identity").TextContent);
            Assert.Single(provider.FindAll(".mud-dialog-width-sm"));
            Assert.Single(provider.FindAll("button[aria-label='Refresh Windows sessions']"));
            Assert.True(provider.Find("[data-test='request-support-view']").HasAttribute("disabled"));
            Assert.Empty(provider.FindAll("[data-support-metric]"));
        });
        await provider.InvokeAsync(() => provider.FindComponent<MudSelect<int>>().Instance.ValueChanged.InvokeAsync(2));
        Assert.True(provider.Find("[data-test='request-support-view']").HasAttribute("disabled"));
        await provider.InvokeAsync(() => provider.FindComponent<MudTextField<string>>().Instance.ValueChanged.InvokeAsync("Check the display"));
        Assert.False(provider.Find("[data-test='request-support-view']").HasAttribute("disabled"));
    }

    [Fact]
    public async Task View_only_session_shows_the_server_control_blocker_instead_of_hiding_the_action()
    {
        var provider = Render<MudDialogProvider>();
        await provider.InvokeAsync(() => Services.GetRequiredService<IDialogService>().ShowAsync<RemoteSupportV3Dialog>(
            "Remote Support", new DialogParameters<RemoteSupportV3Dialog>
            {
                { dialog => dialog.TenantId, 7 },
                { dialog => dialog.AgentId, Guid.NewGuid() },
                { dialog => dialog.HostLabel, "Fixture desktop" },
                { dialog => dialog.ResumeViewerInstance, Guid.NewGuid() },
                { dialog => dialog.ResumeSession, new RemoteSupportV3SessionView(Guid.NewGuid(), "Viewing", null,
                    DateTimeOffset.UtcNow.AddMinutes(10), DateTimeOffset.UtcNow)
                    { ControlUnavailableReason = RemoteSupportV3Readiness.ControlTenantDisabled } }
            }, RemoteSupportDialogLauncher.CreateOptions()));

        provider.WaitForAssertion(() =>
        {
            var action = provider.Find("[aria-label='Viewer controls'] [data-support-control]");
            Assert.Equal("Request control", action.TextContent);
            Assert.True(action.HasAttribute("disabled"));
            var status = provider.Find($"#{action.GetAttribute("aria-describedby")}");
            Assert.Equal(RemoteSupportV3Readiness.ControlTenantDisabled, status.GetAttribute("data-control-readiness"));
            Assert.Contains("tenant or device", status.TextContent);
        });
    }

    private sealed class InventoryClientFactory : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(new Inventory()) { BaseAddress = new Uri("https://netratel.example") };

        private sealed class Inventory : HttpMessageHandler
        {
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                if (request.RequestUri!.AbsolutePath.EndsWith("/events", StringComparison.Ordinal))
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(string.Empty) });
                Assert.EndsWith("/inventory", request.RequestUri!.AbsolutePath);
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = JsonContent.Create(new RemoteSupportV3InventoryResponse(true, null, 4, [new(2, "Synthetic Windows session")]))
                });
            }
        }
    }
}
