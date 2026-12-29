using System.Net;
using System.Net.Http.Json;
using Bunit;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.JSInterop;
using MudBlazor;
using MudBlazor.Extensions;
using MudBlazor.Services;
using NetRatel.Shared.Contracts.ComputerUse;
using NetRatel.Shared.Contracts.Jobs;
using NetRatel.Shared.Contracts.RemoteSupport;
using NetRatel.Web.Components.Dialogs;
using NetRatel.Web.Components.Layout;
using NetRatel.Web.Components.Pages.Jobs;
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

    [Fact]
    public void Viewer_recovery_tolerates_a_tab_closing_during_module_disposal()
    {
        var module = new ClosingViewerModule();
        Services.AddSingleton<IJSRuntime>(module);
        var host = Render<RemoteSupportV3RecoveryHost>();
        Assert.True(module.Disposed);
        Assert.Empty(host.Markup);
        Assert.Equal(1, module.Recoveries);
    }

    private sealed class ClosingViewerModule : IJSRuntime, IJSObjectReference
    {
        public int Recoveries { get; private set; }
        public bool Disposed { get; private set; }

        public ValueTask<T> InvokeAsync<T>(string identifier, object?[]? args) =>
            InvokeAsync<T>(identifier, CancellationToken.None, args);

        public ValueTask<T> InvokeAsync<T>(string identifier, CancellationToken cancellationToken, object?[]? args)
        {
            if (identifier == "import") return ValueTask.FromResult((T)(object)this);
            Assert.Equal("recover", identifier);
            Recoveries++;
            return ValueTask.FromResult<T>(default!);
        }

        public ValueTask DisposeAsync()
        {
            Disposed = true;
            return ValueTask.FromException(new JSDisconnectedException("The tab closed during viewer recovery."));
        }
    }

    [Fact]
    public async Task Automation_takeover_requires_separate_grants_and_checks_the_named_lease_acknowledgement()
    {
        _clients.TargetId = Guid.NewGuid();
        var session = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;
        _clients.Automation = new(true, new(session, new(3, ProcessId: 42, WindowId: "7",
            LogonReference: "cua2_" + new string('B', 64)), "native_windows", "active", true, now, now.AddMinutes(1), now.AddMinutes(3), 2));
        var takeover = Render<ComputerUseTakeover>(parameters => parameters
            .Add(component => component.TenantId, 7).Add(component => component.AgentId, _clients.TargetId));
        Task ClickAsync(string label) => takeover.FindAll("button").Single(button => button.TextContent.Contains(label, StringComparison.Ordinal))
            .ClickAsync(new MouseEventArgs());
        await ClickAsync("Check automation");
        Assert.Contains("native_windows", takeover.Markup);
        Assert.DoesNotContain("cua2_", takeover.Markup);
        Assert.DoesNotContain("Pause automation", takeover.Markup);
        Assert.DoesNotContain("Terminate automation", takeover.Markup);

        _clients.Automation = _clients.Automation with { CanControl = true };
        await ClickAsync("Check automation");
        await ClickAsync("Pause automation");
        Assert.Contains("did not confirm", takeover.Markup);
        await ClickAsync("Terminate automation");
        Assert.Contains("No active Computer Use lease", takeover.Markup);
        Assert.Equal(2, _clients.AutomationRequests.Count);
        Assert.Null(_clients.Open);
        Assert.False(_clients.Stopped);
    }

    [Fact]
    public async Task Tenant_session_limits_are_saved_with_the_current_policy_version()
    {
        var editor = Render<RemoteSupportSettingsEditor>(parameters => parameters.Add(component => component.TenantId, 7));
        var fields = editor.FindComponents<MudNumericField<int>>();
        Assert.Equal(2, fields.Count);
        await editor.InvokeAsync(() => fields[0].Instance.ValueChanged.InvokeAsync(20));
        await editor.InvokeAsync(() => fields[1].Instance.ValueChanged.InvokeAsync(45));
        await editor.Find("button[aria-label='Save Remote Support settings']").ClickAsync(new MouseEventArgs());

        var saved = Assert.IsType<UpdateRemoteSupportSettings>(_clients.Update);
        Assert.Null(saved.Selection);
        Assert.Equal(3, saved.ExpectedTenantVersion);
        Assert.Equal(new RemoteSupportSessionLimits(20, 45), saved.SessionLimits);
        Assert.True(editor.Find("button[aria-label='Save Remote Support settings']").HasAttribute("disabled"));
    }

    [Fact]
    public async Task Selected_tenant_access_uses_the_HA_node_picker_and_saves_the_named_selection()
    {
        _clients.TargetId = Guid.NewGuid();
        var editor = Render<RemoteSupportSettingsEditor>(parameters => parameters.Add(component => component.TenantId, 7));
        Assert.Empty(editor.FindComponents<JobNodePicker>());
        Assert.True(editor.Find("button[aria-label='Save Remote Support settings']").HasAttribute("disabled"));
        var tenant = editor.FindComponent<MudSelect<RemoteSupportAccessMode>>().Instance;
        Assert.Equal(Variant.Outlined, tenant.Variant);
        Assert.Equal(Margin.Dense, tenant.Margin);
        Assert.True(tenant.Dense);
        await editor.InvokeAsync(() => editor.FindComponent<MudSelect<RemoteSupportAccessMode>>().Instance.ValueChanged
            .InvokeAsync(RemoteSupportAccessMode.SelectedDevicesOnly));

        var picker = editor.FindComponent<JobNodePicker>();
        Assert.Contains("Fixture managed device", picker.Find("[aria-label='Select Fixture managed device']").TextContent);
        await editor.InvokeAsync(() => picker.FindComponent<MudChipSet<Guid>>().Instance.SelectedValuesChanged
            .InvokeAsync(new[] { _clients.TargetId }));
        var save = editor.Find("button[aria-label='Save Remote Support settings']");
        Assert.False(save.HasAttribute("disabled"));
        await save.ClickAsync(new MouseEventArgs());

        var saved = Assert.IsType<UpdateRemoteSupportSettings>(_clients.Update);
        Assert.Equal(RemoteSupportAccessMode.SelectedDevicesOnly, saved.Mode);
        var selection = Assert.IsType<RemoteSupportDeviceSelection>(saved.Selection);
        Assert.Equal(_clients.TargetId, Assert.Single(selection.AgentIds));
        Assert.Equal(3, selection.ExpectedTenantVersion);
        Assert.True(editor.Find("button[aria-label='Save Remote Support settings']").HasAttribute("disabled"));
    }

    [Fact]
    public async Task Forbidden_save_keeps_the_unsaved_selection_and_shows_the_permission_error()
    {
        _clients.ForbidSave = true;
        var editor = Render<RemoteSupportSettingsEditor>(parameters => parameters.Add(component => component.TenantId, 7));
        Assert.Contains(editor.FindComponents<MudTooltip>(), tooltip => tooltip.Instance.Text == "Save Remote Support settings");
        await editor.InvokeAsync(() => editor.FindComponent<MudSelect<RemoteSupportAccessMode>>().Instance.ValueChanged
            .InvokeAsync(RemoteSupportAccessMode.AllDevicesViewOnly));
        await editor.Find("button[aria-label='Save Remote Support settings']").ClickAsync(new MouseEventArgs());

        Assert.Contains("A current instance administrator session is required.", editor.Find("[role='status']").TextContent);
        Assert.Null(_clients.Update);
        Assert.Equal(RemoteSupportAccessMode.AllDevicesViewOnly, editor.FindComponent<MudSelect<RemoteSupportAccessMode>>().Instance.Value);
        Assert.False(editor.Find("button[aria-label='Save Remote Support settings']").HasAttribute("disabled"));
    }

    [Fact]
    public async Task Session_history_can_return_from_older_entries_and_explains_operator_stop()
    {
        _clients.TargetId = Guid.NewGuid();
        var provider = Render<MudDialogProvider>();
        await provider.InvokeAsync(() => Services.GetRequiredService<IDialogService>().ShowAsync<RemoteSupportV3Dialog>(
            "Remote Support", new DialogParameters<RemoteSupportV3Dialog>
            {
                { dialog => dialog.TenantId, 7 },
                { dialog => dialog.AgentId, _clients.TargetId },
                { dialog => dialog.HostLabel, "Fixture desktop" }
            }, RemoteSupportDialogLauncher.CreateOptions()));

        Task ClickAsync(string text) => provider.FindAll("button").Single(button => button.TextContent.Trim() == text)
            .ClickAsync(new MouseEventArgs());
        await ClickAsync("Session history");
        Assert.Equal(25, provider.FindAll(".support-history li").Count);
        Assert.Contains("The operator ended the session.", provider.Markup);
        Assert.DoesNotContain("Session 26", provider.Markup);
        await ClickAsync("Older sessions");
        Assert.Contains("Session 26", Assert.Single(provider.FindAll(".support-history li")).TextContent);
        await ClickAsync("Newer sessions");
        Assert.Equal(25, provider.FindAll(".support-history li").Count);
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
        Assert.Single(provider.FindAll("input[type='radio'][value='Attended'][checked]"));
        Assert.Equal(isAdministrator ? 2 : 0, provider.FindAll("input[type='radio'][disabled]").Count);
        var button = provider.FindAll("button").SingleOrDefault(button => button.TextContent.Trim() == "Open Remote Support settings");
        if (!isAdministrator)
        {
            Assert.Null(button);
            Assert.Single(provider.FindAll("input[type='radio']"));
            Assert.Empty(provider.FindAll($"[data-readiness='{RemoteSupportV3Readiness.ManagedSignInProviderUnavailable}']"));
            return;
        }

        Assert.NotNull(button);
        Assert.Single(provider.FindAll($"[data-readiness='{RemoteSupportV3Readiness.ManagedDesktopUnavailable}']"));
        Assert.Single(provider.FindAll($"[data-readiness='{RemoteSupportV3Readiness.ManagedSignInProviderUnavailable}']"));
        await button.ClickAsync(new MouseEventArgs());
        provider.WaitForAssertion(() =>
        {
            Assert.NotNull(provider.FindComponent<RemoteSupportSettingsEditor>());
            Assert.Contains("Fixture managed device", provider.Markup);
            Assert.Contains("Effective access is Disabled", provider.Markup);
            Assert.DoesNotContain("Find a device", provider.Markup);
        });

        await provider.InvokeAsync(() => provider.FindComponent<MudSelect<RemoteSupportAccessMode>>().Instance.ValueChanged
            .InvokeAsync(RemoteSupportAccessMode.AllDevicesAttendedControl));
        await provider.Find("button[aria-label='Save Remote Support settings']").ClickAsync(new MouseEventArgs());
        provider.WaitForAssertion(() =>
        {
            Assert.Equal(new(null, RemoteSupportAccessMode.AllDevicesAttendedControl, RemoteSupportAccessMode.Disabled)
            {
                ExpectedTenantVersion = 3
            }, _clients.Update);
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
            Assert.Single(provider.FindAll(".mud-dialog-width-md"));
            Assert.Single(provider.FindAll("button[aria-label='Refresh Windows sessions']"));
            Assert.True(provider.Find("[data-test='request-support-view']").HasAttribute("disabled"));
            Assert.Empty(provider.FindAll("[data-support-metric]"));
        });
        Assert.Equal(2, provider.FindComponent<MudSelect<int?>>().Instance.GetState(select => select.Value));
        Assert.True(provider.Find("[data-test='request-support-view']").HasAttribute("disabled"));
        await provider.InvokeAsync(() => provider.FindComponent<MudTextField<string>>().Instance.ValueChanged.InvokeAsync("Check the display"));
        Assert.False(provider.Find("[data-test='request-support-view']").HasAttribute("disabled"));
    }

    [Fact]
    public async Task Windows_access_offers_only_authorized_metadata_without_a_logon()
    {
        _clients.WindowsAccess = true;
        _clients.TargetId = Guid.NewGuid();
        var provider = Render<MudDialogProvider>();
        await provider.InvokeAsync(() => Services.GetRequiredService<IDialogService>().ShowAsync<RemoteSupportV3Dialog>(
            "Remote Support", new DialogParameters<RemoteSupportV3Dialog>
            {
                { dialog => dialog.TenantId, 7 },
                { dialog => dialog.AgentId, _clients.TargetId },
                { dialog => dialog.HostLabel, "Windows fixture" }
            }, RemoteSupportDialogLauncher.CreateOptions()));
        provider.WaitForAssertion(() => Assert.Single(provider.FindAll("input[value='ManagedWindowsSignIn']")));
        await provider.Find("input[value='ManagedWindowsSignIn']").ChangeAsync(
            new Microsoft.AspNetCore.Components.ChangeEventArgs { Value = "ManagedWindowsSignIn" });
        Assert.Empty(provider.FindAll("[aria-label='Windows session']"));
        Assert.Contains("Enter Windows credentials manually", provider.Markup);
        await provider.Find("input[value='keystore']").ChangeAsync(new Microsoft.AspNetCore.Components.ChangeEventArgs { Value = "keystore" });
        var choosing = provider.Find(".credential-summary").ClickAsync(new MouseEventArgs());
        provider.WaitForAssertion(() => Assert.Single(provider.FindAll("[aria-label='Select Windows profile']")));
        await provider.Find("[aria-label='Select Windows profile']").ClickAsync(new MouseEventArgs());
        await provider.FindAll("button").Single(b => b.TextContent.Trim() == "Apply selection").ClickAsync(new MouseEventArgs());
        await choosing;
        provider.WaitForAssertion(() => Assert.Contains("Windows profile", provider.Find(".credential-summary").TextContent));
        provider.WaitForAssertion(() => Assert.Contains("Windows profile", provider.Markup));
        Assert.Empty(provider.FindAll("input[type='password']"));
    }

    [Theory]
    [InlineData(true, "")]
    [InlineData(false, "auth/oidc?stepUp=true&returnUrl=")]
    public async Task Verification_preserves_device_and_sign_in_mode(bool local, string path)
    {
        _clients.StepUp = local;
        var id = Guid.NewGuid();
        var provider = Render<MudDialogProvider>();
        await provider.InvokeAsync(() => Services.GetRequiredService<IDialogService>().ShowAsync<RemoteSupportV3Dialog>(
            "Remote Support", new DialogParameters<RemoteSupportV3Dialog>
            {
                { dialog => dialog.TenantId, 7 }, { dialog => dialog.AgentId, id }, { dialog => dialog.HostLabel, "Lab" }
            }, RemoteSupportDialogLauncher.CreateOptions()));
        provider.WaitForAssertion(() =>
        {
            var link = provider.Find(local ? ".support-verify button" : ".support-verify a");
            Assert.Contains("mud-button-filled-primary", link.ClassList);
            if (local) Assert.Null(link.GetAttribute("href"));
            else Assert.Equal(path + Uri.EscapeDataString($"/clients?tenantId=7&clientId={id:D}&managedDesktop=true"), link.GetAttribute("href"));
            Assert.True(provider.Find("input[value='ManagedWindowsSignIn']").HasAttribute("disabled"));
        });
    }

    [Fact]
    public async Task Navigating_away_from_a_manual_prompt_releases_the_unclaimed_reservation()
    {
        JSInterop.SetupModule("./js/windows-desktop.js").Mode = JSRuntimeMode.Loose;
        _clients.WindowsAccess = _clients.Reserve = true;
        var provider = Render<MudDialogProvider>();
        await provider.InvokeAsync(() => Services.GetRequiredService<IDialogService>().ShowAsync<RemoteSupportV3Dialog>(
            "Remote Support", new DialogParameters<RemoteSupportV3Dialog>
            {
                { dialog => dialog.TenantId, 7 }, { dialog => dialog.AgentId, Guid.NewGuid() }, { dialog => dialog.HostLabel, "Lab" }
            }, RemoteSupportDialogLauncher.CreateOptions()));
        provider.WaitForAssertion(() => Assert.Single(provider.FindAll("input[value='ManagedWindowsSignIn']")));
        await provider.Find("input[value='ManagedWindowsSignIn']").ChangeAsync(
            new Microsoft.AspNetCore.Components.ChangeEventArgs { Value = "ManagedWindowsSignIn" });
        await provider.InvokeAsync(() => provider.FindComponent<MudTextField<string>>().Instance.ValueChanged.InvokeAsync("Inspect desktop"));
        await provider.FindAll("button").Single(b => b.TextContent.Trim() == "Connect").ClickAsync(new MouseEventArgs());
        provider.WaitForAssertion(() => Assert.Single(provider.FindAll("[data-windows-auth]")));
        Assert.False(_clients.Stopped);
        await provider.InvokeAsync(async () => await provider.FindComponent<RemoteSupportV3Dialog>().Instance.DisposeAsync());
        Assert.True(_clients.Stopped);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Assistance_and_saved_windows_sign_in_coexist_without_sharing_credentials(bool windows)
    {
        _clients.WindowsAccess = true;
        var provider = Render<MudDialogProvider>();
        await provider.InvokeAsync(() => Services.GetRequiredService<IDialogService>().ShowAsync<RemoteSupportV3Dialog>(
            "Remote Support", new DialogParameters<RemoteSupportV3Dialog>
            {
                { dialog => dialog.TenantId, 7 },
                { dialog => dialog.AgentId, Guid.NewGuid() },
                { dialog => dialog.HostLabel, "Windows fixture" }
            }, RemoteSupportDialogLauncher.CreateOptions()));
        provider.WaitForAssertion(() => Assert.Single(provider.FindAll("[data-test='request-support-view']")));
        await provider.Find("input[value='ManagedWindowsSignIn']").ChangeAsync(
            new Microsoft.AspNetCore.Components.ChangeEventArgs { Value = "ManagedWindowsSignIn" });
        await provider.Find("input[value='keystore']").ChangeAsync(new Microsoft.AspNetCore.Components.ChangeEventArgs { Value = "keystore" });
        var choosing = provider.Find(".credential-summary").ClickAsync(new MouseEventArgs());
        provider.WaitForAssertion(() => Assert.Single(provider.FindAll("[aria-label='Select Windows profile']")));
        await provider.Find("[aria-label='Select Windows profile']").ClickAsync(new MouseEventArgs());
        await provider.FindAll("button").Single(b => b.TextContent.Trim() == "Apply selection").ClickAsync(new MouseEventArgs());
        await choosing;
        provider.WaitForAssertion(() => Assert.Contains("Windows profile", provider.Find(".credential-summary").TextContent));
        if (!windows)
            await provider.Find("input[value='Attended']").ChangeAsync(
                new Microsoft.AspNetCore.Components.ChangeEventArgs { Value = "Attended" });
        await provider.InvokeAsync(() => provider.FindComponent<MudTextField<string>>().Instance.ValueChanged.InvokeAsync("Check application"));
        var button = windows ? provider.FindAll("button").Single(b => b.TextContent.Trim() == "Connect")
            : provider.Find("[data-test='request-support-view']");
        await button.ClickAsync(new MouseEventArgs());
        var request = Assert.IsType<RemoteSupportV3OpenRequest>(_clients.Open);
        Assert.Equal(windows ? RemoteSupportV3AccessMode.ManagedWindowsSignIn : RemoteSupportV3AccessMode.Attended, request.AccessMode);
        Assert.Equal(windows ? 0 : 2, request.WindowsSessionId);
        Assert.Equal(windows ? _clients.ProfileId : (Guid?)null, request.WindowsProfileId);
        Assert.Equal(windows ? 2L : (long?)null, request.WindowsProfileRevision);
        if (windows)
        {
            await provider.FindAll("button").Single(b => b.TextContent.Trim() == "Reconnect").ClickAsync(new MouseEventArgs());
            var next = Assert.IsType<RemoteSupportV3OpenRequest>(_clients.Open);
            Assert.NotEqual(request.RequestId, next.RequestId);
            Assert.Equal(request.WindowsProfileId, next.WindowsProfileId);
            _clients.Revision++;
            await provider.FindAll("button").Single(b => b.TextContent.Trim() == "Reconnect").ClickAsync(new MouseEventArgs());
            Assert.Same(next, _clients.Open);
            Assert.Contains("saved profile changed", provider.Markup);
        }
    }

    [Fact]
    public async Task Existing_desktop_offers_separate_eligible_sign_in_only_on_explicit_choice()
    {
        _clients.ManagedDesktop = _clients.WindowsAccess = _clients.Microphone = true;
        _clients.TargetId = Guid.NewGuid();
        var provider = Render<MudDialogProvider>();
        await provider.InvokeAsync(() => Services.GetRequiredService<IDialogService>().ShowAsync<RemoteSupportV3Dialog>(
            "Remote Support", new DialogParameters<RemoteSupportV3Dialog>
            {
                { dialog => dialog.TenantId, 7 },
                { dialog => dialog.AgentId, _clients.TargetId },
                { dialog => dialog.HostLabel, "Dedicated fixture desktop" }
            }, RemoteSupportDialogLauncher.CreateOptions()));
        provider.WaitForAssertion(() => Assert.Single(provider.FindAll("input[value='ManagedDesktop']")));
        await provider.Find("input[value='ManagedDesktop']").ChangeAsync(
            new Microsoft.AspNetCore.Components.ChangeEventArgs { Value = "ManagedDesktop" });
        Assert.Contains("no verified recording device", provider.Markup);
        Assert.Null(_clients.Open);
        await provider.Find("[data-choose-windows-microphone]").ClickAsync(new MouseEventArgs());
        Assert.Contains("Use my microphone", provider.Markup);
        Assert.False(provider.Find("input[data-windows-microphone]").HasAttribute("checked"));
        Assert.Null(_clients.Open);
    }

    [Fact]
    public async Task Managed_desktop_opens_the_enrolled_target_from_its_own_inventory()
    {
        _clients.ManagedDesktop = true;
        _clients.TargetId = Guid.NewGuid();
        var provider = Render<MudDialogProvider>();
        await provider.InvokeAsync(() => Services.GetRequiredService<IDialogService>().ShowAsync<RemoteSupportV3Dialog>(
            "Remote Support", new DialogParameters<RemoteSupportV3Dialog>
            {
                { dialog => dialog.TenantId, 7 },
                { dialog => dialog.AgentId, _clients.TargetId },
                { dialog => dialog.HostLabel, "Dedicated fixture desktop" }
            }, RemoteSupportDialogLauncher.CreateOptions()));
        provider.WaitForAssertion(() => Assert.Single(provider.FindAll($"[data-readiness='{RemoteSupportV3Readiness.ViewPolicyDisabled}']")));

        await provider.Find("input[type='radio'][value='ManagedDesktop']")
            .ChangeAsync(new Microsoft.AspNetCore.Components.ChangeEventArgs { Value = "ManagedDesktop" });
        Assert.Equal(8, provider.FindComponent<MudSelect<int?>>().Instance.GetState(select => select.Value));
        Assert.Empty(provider.FindAll("[data-choose-windows-microphone]"));
        await provider.InvokeAsync(() => provider.FindComponent<MudTextField<string>>().Instance.ValueChanged.InvokeAsync("Inspect the dedicated display"));
        await provider.Find("[data-test='request-support-view']").ClickAsync(new MouseEventArgs());
        var request = Assert.IsType<RemoteSupportV3OpenRequest>(_clients.Open);
        Assert.Equal(RemoteSupportV3AccessMode.ManagedDesktop, request.AccessMode);
        Assert.Equal(8, request.WindowsSessionId);
        Assert.Equal(12, request.InventoryGeneration);
        Assert.Equal(new string('A', 64), request.ExpectedLogonFingerprint);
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
        public ComputerUseOperatorStatus? Automation { get; set; }
        public HashSet<Guid> AutomationRequests { get; } = [];
        public bool IsAdministrator { get; set; }
        public bool ForbidSave { get; set; }
        public Guid ProfileId { get; } = Guid.NewGuid();
        public bool? StepUp { get; set; }
        public long Revision { get; set; } = 2;
        public bool WindowsAccess { get; set; }
        public bool Microphone { get; set; }
        public bool Reserve { get; set; }
        public bool Stopped { get; private set; }
        public bool ManagedDesktop { get; set; }
        public RemoteSupportV3OpenRequest? Open { get; private set; }
        public UpdateRemoteSupportSettings? Update { get; private set; }
        public HttpClient CreateClient(string name) => new(new Inventory(this)) { BaseAddress = new Uri("https://netratel.example") };

        private sealed class Inventory(InventoryClientFactory state) : HttpMessageHandler
        {
            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                var uri = request.RequestUri!;
                if (uri.AbsolutePath.EndsWith("/history", StringComparison.Ordinal))
                {
                    var entries = Enumerable.Range(1, 26).Select(i => new RemoteSupportV3HistoryEntry(
                        new Guid(27 - i, 0, 0, new byte[8]), "Ended", $"Session {i}", "operator_stop", DateTimeOffset.UnixEpoch, null)).ToArray();
                    var older = uri.Query.Contains("beforeId=", StringComparison.Ordinal);
                    if (older) Assert.Contains($"beforeId={entries[24].Id:D}", uri.Query);
                    return Json(older ? entries[25..] : entries);
                }
                var automation = $"/api/v2/agents/7/{state.TargetId:D}/computer-use/session";
                if (uri.AbsolutePath == automation && request.Method == HttpMethod.Get) return Json(state.Automation);
                if (state.Automation?.Session is { } lease && request.Method == HttpMethod.Post &&
                    uri.AbsolutePath.StartsWith(automation + "/", StringComparison.Ordinal))
                {
                    var payload = await request.Content!.ReadFromJsonAsync<Dictionary<string, string>>(cancellationToken);
                    var key = Guid.ParseExact(payload!["idempotencyKey"], "N");
                    Assert.True(state.AutomationRequests.Add(key));
                    var first = state.AutomationRequests.Count == 1;
                    Assert.Equal($"{automation}/{lease.SessionId:D}/{(first ? "pause" : "terminate")}", uri.AbsolutePath);
                    if (!first) state.Automation = state.Automation with { Session = null };
                    return Json(new { result = new ComputerUseResult(1, key, lease.SessionId, first ? "unknown" : "completed") });
                }
                if (uri.AbsolutePath.EndsWith("/sessions", StringComparison.Ordinal) && request.Method == HttpMethod.Post)
                {
                    state.Open = await request.Content!.ReadFromJsonAsync<RemoteSupportV3OpenRequest>(cancellationToken);
                    return Json(new RemoteSupportV3SessionView(Guid.NewGuid(), state.Reserve ? "Connecting" : "Ended",
                        state.Reserve ? null : "operator_stop",
                        DateTimeOffset.UtcNow.AddMinutes(1), DateTimeOffset.UtcNow)
                    {
                        AccessMode = state.Open!.AccessMode
                    });
                }
                if (uri.AbsolutePath.EndsWith("/stop", StringComparison.Ordinal) && request.Method == HttpMethod.Post)
                {
                    state.Stopped = true;
                    return new(HttpStatusCode.NoContent);
                }
                if (uri.AbsolutePath.EndsWith("/events", StringComparison.Ordinal))
                    return new(HttpStatusCode.OK) { Content = new StringContent(string.Empty) };
                if (uri.AbsolutePath == "/api/v2/access/self")
                    return Json(new EffectiveAccessSummaryDto("operator", state.IsAdministrator, []));
                if (uri.AbsolutePath == "/api/v2/tenants/7/job-targets/nodes")
                    return Json(new JobNodePageDto([new(state.TargetId, "Fixture managed device", "Fixture managed device",
                        null, [], "Win32NT", "X64", null, true, true, null)], 1, 25, 1, null));
                if (uri.AbsolutePath == "/api/v2/tenants/7/remote-support/settings")
                {
                    if (request.Method == HttpMethod.Put)
                    {
                        if (state.ForbidSave) return new(HttpStatusCode.Forbidden);
                        state.Update = await request.Content!.ReadFromJsonAsync<UpdateRemoteSupportSettings>(cancellationToken);
                        return new(HttpStatusCode.NoContent);
                    }

                    if (!string.IsNullOrEmpty(uri.Query)) Assert.Equal($"?agentId={state.TargetId:D}", uri.Query);
                    var mode = state.Update?.Mode ?? RemoteSupportAccessMode.Disabled;
                    var effective = mode == RemoteSupportAccessMode.AllDevicesAttendedControl
                        ? RemoteSupportAccessMode.AttendedControl : RemoteSupportAccessMode.Disabled;
                    return Json(new RemoteSupportSettings(mode, true, true,
                        [new(state.TargetId, "Fixture managed device", null, effective)])
                    {
                        TenantVersion = 3, SelectedAgentIds = state.Update?.Selection?.AgentIds ?? [],
                        SessionLimits = state.Update?.SessionLimits ?? RemoteSupportSessionLimits.Default
                    });
                }

                Assert.EndsWith("/inventory", uri.AbsolutePath);
                var inventory = state.TargetId != Guid.Empty && state.Update is null
                    ? new RemoteSupportV3InventoryResponse(false, RemoteSupportV3Readiness.ViewPolicyDisabled, 0, [])
                    : new RemoteSupportV3InventoryResponse(true, null, 4, [new(2, "Synthetic Windows session")]);
                return Json(inventory with
                {
                    CanManagePolicy = state.IsAdministrator,
                    CanSignInToWindows = state.WindowsAccess,
                    WindowsMicrophone = state.Microphone,
                    WindowsCredentials = state.WindowsAccess ? [new(state.ProfileId, "Windows profile", state.Revision)] : [],
                    ManagedDesktop = state.ManagedDesktop ? new(8, "Enrolled fixture logon") : null,
                    ManagedDesktopInventoryGeneration = state.ManagedDesktop ? 12 : 0,
                    ManagedDesktopLogonFingerprint = state.ManagedDesktop ? new string('A', 64) : null,
                    CanRequestManagedStepUp = state.StepUp.HasValue,
                    LocalReauthentication = state.StepUp == true,
                    UnavailableModes = state.StepUp.HasValue
                        ? [new(RemoteSupportV3AccessMode.ManagedWindowsSignIn, RemoteSupportV3Readiness.ManagedStepUpRequired)]
                        : state.IsAdministrator
                        ? [
                            new(RemoteSupportV3AccessMode.ManagedDesktop, RemoteSupportV3Readiness.ManagedDesktopUnavailable),
                            new(RemoteSupportV3AccessMode.ManagedWindowsSignIn, RemoteSupportV3Readiness.ManagedSignInProviderUnavailable)
                        ]
                        : []
                });
            }

            private static HttpResponseMessage Json<T>(T body) => new(HttpStatusCode.OK) { Content = JsonContent.Create(body) };
        }
    }
}
