using System.Net;
using System.Net.Http.Json;
using System.Reflection;
using Bunit;
using AwesomeAssertions;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using MudBlazor;
using MudBlazor.Services;
using NetRatel.Web.Components.Pages;
using NetRatel.Web.Services.Pairing;
using NetRatel.Shared.SystemPairing;
using NetRatel.Shared.Connectivity;
using NetRatel.Infrastructure.Identity;
using NetRatel.Application.Operations;
using NetRatel.Web.Components.Shared.Integrations;
using NetRatel.Web.Components.Shared.OperatorPolicy;
using Xunit;

namespace NetRatel.Web.ComponentTests;

public sealed class IntegrationCredentialsStateTests : AsyncBunitContext
{
    public IntegrationCredentialsStateTests() => Services.AddSingleton<IPairingApiClient>(new NoPairingApi());

    [Fact]
    public void Linked_policy_rows_keep_duplicate_names_distinct_and_show_historical_binding_and_expiry()
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        JSInterop.SetupModule("./js/operator-policy-dialog.js").Mode = JSRuntimeMode.Loose;
        Services.AddMudServices(options => options.PopoverOptions.CheckForPopoverProvider = false);
        var now = new DateTimeOffset(2031, 3, 2, 5, 6, 7, TimeSpan.Zero);
        var policy = new CredentialMcpPolicy(Guid.NewGuid(), "Production", 17, null, null, "Allow",
            now.AddTicks(-10), null, 2)
        {
            Name = "Shared name", TenantName = "Renamed tenant", LifecycleState = "Active",
            MatchesCredentialIdentity = true, BindsExecutionIdentity = false
        };
        var child = policy with
        {
            PolicyId = Guid.NewGuid(), ParentPolicyId = policy.PolicyId, TenantId = 82, TenantName = null,
            LifecycleState = "Revoked", MatchesCredentialIdentity = null, BindsExecutionIdentity = null
        };
        var admission = new CredentialMcpAdmission("synthetic", now, "Active", "Ready", "", "", "Production",
            now.AddDays(1), [], [], [], [], "") { LinkedPolicies = [policy, child] };
        var view = Render<CredentialLinkedPolicies>(p => p.Add(c => c.Admission, admission));
        var rows = view.FindAll("tbody tr");
        rows.Should().HaveCount(2);
        rows[0].TextContent.Should().Contain("This credential").And.Contain("No execution account bound")
            .And.Contain("Expired").And.Contain("2031-03-02T05:06:06.999999Z").And.Contain("Renamed tenant");
        rows[1].TextContent.Should().Contain("Exception").And.Contain("Unavailable tenant (ID 82)")
            .And.Contain("Revoked").And.Contain("Principal unavailable").And.Contain("Execution binding unknown");
        rows[0].QuerySelector("a")!.GetAttribute("href").Should().Contain($"policyId={policy.PolicyId}");
        rows[1].QuerySelector("a")!.GetAttribute("href").Should().EndWith(
            $"policyId={child.PolicyId}&policyEnvironment=Production&policyTenant=82&policyVersion=2");
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(3)]
    public async Task Reload_ignores_a_tab_that_is_no_longer_present(int index)
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        Services.AddMudServices(options => options.PopoverOptions.CheckForPopoverProvider = false);
        using var transport = new CredentialTransport();
        Services.AddSingleton<IHttpClientFactory>(transport);
        var page = Render<IntegrationCredentials>();
        var navigation = Services.GetRequiredService<NavigationManager>();
        var original = navigation.Uri;

        await page.InvokeAsync(() => Call(page.Instance, "ChangeTab", index));

        navigation.Uri.Should().Be(original);
    }

    [Fact]
    public async Task Http_setup_reviews_three_base_policies_with_the_named_connection_and_keeps_policy_choices_when_going_back()
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        Services.AddMudServices(options => options.PopoverOptions.CheckForPopoverProvider = false);
        using var transport = new CredentialTransport { IncludeHttpMcpCredential = true, HttpInstancePermissions = ["mcp.discovery.read"] };
        Services.AddSingleton<IHttpClientFactory>(transport);
        SetRendererInfo(new RendererInfo("Server", true));
        var dialogs = Render<MudDialogProvider>(); var page = Render<IntegrationCredentials>();
        page.WaitForAssertion(() => Field<object>(page.Instance, "_authority").Should().NotBeNull());
        await page.InvokeAsync(() => {
            Call(page.Instance, "OpenCreate"); Set(page.Instance, "_purpose", IntegrationCredentialPurpose.HttpMcp); Set(page.Instance, "_name", "Synthetic HTTP connection");
            Call(page.Instance, "Next");
            Field<HashSet<string>>(page.Instance, "_instancePermissions").Add("mcp.discovery.read"); Call(page.Instance, "Next");
            Field<HashSet<(int, string)>>(page.Instance, "_selectedGrants").UnionWith([(17, "flow.read"), (18, "flow.read")]); Call(page.Instance, "Next");
        });
        page.Render();
        dialogs.WaitForAssertion(() => dialogs.Find("[data-testid='credential-step']").TextContent.Should().Contain("Step 4 of 5 · Policies"));
        dialogs.FindComponents<IntegrationBasePolicyEditor>().Should().HaveCount(3);
        dialogs.FindComponents<MudTextField<string>>().Where(field => field.Instance.Label == "Base policy name")
            .Select(field => field.Instance.Value).Should().OnlyContain(name => name!.StartsWith("Synthetic HTTP connection"));
        var targetEditor = dialogs.FindComponents<PolicySetupTargetsEditor>().Single(target => target.Instance.TenantId == 17);
        var selected = new McpOperatorTargetSelector(McpOperatorTargetSelectorKind.Tenant, 17)
        { AgentIds = [Guid.NewGuid()], ClientTags = ["Database"] };
        await targetEditor.InvokeAsync(() => targetEditor.Instance.ValueChanged.InvokeAsync(selected));
        await page.InvokeAsync(() => Call(page.Instance, "Next")); page.Render();
        var review = dialogs.FindComponent<IntegrationSetupReview>();
        review.Instance.Name.Should().Be("Synthetic HTTP connection");
        review.Instance.Scopes.Select(scope => scope.Name).Should().Contain(["Tenant choice 17", "Tenant choice 18", "Server / instance"]);
        review.Instance.Policies.Should().HaveCount(3);
        review.Instance.Policies.Single(policy => policy.TenantId == 17).TargetSelector.Should().BeEquivalentTo(selected);
        review.Markup.Should().Contain(selected.AgentIds![0].ToString("D")).And.Contain("AND match any tag");
        review.Markup.Should().Contain("newly enrolled clients").And.Contain("no profile is required")
            .And.Contain("Any accessible path").And.Contain("retain their required confirmations");
        var steps = dialogs.Find(".mud-stepper-nav").TextContent;
        steps.IndexOf("Policies", StringComparison.Ordinal).Should().BeLessThan(steps.IndexOf("Review & create", StringComparison.Ordinal));
        review.FindAll("details").Should().BeEmpty();
        review.FindComponents<MudCard>().Should().HaveCount(3);
        dialogs.Find("[data-testid='create-credential']").HasAttribute("disabled").Should().BeTrue();
        await page.InvokeAsync(() => Call(page.Instance, "Previous")); page.Render();
        dialogs.FindComponents<IntegrationBasePolicyEditor>().Select(editor => editor.Instance.Value.Name).Should().OnlyContain(name => name.StartsWith("Synthetic HTTP connection"));
    }

    [Fact]
    public async Task Setup_displays_owner_and_blocked_scope_and_rechecks_the_existing_draft()
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        Services.AddMudServices(options => options.PopoverOptions.CheckForPopoverProvider = false);
        using var transport = new CredentialTransport
        {
            IncludeHttpMcpCredential = true,
            Owner = new("principal-74", "Synthetic operator", "operator@example.test", "https://login.example.test", "oidc-subject"),
            SetupFailure = IntegrationPairingFailure.ForCode("review_owner_authority_missing", "tenant_access") with
            { BlockedScopes = [new(17, ["flow.read"])] }
        };
        Services.AddSingleton<IHttpClientFactory>(transport);
        SetRendererInfo(new RendererInfo("Server", true));
        var dialogs = Render<MudDialogProvider>();
        var page = Render<IntegrationCredentials>();
        page.WaitForAssertion(() => Field<object>(page.Instance, "_authority").Should().NotBeNull());
        await page.InvokeAsync(() =>
        {
            Call(page.Instance, "OpenCreate");
            Set(page.Instance, "_purpose", IntegrationCredentialPurpose.HttpMcp);
            Set(page.Instance, "_step", 4);
            Set(page.Instance, "_name", "Retained synthetic setup");
            Field<HashSet<(int, string)>>(page.Instance, "_selectedGrants").Add((17, "flow.read"));
        });
        await page.InvokeAsync(() => CallAsync(page.Instance, "CheckSetupAsync"));
        page.Render();
        dialogs.WaitForAssertion(() => dialogs.Find("[data-testid='credential-preflight-blocked']").TextContent.Should().Contain("Tenant choice 17").And.Contain("Read flows"));
        dialogs.Find("a[href='/admin/access?principalId=principal-74']").Should().NotBeNull();
        dialogs.Find("[data-testid='create-credential']").HasAttribute("disabled").Should().BeTrue();
        transport.PostRequested.Should().BeFalse();
        var requestId = Field<string>(page.Instance, "_setupRequestId");
        transport.SetupFailure = null;
        await page.InvokeAsync(() => CallAsync(page.Instance, "CheckSetupAsync"));
        Field<bool>(page.Instance, "_setupReady").Should().BeTrue();
        Field<string>(page.Instance, "_setupRequestId").Should().Be(requestId);
        Field<string>(page.Instance, "_name").Should().Be("Retained synthetic setup");
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public async Task Creation_separates_scopes_retains_the_draft_and_requires_a_combined_grant(bool server, bool tenant)
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        Services.AddMudServices(options => options.PopoverOptions.CheckForPopoverProvider = false);
        using var transport = new CredentialTransport { IncludeHttpMcpCredential = true, HttpInstancePermissions = ["mcp.discovery.read"] };
        Services.AddSingleton<IHttpClientFactory>(transport);
        SetRendererInfo(new RendererInfo("Server", true));
        var dialogs = Render<MudDialogProvider>();
        var page = Render<IntegrationCredentials>();
        page.WaitForAssertion(() => Field<object>(page.Instance, "_authority").Should().NotBeNull());
        await page.InvokeAsync(() => { Call(page.Instance, "OpenCreate"); Set(page.Instance, "_name", "Synthetic scope test"); Call(page.Instance, "Next"); });
        page.Render();
        dialogs.WaitForAssertion(() => dialogs.Find("[data-testid='credential-step']").TextContent.Should().Contain("Step 2 of 4 · Server access"));
        dialogs.Find("[data-testid='permission-scope']").Children.Should().ContainSingle().Which.GetAttribute("value").Should().Be("server");
        if (server) dialogs.Find("[data-testid='credential-instance-permission-mcp.discovery.read']").Change(true);
        await page.InvokeAsync(() => Call(page.Instance, "Next"));
        page.Render();
        dialogs.WaitForAssertion(() => dialogs.Find("[data-testid='credential-step']").TextContent.Should().Contain("Step 3 of 4 · Tenant access"));
        await page.InvokeAsync(() => { Set(page.Instance, "_tenantToAdd", 17); Call(page.Instance, "AddTenant"); });
        page.Render();
        dialogs.Find("[data-testid='permission-scope']").TextContent.Should().NotContain("Server access");
        if (tenant) dialogs.Find("[data-testid='credential-permission-17-flow.read']").Change(true);
        await page.InvokeAsync(() => Call(page.Instance, "Next"));
        page.Render();
        if (!server && !tenant)
        {
            Field<int>(page.Instance, "_step").Should().Be(2);
            dialogs.Find("[data-testid='credential-error']").TextContent.Should().Contain("at least one");
            return;
        }
        dialogs.WaitForAssertion(() => dialogs.Find("[data-testid='credential-step']").TextContent.Should().Contain("Step 4 of 4 · Review & create"));
        await page.InvokeAsync(() => Call(page.Instance, "Previous"));
        page.Render();
        dialogs.Find("[data-testid='credential-permission-17-flow.read']").HasAttribute("checked").Should().Be(tenant);
        await page.InvokeAsync(() => Call(page.Instance, "Previous"));
        page.Render();
        dialogs.Find("[data-testid='credential-instance-permission-mcp.discovery.read']").HasAttribute("checked").Should().Be(server);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(30)]
    public async Task Details_opens_access_for_the_selected_credential_and_restores_all_scopes(int count)
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        Services.AddMudServices(options => options.PopoverOptions.CheckForPopoverProvider = false);
        using var transport = new CredentialTransport
        {
            IncludeHttpMcpCredential = true, HttpCredentialId = "fbd7b3a9da4b4f01a643c5c71dbec5cb",
            HttpGrants = Enumerable.Range(17, count).Select(tenant => new IntegrationPairingGrant(tenant, "flow.read")).ToArray(),
            HttpInstancePermissions = NetRatel.Infrastructure.Identity.Authorization.IntegrationPermissionCatalog.Delegable.Take(count).Select(permission => permission.Id).ToArray()
        };
        Services.AddSingleton<IHttpClientFactory>(transport);
        Services.GetRequiredService<NavigationManager>().NavigateTo("/account/integration-credentials?tab=credentials");
        SetRendererInfo(new RendererInfo("Server", true));
        var dialogs = Render<MudDialogProvider>();
        var page = Render<IntegrationCredentials>();
        await page.WaitForAssertionAsync(() => page.FindAll("[data-testid='credential-row']").Should().ContainSingle());
        await page.Find(".credential-actions button").ClickAsync(new());
        await dialogs.WaitForAssertionAsync(() => dialogs.FindAll("[data-testid='edit-credential-access']").Should().ContainSingle());
        await dialogs.Find("[data-testid='edit-credential-access']").ClickAsync(new());

        await dialogs.WaitForAssertionAsync(() => transport.AccessLookups.Should().Equal($"/api/v2/account/integration-credentials/{transport.HttpCredentialId}/access-requests"));
        dialogs.FindAll("[data-testid='access-edit-error']").Should().BeEmpty();
        dialogs.FindAll("[data-testid^='access-remove-tenant-']").Should().HaveCount(count);
        dialogs.Find("[data-testid='access-add-tenant-select']").TextContent.Should().Contain("Tenant choice 48");
        await dialogs.Find("[data-testid='permission-scope']").ChangeAsync("server");
        foreach (var permission in transport.HttpInstancePermissions)
            dialogs.Find($"[data-testid='access-edit-instance-permission-{permission}']").HasAttribute("checked").Should().BeTrue();
        await dialogs.Find("[data-testid='access-close']").ClickAsync(new());
        await dialogs.Find("[data-testid='edit-credential-access']").ClickAsync(new());
        await dialogs.WaitForAssertionAsync(() => transport.AccessLookups.Should().HaveCount(2));
        dialogs.FindAll("[data-testid='access-edit-error']").Should().BeEmpty();
        transport.AccessLookups.Should().OnlyContain(path => path.Contains(transport.HttpCredentialId));
    }

    [Fact]
    public async Task Pending_create_cannot_close_back_or_reopen_and_its_secret_stays_in_its_acknowledgment()
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        Services.AddMudServices(options => options.PopoverOptions.CheckForPopoverProvider = false);
        using var transport = new CredentialTransport();
        Services.AddSingleton<IHttpClientFactory>(transport);
        SetRendererInfo(new RendererInfo("Server", true));
        var page = Render<IntegrationCredentials>();
        page.WaitForAssertion(() => Field<object>(page.Instance, "_authority").Should().NotBeNull());

        Call(page.Instance, "OpenCreate");
        Set(page.Instance, "_name", "Draft A");
        Set(page.Instance, "_step", 3);
        Set(page.Instance, "_createConfirmed", true);
        var pending = CallAsync(page.Instance, "CreateAsync");
        transport.PostRequested.Should().BeTrue();

        Call(page.Instance, "CloseCreate");
        CallWithArg(page.Instance, "CreateVisibleChanged", false);
        Call(page.Instance, "Previous");
        Call(page.Instance, "OpenCreate");
        Field<bool>(page.Instance, "_createOpen").Should().BeTrue();
        Field<int>(page.Instance, "_step").Should().Be(3);
        Field<string>(page.Instance, "_name").Should().Be("Draft A");

        transport.CompleteCreate("synthetic-one-time-secret");
        await pending;
        Field<int>(page.Instance, "_step").Should().Be(4);
        Field<string>(page.Instance, "_revealedSecret").Should().Be("synthetic-one-time-secret");
        Call(page.Instance, "CloseCreate");
        Field<string?>(page.Instance, "_revealedSecret").Should().BeNull();
        Call(page.Instance, "OpenCreate");
        Field<int>(page.Instance, "_step").Should().Be(0);
        Field<string?>(page.Instance, "_revealedSecret").Should().BeNull();
    }

    [Fact]
    public async Task Disposed_create_does_not_reveal_a_late_secret()
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        Services.AddMudServices(options => options.PopoverOptions.CheckForPopoverProvider = false);
        using var transport = new CredentialTransport();
        Services.AddSingleton<IHttpClientFactory>(transport);
        SetRendererInfo(new RendererInfo("Server", true));
        var page = Render<IntegrationCredentials>();
        page.WaitForAssertion(() => Field<object>(page.Instance, "_authority").Should().NotBeNull());
        Call(page.Instance, "OpenCreate");
        Set(page.Instance, "_name", "Draft A");
        Set(page.Instance, "_step", 3);
        Set(page.Instance, "_createConfirmed", true);
        var pending = CallAsync(page.Instance, "CreateAsync");

        page.Instance.Dispose();
        transport.CompleteCreate("synthetic-one-time-secret");
        await pending;

        Field<string?>(page.Instance, "_revealedSecret").Should().BeNull();
    }

    [Fact]
    public async Task Rejected_create_keeps_the_draft_for_correction()
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        Services.AddMudServices(options => options.PopoverOptions.CheckForPopoverProvider = false);
        using var transport = new CredentialTransport();
        Services.AddSingleton<IHttpClientFactory>(transport);
        SetRendererInfo(new RendererInfo("Server", true));
        var page = Render<IntegrationCredentials>();
        page.WaitForAssertion(() => Field<object>(page.Instance, "_authority").Should().NotBeNull());
        Call(page.Instance, "OpenCreate");
        Set(page.Instance, "_name", "Draft A");
        Set(page.Instance, "_step", 3);
        Set(page.Instance, "_createConfirmed", true);
        var pending = CallAsync(page.Instance, "CreateAsync");

        transport.RejectCreate();
        await pending;

        Field<string>(page.Instance, "_name").Should().Be("Draft A");
        Field<int>(page.Instance, "_step").Should().Be(0);
        Field<string>(page.Instance, "_error").Should().Contain("credential name").And.Contain("synthetic-validation");
    }

    [Theory]
    [InlineData(null, null, null, false)]
    [InlineData("7", null, 7, false)]
    [InlineData(null, "7", 7, false)]
    [InlineData("7", "7", 7, false)]
    [InlineData("7", "8", null, true)]
    [InlineData("invalid", null, null, true)]
    [InlineData(null, "-1", null, true)]
    [InlineData("", "7", null, true)]
    public void Tenant_aliases_resolve_consistently_and_conflicting_or_invalid_links_are_explicit(string? snake, string? camel, int? expected, bool invalid)
    {
        var result = IntegrationCredentials.ResolveTenantContext(snake, camel);
        result.TenantId.Should().Be(expected);
        (result.Error is not null).Should().Be(invalid);
    }

    [Fact]
    public async Task Inactive_cleanup_uses_only_explicit_visible_selection_and_retains_partial_failures()
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        Services.AddMudServices(options => options.PopoverOptions.CheckForPopoverProvider = false);
        using var transport = new CredentialTransport { IncludeCredentials = true, FailDeleteId = "revoked-fail" };
        Services.AddSingleton<IHttpClientFactory>(transport);
        SetRendererInfo(new RendererInfo("Server", true));
        var page = Render<IntegrationCredentials>();
        page.WaitForAssertion(() => Field<object>(page.Instance, "_authority").Should().NotBeNull());
        var selected = Field<HashSet<string>>(page.Instance, "_selectedInactive");
        selected.UnionWith(["active", "revoked-ok", "revoked-fail"]);
        Call(page.Instance, "ConfirmDeleteSelected");
        await CallAsync(page.Instance, "RevokeAsync");
        transport.DeletedIds.Should().BeEquivalentTo(["revoked-ok", "revoked-fail"]);
        Field<string>(page.Instance, "_managementError").Should().Contain("1 credential(s)");
        selected.Should().Contain("revoked-fail").And.NotContain("revoked-ok");
        var credentials = ((System.Collections.IEnumerable)Field<object>(page.Instance, "_credentials")).Cast<object>().ToArray();
        credentials.Select(credential => credential.GetType().GetProperty("Id")!.GetValue(credential)).Should().BeEquivalentTo(["active", "revoked-fail", "expired-unselected"]);

        transport.FailDeleteId = null;
        Call(page.Instance, "SetStatusFilter", "Expired");
        selected.Should().BeEmpty();
        selected.Add("revoked-fail"); // Even stale caller selection cannot include a hidden row in the batch.
        Call(page.Instance, "ConfirmDeleteSelected");
        Field<bool>(page.Instance, "_revokeOpen").Should().BeFalse();
        transport.DeletedIds.Should().HaveCount(2);
        Call(page.Instance, "SetStatusFilter", "All");
        selected.Add("revoked-fail");
        Call(page.Instance, "ConfirmDeleteSelected");
        await CallAsync(page.Instance, "RevokeAsync");
        selected.Should().BeEmpty();
        var remaining = ((System.Collections.IEnumerable)Field<object>(page.Instance, "_credentials")).Cast<object>();
        remaining.Select(credential => credential.GetType().GetProperty("Id")!.GetValue(credential)).Should().BeEquivalentTo(["active", "expired-unselected"]);
    }

    [Fact]
    public async Task Delayed_refresh_preserves_acknowledged_delete_revoke_and_failed_cleanup_rows()
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        Services.AddMudServices(options => options.PopoverOptions.CheckForPopoverProvider = false);
        using var transport = new CredentialTransport { IncludeCredentials = true, FailDeleteId = "revoked-fail" };
        Services.AddSingleton<IHttpClientFactory>(transport);
        SetRendererInfo(new RendererInfo("Server", true));
        var page = Render<IntegrationCredentials>();
        page.WaitForAssertion(() => Field<object>(page.Instance, "_authority").Should().NotBeNull());
        transport.PauseNextList();
        var refresh = CallAsync(page.Instance, "LoadAsync");
        transport.DelayedListRequested.Should().BeTrue();

        var selected = Field<HashSet<string>>(page.Instance, "_selectedInactive");
        selected.UnionWith(["revoked-ok", "revoked-fail"]);
        Call(page.Instance, "ConfirmDeleteSelected");
        await CallAsync(page.Instance, "RevokeAsync");
        Field<string>(page.Instance, "_managementError").Should().Contain("1 credential(s)");
        selected.Should().Equal("revoked-fail");
        var active = ((System.Collections.IEnumerable)Field<object>(page.Instance, "_credentials")).Cast<object>()
            .Single(credential => (string)credential.GetType().GetProperty("Id")!.GetValue(credential)! == "active");
        Call(page.Instance, "ConfirmRevoke", active);
        await CallAsync(page.Instance, "RevokeAsync");

        transport.CompleteDelayedList();
        await refresh;
        var credentials = ((System.Collections.IEnumerable)Field<object>(page.Instance, "_credentials")).Cast<object>().ToArray();
        credentials.Select(credential => credential.GetType().GetProperty("Id")!.GetValue(credential))
            .Should().BeEquivalentTo(["active", "revoked-fail", "expired-unselected"]);
        active = credentials.Single(credential => (string)credential.GetType().GetProperty("Id")!.GetValue(credential)! == "active");
        active.GetType().GetProperty("RevokedAtUtc")!.GetValue(active).Should().NotBeNull();
        selected.Should().Equal("revoked-fail");
        transport.DeletedIds.Should().BeEquivalentTo(["revoked-ok", "revoked-fail"]);
        transport.RevokedIds.Should().Equal("active");
    }

    [Fact]
    public async Task Selecting_and_removing_tenant_access_invalidates_create_confirmation()
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        Services.AddMudServices(options => options.PopoverOptions.CheckForPopoverProvider = false);
        using var transport = new CredentialTransport();
        Services.AddSingleton<IHttpClientFactory>(transport);
        SetRendererInfo(new RendererInfo("Server", true));
        var page = Render<IntegrationCredentials>();
        page.WaitForAssertion(() => Field<object>(page.Instance, "_authority").Should().NotBeNull());
        Call(page.Instance, "OpenCreate");
        Set(page.Instance, "_createConfirmed", true);
        Call(page.Instance, "SetTenantPermission", 7, "telemetry.read", true);
        Field<bool>(page.Instance, "_createConfirmed").Should().BeFalse();
        Set(page.Instance, "_createConfirmed", true);
        Call(page.Instance, "RemoveTenant", 7);
        Field<bool>(page.Instance, "_createConfirmed").Should().BeFalse();
        Field<HashSet<(int TenantId, string Permission)>>(page.Instance, "_selectedGrants").Should().BeEmpty();
        await Task.CompletedTask;
    }

    [Fact]
    public async Task Expired_secret_handoff_clears_the_secret_and_allows_the_setup_to_close()
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        Services.AddMudServices(options => options.PopoverOptions.CheckForPopoverProvider = false);
        using var transport = new CredentialTransport { IncludeHttpMcpCredential = true, AcknowledgementStatus = HttpStatusCode.Conflict };
        Services.AddSingleton<IHttpClientFactory>(transport);
        SetRendererInfo(new RendererInfo("Server", true));
        var page = Render<IntegrationCredentials>();
        page.WaitForAssertion(() => Field<object>(page.Instance, "_authority").Should().NotBeNull());
        Call(page.Instance, "OpenCreate"); Set(page.Instance, "_purpose", IntegrationCredentialPurpose.HttpMcp);
        Set(page.Instance, "_name", "Synthetic handoff"); Set(page.Instance, "_step", 4); Set(page.Instance, "_createConfirmed", true);
        Set(page.Instance, "_setupReady", true);
        transport.CompleteCreate("synthetic-one-time-secret");
        await CallAsync(page.Instance, "CreateAsync"); await CallAsync(page.Instance, "StoreSecretAsync");
        Field<bool>(page.Instance, "_handoffExpired").Should().BeTrue();
        Field<string?>(page.Instance, "_revealedSecret").Should().BeNull();
        Field<string>(page.Instance, "_error").Should().Contain("expired");
        Call(page.Instance, "CloseCreate"); Field<bool>(page.Instance, "_createOpen").Should().BeFalse();
    }

    [Fact]
    public async Task Http_credential_acknowledgment_and_details_refresh_current_admission_without_revealing_stored_secrets()
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        Services.AddMudServices(options => options.PopoverOptions.CheckForPopoverProvider = false);
        using var transport = new CredentialTransport { IncludeHttpMcpCredential = true, Admission = Admission(false) };
        Services.AddSingleton<IHttpClientFactory>(transport);
        SetRendererInfo(new RendererInfo("Server", true));
        var page = Render<IntegrationCredentials>();
        page.WaitForAssertion(() => Field<object>(page.Instance, "_authority").Should().NotBeNull());
        Call(page.Instance, "OpenCreate");
        Set(page.Instance, "_purpose", IntegrationCredentialPurpose.HttpMcp);
        Set(page.Instance, "_name", "Bounded HTTP reader");
        Set(page.Instance, "_step", 4); Set(page.Instance, "_createConfirmed", true);
        Set(page.Instance, "_setupReady", true);
        transport.CompleteCreate("synthetic-one-time-secret");
        await CallAsync(page.Instance, "CreateAsync");
        var configured = Field<CredentialMcpAdmission>(page.Instance, "_createdAdmission");
        configured.EffectiveAdmission.Should().OnlyContain(x => x.ApplicationGrantConfigured && !x.AuthorizationAdmitted);
        var view = Render<CredentialAdmissionView>(p => p.Add(x => x.Admission, configured));
        view.Markup.Should().Contain("Matching Production operator policies").And.Contain("Current durable owner permission")
            .And.Contain("sample coverage").And.Contain("Runtime readiness and capabilities remain unchecked")
            .And.Contain("2030-04-01T10:11:12.000000Z").And.NotContain("synthetic-one-time-secret");
        Call(page.Instance, "CloseCreate");
        var credential = ((System.Collections.IEnumerable)Field<object>(page.Instance, "_credentials")).Cast<object>().Single();
        transport.Admission = Admission(true);
        await (Task)page.Instance.GetType().GetMethod("OpenDetailAsync", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(page.Instance, [credential])!;
        var refreshed = Field<CredentialMcpAdmission>(page.Instance, "_detailAdmission");
        refreshed.EffectiveAdmission.Should().OnlyContain(x => x.AuthorizationAdmitted && x.PolicyAllowed == true);
        var refreshedView = Render<CredentialAdmissionView>(p => p.Add(x => x.Admission, refreshed));
        refreshedView.Markup.Should().Contain("dispatch readiness not checked").And.NotContain("synthetic-one-time-secret");
        transport.Admission = Admission(false) with { CredentialState = "revoked", AuthenticationStatus = "delegated_identity_revoked" };
        await (Task)page.Instance.GetType().GetMethod("RefreshAdmissionAsync", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(page.Instance, ["one", false, null])!;
        Field<CredentialMcpAdmission>(page.Instance, "_detailAdmission").CredentialState.Should().Be("revoked");
    }

    [Fact]
    public void Details_dialog_preserves_search_and_replaces_stale_admission_when_refresh_is_unavailable()
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        Services.AddMudServices(options => options.PopoverOptions.CheckForPopoverProvider = false);
        using var transport = new CredentialTransport { IncludeHttpMcpCredential = true, Admission = Admission(true) };
        Services.AddSingleton<IHttpClientFactory>(transport);
        Services.GetRequiredService<NavigationManager>().NavigateTo("/account/integration-credentials?tab=credentials");
        SetRendererInfo(new RendererInfo("Server", true));
        var dialogs = Render<MudDialogProvider>();
        var page = Render<IntegrationCredentials>();
        page.WaitForAssertion(() => page.FindAll("[data-testid='credential-row']").Should().ContainSingle());
        page.Find("[data-testid='credential-search']").Input("Bounded");
        page.Find(".credential-actions button").Click();

        dialogs.WaitForAssertion(() => dialogs.Find("[data-testid='credential-detail']").TextContent
            .Should().Contain("HTTP MCP server").And.Contain("Exact expiry (UTC)").And.Contain("https://mcp.example.test/mcp")
            .And.Contain("Authorization admitted").And.NotContain("synthetic-one-time-secret"));
        dialogs.Find("[role='dialog']").GetAttribute("aria-label").Should().Be("Credential details");
        transport.Admission = null;
        dialogs.Find("[data-testid='refresh-credential-admission']").Click();
        dialogs.WaitForAssertion(() => dialogs.Find("[data-testid='credential-admission']").TextContent
            .Should().Contain("Current admission is unavailable or not checked").And.NotContain("Authorization admitted"));

        dialogs.Find("[data-testid='close-credential-details']").Click();
        dialogs.WaitForAssertion(() => dialogs.FindAll("[data-testid='credential-detail']").Should().BeEmpty());
        page.Find("[data-testid='credential-search']").GetAttribute("value").Should().Be("Bounded");
        page.FindAll("[data-testid='credential-row']").Should().ContainSingle();
    }

    [Fact]
    public async Task Applied_access_refreshes_list_details_and_admission_and_cannot_be_replaced_by_an_older_list_response()
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        Services.AddMudServices(options => options.PopoverOptions.CheckForPopoverProvider = false);
        using var transport = new CredentialTransport { IncludeHttpMcpCredential = true, Admission = Admission(false) };
        Services.AddSingleton<IHttpClientFactory>(transport);
        Services.GetRequiredService<NavigationManager>().NavigateTo("/account/integration-credentials?tab=credentials");
        SetRendererInfo(new RendererInfo("Server", true));
        var dialogs = Render<MudDialogProvider>();
        var page = Render<IntegrationCredentials>();
        page.WaitForAssertion(() => page.FindAll("[data-testid='credential-row']").Should().ContainSingle());
        page.Find(".credential-actions button").Click();
        dialogs.WaitForAssertion(() => dialogs.Find(".credential-section-heading").TextContent.Should().Contain("1 tenant grants"));

        transport.PauseNextList();
        var oldRefresh = CallAsync(page.Instance, "LoadAsync");
        transport.DelayedListRequested.Should().BeTrue();
        IntegrationPairingGrant[] grants = [new(17, "flow.read"), new(18, "flow.read")];
        transport.HttpGrants = grants;
        transport.HttpInstancePermissions = ["mcp.discovery.read"];
        transport.Admission = Admission(false) with { ConfiguredGrants = grants, ConfiguredInstancePermissions = transport.HttpInstancePermissions };
        var proposal = new ReviewedMcpAccessProposal("synthetic-request", "Bounded HTTP reader", "reconcile",
            transport.Admission.CredentialExpiresAtUtc, grants, transport.HttpInstancePermissions, [], "one");
        var request = new ReviewedMcpAccessRequest(proposal.RequestId, "consumed", "https://netratel.example.test/account/integration-credentials",
            null, proposal, "https://mcp.example.test/mcp", "prod", "Production", "synthetic-owner", "one", 3, "synthetic-reviewed-hash");
        var receipt = new ReviewedMcpAccessReceipt(request, "one", proposal.ExpiresAtUtc, "active", grants, transport.HttpInstancePermissions,
            transport.Admission.EffectiveAdmission, transport.Admission.RemainingPrerequisites, "Inspect current admission.");
        var appliedCallback = EventCallback.Factory.Create<ReviewedMcpAccessReceipt>(page.Instance, saved =>
            (Task)page.Instance.GetType().GetMethod("AccessAppliedAsync", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(page.Instance, [saved])!);
        await page.InvokeAsync(() => appliedCallback.InvokeAsync(receipt));

        transport.CompleteDelayedList();
        await oldRefresh;
        page.WaitForAssertion(() => page.Find(".credential-secondary").TextContent.Should().Be("2 tenant grants · 1 server grants"));
        dialogs.WaitForAssertion(() => dialogs.Find(".credential-section-heading").TextContent.Should().Contain("2 tenant grants · 1 server grants"));
        dialogs.Find("[data-testid='credential-admission']").TextContent.Should().Contain("Matching Production operator policies");
        Field<CredentialMcpAdmission>(page.Instance, "_detailAdmission").ConfiguredGrants.Should().BeEquivalentTo(grants);
        Field<CredentialMcpAdmission>(page.Instance, "_detailAdmission").ConfiguredInstancePermissions.Should().Equal("mcp.discovery.read");
        // Backdrop close clears the page only through the dialog's completed VisibleChanged callback.
        // Wait for that callback and provider removal before reopening the same inline dialog.
        await dialogs.Find(".mud-overlay").ClickAsync(new());
        await page.WaitForAssertionAsync(() => Field<object?>(page.Instance, "_detail").Should().BeNull());
        await dialogs.WaitForAssertionAsync(() => dialogs.FindAll("[role='dialog']").Should().BeEmpty());
        await page.Find(".credential-actions button").ClickAsync(new());
        dialogs.WaitForAssertion(() => dialogs.Find(".credential-section-heading").TextContent.Should().Contain("2 tenant grants · 1 server grants"));
    }

    private static CredentialMcpAdmission Admission(bool admitted) => new("one", DateTimeOffset.Parse("2026-10-18T12:00:00Z"), "active",
        "current_credential_valid", "https://mcp.example.test/mcp", "prod", "Production", DateTimeOffset.Parse("2030-04-01T10:11:12Z"),
        [new(17, "flow.read")], [], [new(new(17, "netratel_flows", "list"), "netratel.mcp.observe", ["Operator"], true, admitted, admitted,
            admitted ? null : "tenant_not_authorized", []) { OwnerPermissionGranted = true, AuthorizationAdmitted = admitted }],
        admitted ? ["Dispatch rechecks runtime readiness."] : ["Matching Production operator policies are a separate prerequisite."],
        "Use the independently reviewed request, inspect and resume flow.");

    private static T Field<T>(object instance, string name) =>
        (T)instance.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(instance)!;

    private static void Set(object instance, string name, object value) =>
        instance.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(instance, value);

    private static void Call(object instance, string name, params object[] arguments) =>
        instance.GetType().GetMethod(name, BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(instance, arguments);

    private static void CallWithArg(object instance, string name, object value) =>
        instance.GetType().GetMethod(name, BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(instance, [value]);

    private static Task CallAsync(object instance, string name) =>
        (Task)instance.GetType().GetMethod(name, BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(instance, null)!;

    private sealed class NoPairingApi : IPairingApiClient
    {
        public Task<PairingConnectionDto[]> ListAsync(CancellationToken ct = default) => Task.FromResult(Array.Empty<PairingConnectionDto>());
        public Task<PairingCodeResponse> GenerateCodeAsync(CancellationToken ct = default) => throw new NotSupportedException();
        public Task<PairingConnectionDto> ConnectAsync(PairingConnectRequest request, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<PairingDirectories> DirectoryAsync(string pairId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<PairingConnectionDto> SaveAsync(PairingMapping mapping, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<PairingTestResult> TestAsync(PairingConnectionDto connection, CancellationToken ct = default) => throw new NotSupportedException();
        public Task DeleteAsync(PairingConnectionDto connection, CancellationToken ct = default) => throw new NotSupportedException();
    }

    private sealed class CredentialTransport : HttpMessageHandler, IHttpClientFactory
    {
        private readonly TaskCompletionSource<HttpResponseMessage> _create = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool PostRequested { get; private set; }
        public bool IncludeCredentials { get; set; }
        public bool IncludeHttpMcpCredential { get; set; }
        public HttpStatusCode AcknowledgementStatus { get; set; } = HttpStatusCode.NoContent;
        public string HttpCredentialId { get; set; } = "one";
        public List<string> AccessLookups { get; } = [];
        public IReadOnlyList<IntegrationPairingGrant> HttpGrants { get; set; } = [new(17, "flow.read")];
        public IReadOnlyList<string> HttpInstancePermissions { get; set; } = [];
        public CredentialMcpAdmission? Admission { get; set; }
        public IntegrationPairingFailure? SetupFailure { get; set; }
        public IntegrationCredentialOwner? Owner { get; set; }
        public string? FailDeleteId { get; set; }
        public List<string> DeletedIds { get; } = [];
        public List<string> RevokedIds { get; } = [];
        private bool _pauseNextList;
        private TaskCompletionSource<HttpResponseMessage>? _delayedList;
        private HttpResponseMessage? _delayedSnapshot;
        public bool DelayedListRequested => _delayedSnapshot is not null;
        public void PauseNextList()
        {
            _pauseNextList = true;
            _delayedList = new(TaskCreationOptions.RunContinuationsAsynchronously);
        }
        public void CompleteDelayedList() => _delayedList!.SetResult(_delayedSnapshot!);
        public HttpClient CreateClient(string name) => new(this, disposeHandler: false) { BaseAddress = new Uri("https://api.example.test") };
        public void CompleteCreate(string secret) => _create.SetResult(new HttpResponseMessage(HttpStatusCode.Created)
        {
            Content = JsonContent.Create(new { credentialId = "one", publicId = "one", tokenPrefix = "one", secret, expiresAtUtc = DateTimeOffset.UtcNow.AddDays(1) })
        });
        public void RejectCreate() => _create.SetResult(new HttpResponseMessage(HttpStatusCode.BadRequest)
        {
            Content = JsonContent.Create(IntegrationPairingFailure.ForCode("integration_name_invalid", "connection") with
            { Field = "name", CorrelationId = "synthetic-validation" })
        });
        private static object Credential(string id, DateTimeOffset expiresAt, DateTimeOffset? revokedAt) => new {
            id, publicId = id, tokenPrefix = "synthetic", name = id, purpose = 0, resource = (string?)null,
            createdAtUtc = DateTimeOffset.UtcNow.AddDays(-2), expiresAtUtc = expiresAt, revokedAtUtc = revokedAt,
            lastUsedAtUtc = (DateTimeOffset?)null, grants = Array.Empty<object>(), instancePermissions = Array.Empty<string>() };
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("/setup/preflight", StringComparison.Ordinal))
                return Task.FromResult(SetupFailure is null ? new HttpResponseMessage(HttpStatusCode.NoContent) :
                    new HttpResponseMessage(HttpStatusCode.Forbidden) { Content = JsonContent.Create(SetupFailure) });
            if (request.RequestUri!.AbsolutePath.EndsWith("/base-policies", StringComparison.Ordinal)) return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(Array.Empty<NetRatel.Application.Operations.McpIntegrationPolicy>()) });
            if (request.RequestUri!.AbsolutePath.EndsWith("/access-requests", StringComparison.Ordinal))
            {
                var path = request.RequestUri.AbsolutePath;
                AccessLookups.Add(path);
                return Task.FromResult(path.Contains("/" + HttpCredentialId + "/", StringComparison.Ordinal)
                    ? new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(Array.Empty<ReviewedMcpAccessRequest>()) }
                    : new HttpResponseMessage(HttpStatusCode.BadRequest) { Content = JsonContent.Create(IntegrationPairingFailure.ForCode("review_credential_id_invalid", "list") with { CorrelationId = "synthetic-invalid-id-trace" }) });
            }
            if (request.RequestUri!.AbsolutePath.EndsWith("/admission", StringComparison.Ordinal))
                return Task.FromResult(new HttpResponseMessage(Admission is null ? HttpStatusCode.ServiceUnavailable : HttpStatusCode.OK) { Content = JsonContent.Create(Admission) });
            if (request.Method == HttpMethod.Post && request.RequestUri!.AbsolutePath.EndsWith("/acknowledge", StringComparison.Ordinal)) return Task.FromResult(new HttpResponseMessage(AcknowledgementStatus));
            if (request.Method == HttpMethod.Delete)
            {
                var id = request.RequestUri!.AbsolutePath.Split('/')[^1];
                DeletedIds.Add(id);
                return Task.FromResult(new HttpResponseMessage(id == FailDeleteId ? HttpStatusCode.ServiceUnavailable : HttpStatusCode.NoContent));
            }
            if (request.RequestUri!.AbsolutePath == "/api/v2/access/self")
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(new { isInstanceAdministrator = false }) });
            if (request.Method == HttpMethod.Post && request.RequestUri!.AbsolutePath.EndsWith("/revoke", StringComparison.Ordinal))
            {
                RevokedIds.Add(request.RequestUri.AbsolutePath.Split('/')[^2]);
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NoContent));
            }
            if (request.Method == HttpMethod.Post)
            {
                PostRequested = true;
                return _create.Task;
            }
            if (request.RequestUri!.AbsolutePath.EndsWith("/authority", StringComparison.Ordinal))
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = JsonContent.Create(new { tenants = IncludeHttpMcpCredential ? Enumerable.Range(17, 32).Select(id => new { tenantId = id, name = $"Tenant choice {id}", permissions = new[] { new { id = "flow.read", label = "Read flows", description = "Read flows" } } }).ToArray() : [], instancePermissions = HttpInstancePermissions.Select(id => new { id, label = id, description = id }).ToArray(), configuredHttpMcpServerUrl = "https://mcp.example.test/mcp", owner = Owner, canOpenAccess = Owner is not null })
                });
            var now = DateTimeOffset.UtcNow;
            object[] credentials = IncludeHttpMcpCredential ? [new {
                id = HttpCredentialId, publicId = "one", tokenPrefix = "synthetic", name = "Bounded HTTP reader", purpose = 1,
                resource = "https://mcp.example.test/mcp", createdAtUtc = now, expiresAtUtc = now.AddDays(1),
                revokedAtUtc = (DateTimeOffset?)null, lastUsedAtUtc = (DateTimeOffset?)null,
                grants = HttpGrants, instancePermissions = HttpInstancePermissions
            }] : IncludeCredentials ? new[] {
                Credential("active", now.AddDays(1), null), Credential("revoked-ok", now.AddDays(1), now),
                Credential("revoked-fail", now.AddDays(1), now), Credential("expired-unselected", now.AddDays(-1), null) } : [];
            var snapshot = new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(credentials) };
            if (_pauseNextList)
            {
                _pauseNextList = false; _delayedSnapshot = snapshot;
                return _delayedList!.Task;
            }
            return Task.FromResult(snapshot);
        }
    }
}
