using System.Net;
using System.Net.Http.Json;
using Bunit;
using Microsoft.Extensions.DependencyInjection;
using MudBlazor;
using MudBlazor.Services;
using NetRatel.Shared.Contracts.RemoteSupport;
using NetRatel.Web.Components.Dialogs;
using NetRatel.Web.Services.Access;
using NetRatel.Web.Services.RemoteSupport;
using Xunit;

namespace NetRatel.Web.ComponentTests;

public sealed class RemoteSupportV3DialogTests : AsyncBunitContext
{
    private readonly InventoryClientFactory _clients = new();

    public RemoteSupportV3DialogTests()
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        Services.AddMudServices(options => options.PopoverOptions.CheckForPopoverProvider = false);
        Services.AddSingleton<IHttpClientFactory>(_clients);
        Services.AddScoped<IAccessAdministrationApiService, AccessAdministrationApiService>();
        Services.AddScoped<RemoteSupportV3ApiService>();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Policy_blocker_links_the_instance_administrator_to_the_exact_device(bool isAdministrator)
    {
        _clients.TargetId = Guid.NewGuid();
        _clients.IsAdministrator = isAdministrator;
        var provider = Render<MudDialogProvider>();
        await provider.InvokeAsync(() => Services.GetRequiredService<IDialogService>().ShowAsync<RemoteSupportV3Dialog>(
            "Remote Support", new DialogParameters<RemoteSupportV3Dialog>
            {
                { dialog => dialog.TenantId, 7 },
                { dialog => dialog.AgentId, _clients.TargetId },
                { dialog => dialog.HostLabel, "Fixture desktop" }
            }, RemoteSupportDialogLauncher.CreateOptions()));

        provider.WaitForAssertion(() => Assert.Single(provider.FindAll($"[data-readiness='{RemoteSupportV3Readiness.ViewPolicyDisabled}']")));
        var button = provider.FindAll("button").SingleOrDefault(button => button.TextContent.Trim() == "Open Remote Support settings");
        if (!isAdministrator)
        {
            Assert.Null(button);
            return;
        }

        Assert.NotNull(button);
        await button.ClickAsync(new Microsoft.AspNetCore.Components.Web.MouseEventArgs());
        provider.WaitForAssertion(() =>
        {
            Assert.NotNull(provider.FindComponent<RemoteSupportSettingsEditor>());
            Assert.Contains("Fixture managed device", provider.Markup);
            Assert.Contains("Effective access is Disabled", provider.Markup);
            Assert.DoesNotContain("Find a device", provider.Markup);
        });

        await provider.InvokeAsync(() => provider.FindComponent<MudSelect<RemoteSupportAccessMode?>>().Instance.ValueChanged
            .InvokeAsync(RemoteSupportAccessMode.AttendedControl));
        await provider.FindAll("button").Single(button => button.TextContent.Trim() == "Save device access")
            .ClickAsync(new Microsoft.AspNetCore.Components.Web.MouseEventArgs());
        provider.WaitForAssertion(() =>
        {
            Assert.Equal(new(_clients.TargetId, RemoteSupportAccessMode.AttendedControl, null), _clients.Update);
            Assert.Contains("Effective access is View and request control", provider.Markup);
            Assert.Single(provider.FindAll("[data-test='request-support-view']"));
        });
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
        public Guid TargetId { get; set; }
        public bool IsAdministrator { get; set; }
        public UpdateRemoteSupportSettings? Update { get; private set; }
        public HttpClient CreateClient(string name) => new(new Inventory(this)) { BaseAddress = new Uri("https://netratel.example") };

        private sealed class Inventory(InventoryClientFactory state) : HttpMessageHandler
        {
            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                var uri = request.RequestUri!;
                if (uri.AbsolutePath.EndsWith("/events", StringComparison.Ordinal))
                    return new(HttpStatusCode.OK) { Content = new StringContent(string.Empty) };
                if (uri.AbsolutePath == "/api/v2/access/self")
                    return Json(new EffectiveAccessSummaryDto("operator", state.IsAdministrator, []));
                if (uri.AbsolutePath == "/api/v2/tenants/7/remote-support/settings")
                {
                    if (request.Method == HttpMethod.Put)
                    {
                        state.Update = await request.Content!.ReadFromJsonAsync<UpdateRemoteSupportSettings>(cancellationToken);
                        return new(HttpStatusCode.NoContent);
                    }

                    Assert.Equal($"?agentId={state.TargetId:D}", uri.Query);
                    var mode = state.Update?.Mode;
                    return Json(new RemoteSupportSettings(RemoteSupportAccessMode.SelectedDevicesOnly, true, true,
                        [new(state.TargetId, "Fixture managed device", mode, mode ?? RemoteSupportAccessMode.Disabled)]));
                }

                Assert.EndsWith("/inventory", uri.AbsolutePath);
                return state.TargetId != Guid.Empty && state.Update is null
                    ? Json(new RemoteSupportV3InventoryResponse(false, RemoteSupportV3Readiness.ViewPolicyDisabled, 0, []))
                    : Json(new RemoteSupportV3InventoryResponse(true, null, 4, [new(2, "Synthetic Windows session")]));
            }

            private static HttpResponseMessage Json<T>(T body) => new(HttpStatusCode.OK) { Content = JsonContent.Create(body) };
        }
    }
}
