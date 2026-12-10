using Bunit;
using AwesomeAssertions;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using MudBlazor;
using MudBlazor.Services;
using NetRatel.Web.Components.Pages.Settings;
using NetRatel.Web.Services.Access;
using Xunit;

namespace NetRatel.Web.ComponentTests;

public sealed class AccessAdministrationSelectionTests : AsyncBunitContext
{
    [Fact]
    public async Task Scope_marker_changes_only_after_the_server_clears_the_previous_selection()
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        Services.AddMudServices(options => options.PopoverOptions.CheckForPopoverProvider = false);
        var access = new DelayedAccessAdministrationApiService();
        Services.AddSingleton<IAccessAdministrationApiService>(access);
        var cut = Render<AccessAdministration>();
        cut.WaitForAssertion(() => cut.FindAll(".principal-choice").Should().HaveCount(2));
        cut.FindAll(".principal-choice")[0].Click();
        access.Complete("principal-a", "Previous assignment");
        cut.WaitForAssertion(() => cut.Markup.Should().Contain("Previous assignment"));

        var pendingUsers = new TaskCompletionSource<IReadOnlyList<LocalUserAccessDto>>(TaskCreationOptions.RunContinuationsAsynchronously);
        access.PendingUsers = pendingUsers;
        var change = cut.InvokeAsync(() => cut.FindComponent<MudSelect<int?>>().Instance.ValueChanged.InvokeAsync(8));

        try
        {
            cut.WaitForAssertion(() =>
            {
                cut.Find("[data-testid='access-administration-client-ready']").GetAttribute("data-scope-name").Should().Be("Tenant Eight");
                cut.FindAll("[data-testid='access-assignment-scope']").Should().BeEmpty();
                cut.Markup.Should().NotContain("Previous assignment");
            });
        }
        finally
        {
            pendingUsers.TrySetResult([]);
            await change;
        }
    }

    [Fact]
    public void Creating_a_local_user_reveals_only_its_activation_handoff_after_success()
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        Services.AddMudServices(options => options.PopoverOptions.CheckForPopoverProvider = false);
        var access = new DelayedAccessAdministrationApiService { InstanceAdministrator = true };
        Services.AddSingleton<IAccessAdministrationApiService>(access);

        var cut = Render<AccessAdministration>();
        cut.FindAll("[role='tab']").Single(tab => tab.TextContent.Trim() == "Create user").Click();
        cut.WaitForAssertion(() => cut.Find("[data-testid='create-local-user']").Should().NotBeNull());
        cut.Find("[data-testid='local-user-display-name']").Change("Scoped operator");
        cut.Find("[data-testid='local-user-email']").Change("scoped@example.test");
        cut.FindAll("button").Single(button => button.TextContent.Contains("Create activation handoff", StringComparison.Ordinal)).Click();

        cut.WaitForAssertion(() =>
        {
            access.Created.Should().Be(("Scoped operator", "scoped@example.test"));
            cut.Find("[data-testid='local-user-activation-token']").GetAttribute("value").Should().Be("activation-token");
        });
    }

    [Fact]
    public void Delegated_administrator_defaults_to_a_named_permitted_tenant_scope()
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        Services.AddMudServices(options => options.PopoverOptions.CheckForPopoverProvider = false);
        var access = new DelayedAccessAdministrationApiService();
        Services.AddSingleton<IAccessAdministrationApiService>(access);

        var cut = Render<AccessAdministration>();

        cut.WaitForAssertion(() =>
        {
            cut.Markup.Should().Contain("Tenant Seven");
            cut.Markup.Should().NotContain("Tenant ID (blank = instance)");
            access.LastRoleScope.Should().Be(7);
            access.LastUserScope.Should().Be(7);
        });
    }

    [Fact]
    public void Delegated_invitation_shows_the_code_returned_for_the_selected_tenant()
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        Services.AddMudServices(options => options.PopoverOptions.CheckForPopoverProvider = false);
        var access = new DelayedAccessAdministrationApiService();
        Services.AddSingleton<IAccessAdministrationApiService>(access);

        var cut = Render<AccessAdministration>();
        cut.FindAll("[role='tab']").Single(tab => tab.TextContent.Trim() == "Create user").Click();
        cut.Find("[data-testid='tenant-invitation-email']").Change("recipient@example.test");
        cut.FindAll("button").Single(button => button.TextContent.Trim() == "Create membership invitation").Click();

        cut.WaitForAssertion(() =>
        {
            access.Invited.Should().Be((7, "recipient@example.test"));
            cut.Find("[data-testid='tenant-invitation-code']").GetAttribute("value").Should().Be("synthetic-invitation-code");
        });
    }

    [Fact]
    public void Oidc_principal_selection_uses_the_shared_scope_and_assignment_view()
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        Services.AddMudServices(options => options.PopoverOptions.CheckForPopoverProvider = false);
        var access = new DelayedAccessAdministrationApiService { ShowExternalPrincipal = true };
        Services.AddSingleton<IAccessAdministrationApiService>(access);

        var cut = Render<AccessAdministration>();
        cut.FindAll("[role=tab]").Single(tab => tab.TextContent.Trim() == "Assignments").Click();
        cut.Find("[data-testid='assignment-directory']").QuerySelectorAll("[role=tab]").Single(tab => tab.TextContent.Trim() == "OIDC accounts").Click();
        const string selector = "[data-testid='access-user-external-principal']";
        cut.WaitForAssertion(() => cut.Find(selector).TextContent.Should().Contain("Duplicate Operator"));
        cut.Find(selector).Click();
        access.Complete("external-principal", "OIDC role assignment");

        cut.WaitForAssertion(() =>
        {
            cut.Markup.Should().Contain("OIDC role assignment");
            cut.Find("[data-testid='access-assignment-scope']").TextContent.Should().Be("Tenant Seven");
        });
    }

    [Fact]
    public async Task Oidc_profile_search_and_assignment_keep_identical_labels_bound_to_the_selected_issuer()
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        Services.AddMudServices(options => options.PopoverOptions.CheckForPopoverProvider = false);
        var access = new DelayedAccessAdministrationApiService { ShowExternalPrincipal = true };
        Services.AddSingleton<IAccessAdministrationApiService>(access);
        Services.GetRequiredService<NavigationManager>().NavigateTo("/admin/access?principalId=external-other");
        access.Complete("external-other", "Existing scoped role");

        var dialogs = Render<MudDialogProvider>();
        var cut = Render<AccessAdministration>();
        cut.WaitForAssertion(() => cut.Markup.Should().Contain("Existing scoped role"));
        var search = cut.FindComponents<MudTextField<string>>().Single(field => field.Instance.Label == "Find an OIDC user");
        search.Find("input").Input("duplicate@example.test");
        cut.WaitForAssertion(() => cut.FindAll("[data-testid^='access-user-external-']").Should().HaveCount(2));
        cut.Find("[data-testid='access-user-external-other']").GetAttribute("aria-pressed").Should().Be("true");
        cut.Find(".assignment-panel details").TextContent.Should().Contain("https://second.example.test");
        search.Find("input").Input("Duplicate Operator");
        cut.WaitForAssertion(() => cut.FindAll("[data-testid^='access-user-external-']").Should().HaveCount(2));

        var role = cut.FindComponent<MudAutocomplete<string>>();
        await cut.InvokeAsync(() => role.Instance.ValueChanged.InvokeAsync("role"));
        cut.Find("[data-testid='access-add-assignment']").Click();
        dialogs.WaitForElement(".mud-dialog");
        access.Assigned.Should().BeNull();
        dialogs.FindAll("button").Single(button => button.TextContent.Trim() == "Assign role").Click();

        cut.WaitForAssertion(() =>
        {
            access.Assigned.Should().Be(("external-other", "role", (int?)7));
            cut.Find("[data-testid='access-assignment-scope']").TextContent.Should().Be("Tenant Seven");
        });
    }

    [Fact]
    public void Slow_previous_selection_cannot_replace_the_current_users_assignments()
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        Services.AddMudServices(options => options.PopoverOptions.CheckForPopoverProvider = false);
        var access = new DelayedAccessAdministrationApiService();
        Services.AddSingleton<IAccessAdministrationApiService>(access);

        var cut = Render<AccessAdministration>();
        cut.WaitForAssertion(() => cut.FindAll(".principal-choice").Should().HaveCount(2));

        cut.Find("[data-testid='access-user-principal-a']").Click();
        cut.Find("[data-testid='access-user-principal-b']").Click();

        access.Complete("principal-b", "B assignment");
        cut.WaitForAssertion(() => cut.Markup.Should().Contain("B assignment"));

        access.Complete("principal-a", "A assignment");
        cut.WaitForAssertion(() =>
        {
            cut.Markup.Should().Contain("B assignment");
            cut.Markup.Should().NotContain("A assignment");
        });
    }

    private sealed class DelayedAccessAdministrationApiService : IAccessAdministrationApiService
    {
        public bool ShowExternalPrincipal { get; init; }
        private readonly Dictionary<string, TaskCompletionSource<IReadOnlyList<RoleAssignmentDto>>> _assignments =
            new(StringComparer.Ordinal)
            {
                ["principal-a"] = new(TaskCreationOptions.RunContinuationsAsynchronously),
                ["external-principal"] = new(TaskCreationOptions.RunContinuationsAsynchronously),
                ["external-other"] = new(TaskCreationOptions.RunContinuationsAsynchronously),
                ["principal-b"] = new(TaskCreationOptions.RunContinuationsAsynchronously)
            };

        public (string DisplayName, string Email)? Created { get; private set; }
        public (int TenantId, string Email)? Invited { get; private set; }
        public (string PrincipalId, string RoleId, int? TenantId)? Assigned { get; private set; }
        public int? LastRoleScope { get; private set; }
        public int? LastUserScope { get; private set; }
        public TaskCompletionSource<IReadOnlyList<LocalUserAccessDto>>? PendingUsers { get; set; }

        public Task<IReadOnlyList<AccessTenantDto>> GetTenantsAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<AccessTenantDto>>([new(7, "Tenant Seven"), new(8, "Tenant Eight")]);

        public Task<IReadOnlyList<AccessRoleDto>> GetRolesAsync(int? tenantId, CancellationToken cancellationToken = default)
        {
            LastRoleScope = tenantId;
            return Task.FromResult<IReadOnlyList<AccessRoleDto>>([new("role", "Scoped role", null, false, false, 0, [])]);
        }

        public Task<EffectiveAccessSummaryDto> GetSelfAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(new EffectiveAccessSummaryDto(null, InstanceAdministrator, []));

        public bool InstanceAdministrator { get; init; }

        public Task<IReadOnlyList<LocalUserAccessDto>> GetUsersAsync(int? tenantId, CancellationToken cancellationToken = default)
        {
            LastUserScope = tenantId;
            if (PendingUsers is not null)
                return PendingUsers.Task;
            return Task.FromResult<IReadOnlyList<LocalUserAccessDto>>(
            [
                new("user-a", "principal-a", "a@example.test", "User A", true, false),
                new("user-b", "principal-b", "b@example.test", "User B", true, false)
            ]);
        }

        public Task<IReadOnlyList<ExternalPrincipalAccessDto>> GetExternalPrincipalsAsync(int? tenantId, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<ExternalPrincipalAccessDto>>(ShowExternalPrincipal && tenantId == 7
                ? [new("external-principal", "https://identity.example.test", "operator-a", "Duplicate Operator", "duplicate@example.test"),
                    new("external-other", "https://second.example.test", "operator-a", "Duplicate Operator", "duplicate@example.test"),
                    new("external-unprofiled", "https://second.example.test", "unprofiled")] : []);

        public Task<LocalAccountActivationDto> CreateLocalUserAsync(string displayName, string email, CancellationToken cancellationToken = default)
        {
            Created = (displayName, email);
            return Task.FromResult(new LocalAccountActivationDto("created-user", email, "activation-token"));
        }

        public Task<TenantMembershipInvitationDto> InviteTenantMemberAsync(int tenantId, string email, CancellationToken cancellationToken = default)
        {
            Invited = (tenantId, email);
            return Task.FromResult(new TenantMembershipInvitationDto("synthetic-invitation-code", DateTimeOffset.UtcNow.AddDays(3)));
        }

        public Task<IReadOnlyList<RoleAssignmentDto>> GetAssignmentsAsync(string principalId, int? tenantId, CancellationToken cancellationToken = default) =>
            _assignments[principalId].Task;

        public Task AssignAsync(string principalId, string roleId, int? tenantId, CancellationToken cancellationToken = default)
        {
            Assigned = (principalId, roleId, tenantId);
            return Task.CompletedTask;
        }

        public Task RemoveAssignmentAsync(string principalId, string assignmentId, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public void Complete(string principalId, string roleName) =>
            _assignments[principalId].SetResult(
            [new RoleAssignmentDto($"assignment-{principalId}", principalId, "role", roleName, null, DateTimeOffset.UtcNow)]);
    }
}
