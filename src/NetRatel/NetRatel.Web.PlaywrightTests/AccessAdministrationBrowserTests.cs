using Microsoft.Extensions.DependencyInjection;
using Microsoft.Playwright;
using NetRatel.Infrastructure.Identity.Authorization;
using NetRatel.Shared.Contracts.Access;
using NetRatel.Web.Services.Access;
using NetRatel.Web.Services.OperatorPolicy;

namespace NetRatel.Web.PlaywrightTests;

[Collection(PlaywrightCollection.Name)]
[Trait("Category", "BrowserAcceptance")]
public sealed class AccessAdministrationBrowserTests(ClientsManagementBrowserFixture browser) : IClassFixture<ClientsManagementBrowserFixture>
{
    [Theory]
    [InlineData(1366, 900, "dark")]
    [InlineData(390, 844, "light")]
    [InlineData(1366, 900, "light")]
    [InlineData(390, 844, "dark")]
    public async Task Access_workspace_stays_in_view_and_category_selection_excludes_sensitive_permissions(int width, int height, string theme)
    {
        var api = new SampleAccessApi();
        await using var host = await ClientsManagementFixtureHost.StartAsync(services =>
        {
            services.AddSingleton<IAccessAdministrationApiService>(api);
            services.AddScoped<IMcpOperatorPolicyApiService, McpOperatorPolicyApiService>();
        });
        await using var context = await browser.Browser.NewContextAsync(new() { ViewportSize = new() { Width = width, Height = height } });
        var page = await context.NewPageAsync();
        await page.AddInitScriptAsync($"localStorage.setItem('netratel.theme.preference', '{theme}');");
        var browserErrors = new List<string>();
        page.PageError += (_, error) => browserErrors.Add(error);
        await page.GotoAsync(host.BaseAddress + "/admin/access", new() { WaitUntil = WaitUntilState.DOMContentLoaded });
        try
        {
            await page.GetByTestId("access-administration-client-ready").WaitForAsync(new() { State = WaitForSelectorState.Attached, Timeout = 90_000 });
        }
        catch (TimeoutException error)
        {
            await CaptureAsync(page, $"access-startup-failure-{width}-{theme}");
            throw new InvalidOperationException(string.Join(Environment.NewLine, browserErrors.Concat(host.StartupServerDiagnostics)), error);
        }
        await Assertions.Expect(page.GetByRole(AriaRole.Heading, new() { Name = "Identity & access" })).ToBeVisibleAsync();
        await Assertions.Expect(page.Locator("html")).ToHaveAttributeAsync("data-netratel-theme", theme);
        var topTabs = page.Locator(".access-workspace-tabs").GetByRole(AriaRole.Tablist).First.GetByRole(AriaRole.Tab);
        Assert.Equal(6, await topTabs.CountAsync());
        foreach (var tab in await topTabs.AllAsync())
            await Assertions.Expect(tab).ToBeInViewportAsync();
        Assert.True(await page.EvaluateAsync<bool>("document.documentElement.scrollWidth <= window.innerWidth + 1"));
        await CheckIndicatorsAsync(page.GetByTestId("access-users-tabs"), "Create user", "Local accounts", "OIDC accounts", "Create user");
        await CaptureAsync(page, $"access-users-{width}-{theme}");

        var workspaceHeader = page.Locator(".access-workspace-header");
        var headerBefore = await workspaceHeader.BoundingBoxAsync();
        await page.Locator(".access-workspace-tabs > .mud-tabs-panels").EvaluateAsync("panel => panel.scrollTop = panel.scrollHeight");
        var headerAfter = await workspaceHeader.BoundingBoxAsync();
        Assert.Equal(headerBefore!.Y, headerAfter!.Y, precision: 1);
        await page.GetByRole(AriaRole.Tab, new() { Name = "OIDC accounts", Exact = true }).ClickAsync();
        var providerUsers = page.GetByTestId("access-oidc-users");
        await Assertions.Expect(providerUsers.GetByText("Example OIDC operator", new() { Exact = true })).ToBeVisibleAsync();
        await Assertions.Expect(providerUsers.GetByText("Provider managed", new() { Exact = true })).ToBeVisibleAsync();
        await CaptureAsync(page, $"access-oidc-users-{width}-{theme}");
        await page.GetByLabel("Search OIDC accounts", new() { Exact = true }).FillAsync("unmatched-synthetic-operator");
        await Assertions.Expect(providerUsers.GetByText("Example OIDC operator", new() { Exact = true })).ToHaveCountAsync(0);

        await page.GetByRole(AriaRole.Tab, new() { Name = "Assignments", Exact = true }).ClickAsync();
        var assignments = page.GetByRole(AriaRole.Tabpanel, new() { Name = "Assignments", Exact = true });
        await CheckIndicatorsAsync(assignments.GetByTestId("assignment-directory"), "Local accounts", "OIDC accounts");
        await Assertions.Expect(assignments.GetByLabel("Find an OIDC user", new() { Exact = true })).ToHaveValueAsync("");
        await Assertions.Expect(assignments.GetByTestId("access-user-example-oidc")).ToBeVisibleAsync();
        await assignments.GetByRole(AriaRole.Tab, new() { Name = "Local accounts", Exact = true }).ClickAsync();
        await assignments.GetByTestId("access-user-example-principal").ClickAsync();
        await Assertions.Expect(assignments.GetByTestId("access-assignment-scope")).ToHaveTextAsync("Example tenant");
        await CaptureAsync(page, $"access-assignments-{width}-{theme}");

        await page.Locator(".access-workspace .mud-tab").GetByText("Roles & permissions", new() { Exact = true }).ClickAsync();
        await page.GetByRole(AriaRole.Button, new() { Name = "New role", Exact = true }).ClickAsync();
        var dialog = page.GetByRole(AriaRole.Dialog);
        await dialog.GetByLabel("Role name", new() { Exact = true }).FillAsync("Tenant flow editor");
        await dialog.GetByRole(AriaRole.Tab, new() { Name = "Permissions", Exact = true }).ClickAsync();
        await dialog.GetByText("Automation", new() { Exact = true }).ClickAsync();
        await dialog.GetByRole(AriaRole.Button, new() { Name = "Select standard permissions" }).ClickAsync();
        await Assertions.Expect(dialog.GetByRole(AriaRole.Checkbox, new() { Name = "Read flows" })).ToBeCheckedAsync();
        await Assertions.Expect(dialog.GetByRole(AriaRole.Checkbox, new() { Name = "Execute flows" })).Not.ToBeCheckedAsync();
        await Assertions.Expect(dialog.GetByRole(AriaRole.Checkbox, new() { Name = "Publish flows" })).Not.ToBeCheckedAsync();
        await dialog.GetByLabel("Search permissions", new() { Exact = true }).FillAsync("Automation");
        await Assertions.Expect(dialog.GetByText("Tenants", new() { Exact = true })).ToHaveCountAsync(0);
        await dialog.GetByRole(AriaRole.Checkbox, new() { Name = "Execute flows" }).EvaluateAsync("element => element.scrollIntoView({ block: 'center' })");
        await CaptureAsync(page, $"access-permissions-{width}-{theme}");
        await dialog.GetByRole(AriaRole.Button, new() { Name = "Apply changes" }).ClickAsync();
        await Assertions.Expect(dialog).ToBeHiddenAsync();
        Assert.Equal(new[] { NetRatelPermissions.FlowEdit, NetRatelPermissions.FlowRead }, api.Saved?.Permissions);

        await page.GetByRole(AriaRole.Button, new() { Name = "Edit permissions", Exact = true }).ClickAsync();
        var identityHeight = await dialog.EvaluateAsync<int>("element => element.offsetHeight");
        await dialog.GetByRole(AriaRole.Tab, new() { Name = "Resource scope", Exact = true }).ClickAsync();
        await Assertions.Expect(dialog.GetByText("3 selected", new() { Exact = true })).ToBeVisibleAsync();
        Assert.Equal(identityHeight, await dialog.EvaluateAsync<int>("element => element.offsetHeight"));
        await CaptureAsync(page, $"access-role-scope-{width}-{theme}");
        await dialog.GetByRole(AriaRole.Button, new() { Name = "Choose clients", Exact = true }).ClickAsync();
        var picker = page.GetByRole(AriaRole.Dialog).Last;
        await Assertions.Expect(picker.GetByText("App Server 01", new() { Exact = true }).First).ToBeVisibleAsync();
        await CaptureAsync(page, $"access-role-client-picker-{width}-{theme}");
        await picker.GetByRole(AriaRole.Button, new() { Name = "Cancel", Exact = true }).ClickAsync();
        await dialog.GetByRole(AriaRole.Tab, new() { Name = "Sensors", Exact = true }).ClickAsync();
        await Assertions.Expect(dialog.GetByText("Example uptime sensor", new() { Exact = true })).ToBeVisibleAsync();
        await dialog.GetByRole(AriaRole.Tab, new() { Name = "Credentials", Exact = true }).ClickAsync();
        await Assertions.Expect(dialog.GetByText("1 selected", new() { Exact = true })).ToBeVisibleAsync();
        await Assertions.Expect(dialog.GetByText("Example saved account", new() { Exact = true })).ToBeVisibleAsync();
        await dialog.GetByRole(AriaRole.Tab, new() { Name = "Review", Exact = true }).ClickAsync();
        var reviewSearch = dialog.GetByLabel("Search permission changes", new() { Exact = true });
        await reviewSearch.FillAsync("unmatched-permission");
        await Assertions.Expect(dialog.GetByText("No matching permissions", new() { Exact = true })).ToBeVisibleAsync();
        await reviewSearch.FillAsync(NetRatelPermissions.FlowRead);
        await Assertions.Expect(dialog.GetByRole(AriaRole.Row).Filter(new() { HasText = NetRatelPermissions.FlowRead })).ToContainTextAsync("Unchanged");
        await Assertions.Expect(dialog.GetByText("Group assignments · 1 total", new() { Exact = false })).ToBeVisibleAsync();
        await CaptureAsync(page, $"access-role-review-{width}-{theme}");
        await dialog.GetByRole(AriaRole.Button, new() { Name = "Cancel", Exact = true }).ClickAsync();

        await page.GetByRole(AriaRole.Tab, new() { Name = "Groups", Exact = true }).ClickAsync();
        var groups = page.GetByRole(AriaRole.Tabpanel, new() { Name = "Groups", Exact = true });
        await groups.GetByRole(AriaRole.Button, new() { Name = "Example support group", Exact = true }).ClickAsync();
        await Assertions.Expect(groups.GetByText("Example analyst", new() { Exact = true })).ToBeVisibleAsync();
        await Assertions.Expect(groups.GetByText("Example observer", new() { Exact = true })).ToBeVisibleAsync();
        await CaptureAsync(page, $"access-groups-{width}-{theme}");
        await groups.GetByRole(AriaRole.Button, new() { Name = "Add member", Exact = true }).ClickAsync();
        await Assertions.Expect(dialog.GetByRole(AriaRole.Button, new() { Name = "Apply", Exact = true })).ToBeDisabledAsync();
        await dialog.GetByRole(AriaRole.Button, new() { Name = "Cancel", Exact = true }).ClickAsync();

        await page.Locator(".access-workspace .mud-tab").GetByText("Users", new() { Exact = true }).ClickAsync();
        await page.GetByRole(AriaRole.Tab, new() { Name = "Local accounts", Exact = true }).ClickAsync();
        await page.GetByRole(AriaRole.Button, new() { Name = "Inspect effective access", Exact = true }).First.ClickAsync();
        var inspector = page.GetByRole(AriaRole.Tabpanel, new() { Name = "Effective access", Exact = true });
        await Assertions.Expect(inspector.GetByText("Group inheritance", new() { Exact = true })).ToBeVisibleAsync();
        await Assertions.Expect(inspector.GetByLabel("Find a user", new() { Exact = true })).ToHaveValueAsync("Example analyst");
        await Assertions.Expect(inspector.GetByText("Example support group", new() { Exact = false })).ToBeVisibleAsync();
        await CaptureAsync(page, $"access-inspector-{width}-{theme}");

        await page.Locator(".access-workspace .mud-tab").GetByText("Audit", new() { Exact = true }).ClickAsync();
        await page.GetByRole(AriaRole.Button, new() { Name = "View change" }).ClickAsync();
        await Assertions.Expect(page.GetByText("Revision 2", new() { Exact = false })).ToBeVisibleAsync();
        await CaptureAsync(page, $"access-audit-{width}-{theme}");
    }

    private static async Task CheckIndicatorsAsync(ILocator directory, params string[] names)
    {
        var bar = directory.Locator(":scope > .mud-tabs-tabbar");
        foreach (var name in names)
        {
            var tab = bar.GetByRole(AriaRole.Tab, new() { Name = name, Exact = true });
            await tab.FocusAsync();
            await tab.PressAsync("Enter");
            await Assertions.Expect(tab).ToHaveAttributeAsync("aria-selected", "true");
            Assert.Equal(1, await bar.GetByRole(AriaRole.Tab).EvaluateAllAsync<int>(
                "tabs => tabs.filter(tab => getComputedStyle(tab).boxShadow.includes('inset')).length"));
            Assert.Contains("inset", await tab.EvaluateAsync<string>("tab => getComputedStyle(tab).boxShadow"));
            await Assertions.Expect(bar.Locator(".mud-tab-slider:visible")).ToHaveCountAsync(0);
        }
    }

    private static async Task CaptureAsync(IPage page, string name)
    {
        if (Environment.GetEnvironmentVariable("NETRATEL_PLAYWRIGHT_ARTIFACT_ROOT") is not { Length: > 0 } root) return;
        var directory = Path.Combine(root, "access-administration");
        Directory.CreateDirectory(directory);
        await page.ScreenshotAsync(new() { Path = Path.Combine(directory, name + ".png"), Animations = ScreenshotAnimations.Disabled });
    }

    private sealed class SampleAccessApi : IAccessAdministrationApiService
    {
        private static readonly AccessResourceOption[] Clients =
        [
            new(Guid.Parse("bc8059f4-f815-4560-85fd-0d82d0e07f01"), "App Server 01", OperatingSystem: "Windows Server"),
            new(Guid.Parse("bc8059f4-f815-4560-85fd-0d82d0e07f02"), "App Server 02", OperatingSystem: "Windows Server"),
            new(Guid.Parse("bc8059f4-f815-4560-85fd-0d82d0e07f03"), "SQL Server", OperatingSystem: "Windows Server"),
            new(Guid.Parse("bc8059f4-f815-4560-85fd-0d82d0e07f04"), "Backup Server", OperatingSystem: "Linux")
        ];
        private static readonly AccessResourceOption Sensor = new(Guid.Parse("bc8059f4-f815-4560-85fd-0d82d0e07f05"), "Example uptime sensor");
        private static readonly AccessResourceOption Credential = new(Guid.Parse("bc8059f4-f815-4560-85fd-0d82d0e07f06"), "Example saved account");
        private readonly AccessResourceScope _scope = new(
            new(AccessResourceMode.Selected, Clients.Take(3).Select(client => client.Id).ToArray()),
            new(AccessResourceMode.Selected, [Sensor.Id]), new(AccessResourceMode.Selected, [Credential.Id]));

        public AccessRoleDraftDto? Saved { get; private set; }

        public Task<EffectiveAccessSummaryDto> GetSelfAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(new EffectiveAccessSummaryDto("example-admin", false, []));

        public Task<IReadOnlyList<AccessTenantDto>> GetTenantsAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<AccessTenantDto>>([new(42, "Example tenant")]);

        public Task<IReadOnlyList<LocalUserAccessDto>> GetUsersAsync(int? tenantId, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<LocalUserAccessDto>>([
                new("example-user", "example-principal", "analyst@example.test", "Example analyst", true, false) { TenantMemberships = [42] },
                new("example-reviewer", "example-reviewer-principal", "reviewer@example.test", "Example reviewer", false, false)
                    { TenantMemberships = [42], ActivationPending = true }
            ]);

        public Task<IReadOnlyList<ExternalPrincipalAccessDto>> GetExternalPrincipalsAsync(int? tenantId, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<ExternalPrincipalAccessDto>>([
                new("example-oidc", "https://login.example.test", "example-subject", "Example OIDC operator", "operator@example.test")
                    { TenantMemberships = [42] }
            ]);

        public Task<IReadOnlyList<AccessRoleDto>> GetRolesAsync(int? tenantId, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<AccessRoleDto>>([new("example-role", "Example observer", "Read tenant flows", false, false, 10,
                [NetRatelPermissions.FlowRead]) { TenantId = 42, Revision = 2, ResourceScope = _scope }]);

        public Task<AccessRoleImpactDto?> GetRoleImpactAsync(AccessRoleDto role) => Task.FromResult<AccessRoleImpactDto?>(null);
        public Task<AccessRoleChangeImpact?> PreviewRoleChangeAsync(AccessRoleDto role, AccessRoleDraftDto draft, CancellationToken ct) =>
            Task.FromResult<AccessRoleChangeImpact?>(new(role.Revision!.Value, new(0, 0, 0), new(1, 0, 0)));

        public Task<AccessResourceOptionPage> SearchResourceOptionsAsync(int tenantId, AccessResourceKind kind, string search, int page, CancellationToken ct)
        {
            var results = Options(kind).Where(option => option.Name.Contains(search, StringComparison.OrdinalIgnoreCase)).ToArray();
            return Task.FromResult(new AccessResourceOptionPage(results, results.Length));
        }

        public Task<AccessResourceOptionPage> ResolveResourceOptionsAsync(int tenantId, AccessResourceKind kind, IReadOnlyList<Guid> ids,
            CancellationToken ct)
        {
            var results = Options(kind).Where(option => ids.Contains(option.Id)).ToArray();
            return Task.FromResult(new AccessResourceOptionPage(results, results.Length));
        }

        private static AccessResourceOption[] Options(AccessResourceKind kind) => kind switch
        {
            AccessResourceKind.Client => Clients,
            AccessResourceKind.Sensor => [Sensor],
            AccessResourceKind.CredentialProfile => [Credential],
            _ => []
        };

        public Task<IReadOnlyList<NetRatelPermissionDefinition>> GetPermissionCatalogAsync(int? tenantId) => Task.FromResult(NetRatelPermissionCatalog.Definitions);

        public Task SaveRoleAsync(AccessRoleDto? role, AccessRoleDraftDto draft)
        {
            Saved = draft;
            return Task.CompletedTask;
        }

        public Task<IReadOnlyList<AccessGroupDto>> GetGroupsAsync(int tenantId) => Task.FromResult<IReadOnlyList<AccessGroupDto>>(
            [new("example-group", tenantId, "Example support group", 1, ["example-principal"], ["example-role"])
            { RoleScopes = [new("example-role", 2, AccessResourceScopeSummary.From(_scope))] }]);

        public Task<EffectiveAccessInspection?> InspectAccessAsync(string principalId, int? tenantId) =>
            Task.FromResult<EffectiveAccessInspection?>(principalId == "example-principal" ? new(principalId, tenantId, false,
                [new(NetRatelPermissions.FlowRead, "Group inheritance", "example-role", "Example observer", "example-group", "Example support group", tenantId)]) : null);

        public Task<IReadOnlyList<IdentityAccessAuditDto>> GetIdentityAuditAsync(int? tenantId, int offset, int limit) =>
            Task.FromResult<IReadOnlyList<IdentityAccessAuditDto>>([new("example-change", "example-admin", "example-role", tenantId, "role.updated", null,
                "{\"name\":\"Example observer\"}", 2, new DateTimeOffset(2026, 12, 3, 10, 0, 0, TimeSpan.Zero), "Example audit reason")]);

        public Task<IReadOnlyList<RoleAssignmentDto>> GetAssignmentsAsync(string principalId, int? tenantId, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<RoleAssignmentDto>>(principalId == "example-principal" && tenantId.HasValue
                ? [new("example-direct", principalId, "example-role", "Example observer", tenantId, DateTimeOffset.UnixEpoch)
                    { Revision = 1, RoleRevision = 2, AssignmentCeiling = _scope, ResourceScope = _scope }] : []);

        public Task<LocalAccountActivationDto> CreateLocalUserAsync(string displayName, string email, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task AssignAsync(string principalId, string roleId, int? tenantId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task RemoveAssignmentAsync(string principalId, string assignmentId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }
}
