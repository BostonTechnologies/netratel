using Bunit;
using Bunit.TestDoubles;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using MudBlazor.Services;
using NetRatel.Shared.Contracts;
using NetRatel.Web.Components.Pages.Clients;
using NetRatel.Web.Services.Clients;
using NetRatel.Web.Models.Clients;
using NetRatel.Web.Services.Telemetry;
using NetRatel.Web.Services.FileSystem;
using NetRatel.Web.Components.Dialogs;
using MudBlazor;
using Xunit;

namespace NetRatel.Web.ComponentTests;

public sealed class ClientCardGridTests : AsyncBunitContext
{
    private static readonly Guid AgentId = Guid.Parse("4886c6c0-e486-4f59-a006-40e4043a4a46");

    public ClientCardGridTests()
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        Services.AddMudServices(options => options.PopoverOptions.CheckForPopoverProvider = false);
        Services.AddLogging();
        Services.AddSingleton<IHttpClientFactory, EmptyHttpClientFactory>();
        Services.AddScoped<GatewayClientActionApiService>();
    }

    [Fact]
    public void Renders_Canonical_V2_Actions_And_Reported_Terminal_Inventory()
    {
        var popoverProvider = Render<MudBlazor.MudPopoverProvider>();
        var cut = RenderGrid(online: true, capabilities: ["terminal-gateway", "file-gateway", "remote-support-gateway"],
            terminal: new GatewayTerminalCapabilityDto(true, ["pwsh", "powershell", "bash", "sh", "zsh", "cmd"], true, null, DateTimeOffset.UtcNow));

        cut.Find("button[aria-label='Open terminal']").Click();
        popoverProvider.WaitForAssertion(() =>
        {
            foreach (var shell in new[] { "PowerShell 7", "Windows PowerShell", "Bash", "Shell", "Zsh", "Command Prompt" })
            {
                popoverProvider.Markup.Should().Contain(shell);
            }
        });
        cut.Find("button[aria-label='Open file browser']").Should().NotBeNull();
        cut.Find("button[aria-label='Open remote support']").Should().NotBeNull();
        cut.Find("button[aria-label='Copy host']").Should().NotBeNull();
        cut.Find("button[aria-label='Open client services']").Should().NotBeNull();
        cut.FindAll("button[aria-label='Ping client']").Should().BeEmpty();
        cut.FindAll(".client-card").Should().ContainSingle();
        var card = cut.Find("[data-testid='client-card']");
        card.GetAttribute("data-agent-id").Should().Be(AgentId.ToString("D"));
        card.GetAttribute("data-tenant-id").Should().Be("3");
        cut.Find(".client-meta-grid").TextContent.Should().Contain("Last heartbeat");
        cut.Find(".client-connectivity-row").TextContent.Should().Contain("IP Address");
        cut.Find(".client-connectivity-row").TextContent.Should().Contain("Network");
        cut.Find(".telemetry-split-grid").Should().NotBeNull();
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public void Disables_Terminal_When_Offline_Or_Capability_Is_Absent(bool online, bool hasCapability)
    {
        var capabilities = hasCapability ? new[] { "terminal-gateway" } : Array.Empty<string>();
        var cut = RenderGrid(online, capabilities, new GatewayTerminalCapabilityDto(true, ["bash"], true, null, DateTimeOffset.UtcNow));

        cut.Find("button[aria-label='Open terminal']").HasAttribute("disabled").Should().BeTrue();
        cut.Find("button[aria-label='Open client services']").HasAttribute("disabled").Should().BeFalse();
    }

    [Fact]
    public void OnlineWindowsCardOpensTheAttendedSupportDialogWithoutLegacyCapability()
    {
        ComponentFactories.AddStub<RemoteSupportV3Dialog>();
        var provider = Render<MudDialogProvider>();
        var cut = RenderGrid(true, [], new GatewayTerminalCapabilityDto(false, [], false, null, DateTimeOffset.UtcNow), "Win32NT");
        var support = cut.Find("button[aria-label='Open remote support']");
        support.HasAttribute("disabled").Should().BeFalse();
        support.Click();
        provider.WaitForAssertion(() =>
        {
            var parameters = provider.FindComponent<Stub<RemoteSupportV3Dialog>>().Instance.Parameters;
            parameters.Get(dialog => dialog.TenantId).Should().Be(3);
            parameters.Get(dialog => dialog.AgentId).Should().Be(AgentId);
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OneFolderButtonAlwaysOffersExplicitChoicesAndLaunchesTheExactCapturedClientOnce(bool full)
    {
        AddAuthorization().SetAuthorized("synthetic-operator");
        Services.AddScoped<ExplorerPreferenceService>();
        JSInterop.Setup<string?>("netratelExplorer.get", _ => true).SetResult("full");
        ComponentFactories.AddStub<FullFileExplorerDialog>();
        ComponentFactories.AddStub<ClientFileSystemViewer>();
        var dialogs = Services.GetRequiredService<IDialogService>();
        var launches = new List<IDialogReference>();
        dialogs.DialogInstanceAddedAsync += reference => { launches.Add(reference); return Task.CompletedTask; };
        var popovers = Render<MudPopoverProvider>();
        var provider = Render<MudDialogProvider>();
        var cut = RenderGrid(true, ["file-gateway"], new GatewayTerminalCapabilityDto(false, [], false, null, DateTimeOffset.UtcNow));
        cut.FindAll("button[aria-label='Open file browser']").Should().ContainSingle();
        cut.FindAll("button[aria-label='Choose file explorer']").Should().BeEmpty();
        cut.Find("button[aria-label='Open file browser']").Click();
        launches.Should().BeEmpty();
        JSInterop.Invocations.Should().NotContain(invocation => invocation.Identifier == "netratelExplorer.get");
        cut.Find("button[aria-label='Open file browser']").GetAttribute("aria-expanded").Should().Be("true");
        popovers.WaitForAssertion(() => popovers.FindAll(".mud-menu-item").Select(item => item.TextContent.Trim())
            .Should().Equal("Basic Explorer", "Full Explorer"));
        popovers.FindAll(".mud-menu-item").Single(item => item.TextContent.Trim() == (full ? "Full Explorer" : "Basic Explorer")).Click();
        provider.WaitForAssertion(() => launches.Should().ContainSingle());
        if (full)
        {
            var parameters = provider.FindComponent<Stub<FullFileExplorerDialog>>().Instance.Parameters;
            parameters.Get(component => component.TenantId).Should().Be(3);
            parameters.Get(component => component.AgentId).Should().Be(AgentId);
            parameters.Get(component => component.InitialPath).Should().BeNull();
        }
        else
        {
            var parameters = provider.FindComponent<Stub<ClientFileSystemViewer>>().Instance.Parameters;
            parameters.Get(component => component.TenantId).Should().Be(3);
            parameters.Get(component => component.AgentId).Should().Be(AgentId);
            parameters.Get(component => component.InitialPath).Should().BeNull();
        }
        JSInterop.Invocations.Should().Contain(invocation => invocation.Identifier == "netratelExplorer.set" &&
            invocation.Arguments.Last()!.ToString() == (full ? "full" : "basic"));
        await cut.InvokeAsync(() => launches.Single().Close());
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public void SoleFolderActivatorRemainsDisabledWithoutNativeAvailability(bool online, bool capability)
    {
        var cut = RenderGrid(online, capability ? ["file-gateway"] : [], new GatewayTerminalCapabilityDto(false, [], false, null, DateTimeOffset.UtcNow));
        cut.FindAll("button[aria-label='Open file browser']").Should().ContainSingle().Which.HasAttribute("disabled").Should().BeTrue();
        cut.FindAll("button[aria-label='Choose file explorer']").Should().BeEmpty();
    }

    [Fact]
    public void Table_Services_Remain_Viewable_Offline_And_Automatic_Latency_Remains_Present()
    {
        var cut = Render<ClientGridView>(parameters => parameters.Add(component => component.Clients,
            [new ClientPresentationModel(3, AgentId, "offline", "offline", "Tenant", "Linux", "x64", false, true,
                DateTimeOffset.UtcNow, "fixture", [], null, null, LatencyMilliseconds: 12,
                LatencyMeasuredAtUtc: DateTimeOffset.UtcNow, LatencyExpiresAtUtc: DateTimeOffset.UtcNow.AddMinutes(1))]));
        cut.Find("button[aria-label='Open client services']").HasAttribute("disabled").Should().BeFalse();
        cut.Find("button[aria-label='Open telemetry']").HasAttribute("disabled").Should().BeFalse();
        cut.FindAll("button[aria-label='Ping client']").Should().BeEmpty();
        cut.Find("[data-testid='client-latency']").Should().NotBeNull();
    }

    [Fact]
    public async Task Offline_card_without_a_live_sample_opens_the_captured_telemetry_scope()
    {
        ComponentFactories.AddStub<GatewayTelemetryDialog>();
        var dialogs = Render<MudDialogProvider>();
        var client = new ClientPresentationModel(3, AgentId, "example workstation", "example-workstation",
            "Example estate", "Linux", "x64", false, true, null, null, [], null, null);
        var cards = Render<ClientCardGrid>(parameters => parameters.Add(component => component.Clients, [client]));
        await cards.Find("button[aria-label='Open telemetry dashboard']").ClickAsync(new());
        var launch = dialogs.FindComponent<Stub<GatewayTelemetryDialog>>().Instance.Parameters;
        cards.Render(parameters => parameters.Add(component => component.Clients,
            [client with { TenantId = 9, AgentId = Guid.NewGuid() }]));
        Assert.Equal(3, launch.Get(dialog => dialog.TenantId));
        Assert.Equal(AgentId, launch.Get(dialog => dialog.AgentId));
        Assert.Null(launch.Get(dialog => dialog.InitialSnapshot));
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData(" HV01 ", false)]
    [InlineData("Dispatch Server", true)]
    public void Card_renders_hostname_once_and_only_a_distinct_friendly_name(string? friendlyName, bool showFriendlyName)
    {
        var client = new ClientPresentationModel(3, AgentId, friendlyName ?? "hv01", "hv01", "Tenant", "Linux", "x64",
            false, true, null, null, [], null, null, ReportedAddress: "192.0.2.17", Tags: ["Prod", "Factory1"], FriendlyName: friendlyName);
        var cut = Render<ClientCardGrid>(parameters => parameters.Add(component => component.Clients, [client]));

        cut.Find(".client-header-content").TextContent.Split("hv01", StringSplitOptions.None).Should().HaveCount(2);
        cut.FindAll(".client-friendly-name").Should().HaveCount(showFriendlyName ? 1 : 0);
        cut.Find(".client-tags").TextContent.Should().Contain("Prod").And.Contain("Factory1");
        cut.Find("[data-testid='client-ip-address']").TextContent.Should().Be("192.0.2.17");
        cut.FindAll("button[aria-label='Edit client']").Should().BeEmpty();
        cut.FindAll("button[aria-label='Remove client']").Should().BeEmpty();
    }

    [Fact]
    public void Table_shows_edit_and_remove_for_an_offline_manager_and_does_not_duplicate_an_unlabelled_host()
    {
        ClientPresentationModel? removed = null;
        var client = new ClientPresentationModel(3, AgentId, "hv01", "hv01", "Tenant", "Linux", "x64",
            false, true, null, null, [], null, null, ReportedAddress: "2001:db8::17", CanManage: true);
        var cut = Render<ClientGridView>(parameters => parameters.Add(component => component.Clients, [client])
            .Add(component => component.RemoveRequested, (ClientPresentationModel selected) => removed = selected));

        cut.Find("tbody").TextContent.Split("hv01", StringSplitOptions.None).Should().HaveCount(2);
        cut.Find("button[aria-label='Edit client']").HasAttribute("disabled").Should().BeFalse();
        cut.Find("button[aria-label='Remove client']").Click();
        removed.Should().BeSameAs(client);
        cut.Find("[data-testid='client-ip-address']").TextContent.Should().Be("2001:db8::17");
    }

    private IRenderedComponent<ClientCardGrid> RenderGrid(bool online, IReadOnlyList<string> capabilities, GatewayTerminalCapabilityDto terminal,
        string operatingSystem = "Linux") =>
        Render<ClientCardGrid>(parameters => parameters
            .Add(component => component.Clients,
            [new ClientPresentationModel(3, AgentId, "gateway-agent-01", "gateway-agent-01", "NetRatel", operatingSystem, "x64", online, true,
                DateTimeOffset.UtcNow, "0.4.101", capabilities, terminal,
                new GatewayTelemetrySummary(3, AgentId, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow,
                    new GatewayTelemetryCpu(37.5, null, null), new GatewayTelemetryMemory(100, 61, 39, 61),
                    [new GatewayTelemetryDisk("/", 80, 20, 60, 25)], [new GatewayTelemetryNetwork("eth0", 1000, 500)], null, "gateway", true))]));

    private sealed class EmptyHttpClientFactory : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new() { BaseAddress = new Uri("https://netratel.test") };
    }
}
