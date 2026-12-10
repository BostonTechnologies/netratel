using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using MudBlazor;
using MudBlazor.Services;
using NetRatel.Shared.Contracts.Flows;
using NetRatel.Shared.Contracts.Monitoring;
using NetRatel.Web.Components.Pages;
using NetRatel.Web.Services.Monitoring;
using Xunit;

namespace NetRatel.Web.ComponentTests;

public sealed class OperationsDashboardTests : AsyncBunitContext
{
    public OperationsDashboardTests()
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        JSInterop.SetupModule("/js/operator-time.js").Setup<string>("getTimeZone").SetResult("UTC");
        Services.AddMudServices(options => options.PopoverOptions.CheckForPopoverProvider = false);
        Services.AddSingleton<IMonitoringApiService>(new MonitoringTestApi());
        Services.AddSingleton<IOperationsDashboardApiService>(new DashboardApi());
    }

    [Fact]
    public async Task Client_links_retain_the_selected_tenant_and_use_explicit_directory_filters()
    {
        Services.GetRequiredService<NavigationManager>().NavigateTo("/?tenantId=2");
        var cut = Render<Home>();
        cut.WaitForAssertion(() => Assert.Equal("/clients?tenantId=2&status=online",
            cut.Find("[data-testid='dashboard-online-clients']").GetAttribute("href")));
        Assert.Equal("/clients?tenantId=2&status=offline", cut.Find("[data-testid='dashboard-offline-clients']").GetAttribute("href"));
        Assert.Equal($"/clients?tenantId=2&clientId={DashboardApi.AgentId:D}",
            cut.Find(".dashboard-row-actions a:last-child").GetAttribute("href"));
        Assert.Equal($"/monitoring?tenantId=2&clientId={DashboardApi.AgentId:D}",
            cut.Find(".dashboard-row-actions a:first-child").GetAttribute("href"));

        await cut.InvokeAsync(() => cut.FindComponent<MudSelect<int>>().Instance.ValueChanged.InvokeAsync(1));
        cut.WaitForAssertion(() => Assert.Equal("/clients?tenantId=1&status=online",
            cut.Find("[data-testid='dashboard-online-clients']").GetAttribute("href")));
        Assert.Equal($"/clients?tenantId=1&clientId={DashboardApi.AgentId:D}",
            cut.Find(".dashboard-row-actions a:last-child").GetAttribute("href"));
    }

    [Fact]
    public async Task Blocked_routes_are_reviewed_in_the_delivery_worklist()
    {
        Services.AddSingleton<IOperationsDashboardApiService>(new DashboardApi(blocked: true));
        Services.GetRequiredService<NavigationManager>().NavigateTo("/?tenantId=2");
        var cut = Render<Home>();
        await cut.WaitForAssertionAsync(() =>
        {
            Assert.Empty(cut.FindComponents<NetRatel.Web.Components.Shared.Monitoring.MonitoringIncidentRouteHealth>());
            Assert.DoesNotContain("Sustained CPU", cut.Markup);
            var deliveries = cut.Find("[data-testid=dashboard-failed-incident-deliveries]");
            Assert.Equal("/flows/incident-deliveries?tenantId=2", deliveries.GetAttribute("href"));
            Assert.Contains("0 affected connectors", deliveries.TextContent);
            Assert.Contains("Sample workstation", cut.Markup);
        });
    }

    [Fact]
    public void Client_only_dashboard_never_loads_jobs_or_renders_alert_actions()
    {
        var api = new DashboardApi(onlyClients: true);
        Services.AddSingleton<IOperationsDashboardApiService>(api);
        var cut = Render<Home>();
        cut.WaitForAssertion(() => Assert.Single(cut.FindAll("[data-testid=dashboard-online-clients]")));
        Assert.DoesNotContain("Recent job runs", cut.Markup);
        Assert.DoesNotContain("View monitoring", cut.Markup);
        Assert.Equal(0, api.JobsCalls);
    }

    private sealed class DashboardApi(bool blocked = false, bool onlyClients = false) : IOperationsDashboardApiService
    {
        public static readonly Guid AgentId = Guid.Parse("11111111-1111-1111-1111-111111111111");
        public static readonly Guid FlowId = Guid.Parse("22222222-2222-4222-8222-222222222222");
        public int JobsCalls { get; private set; }
        public Task<IReadOnlyList<MonitoringTenantDto>> GetTenantsAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<MonitoringTenantDto>>([new(1, "Tenant one"), new(2, "Tenant two")]);

        public Task<OperationsDashboardDto> GetAsync(int tenantId, int page = 0, CancellationToken cancellationToken = default) =>
            Task.FromResult(new OperationsDashboardDto(tenantId, 1, 1, 1, 1, 0, 0, 0, 1,
                [new(AgentId, new(AgentId, "Sample workstation", "SAMPLE-WS01", "192.0.2.12"), MonitoringSeverity.Warning, 1, 0, 1, 0, 0)],
                page, 25, DateTimeOffset.UtcNow)
            {
                CanReadAlerts = !onlyClients,
                CanReadJobs = !onlyClients,
                FailedIncidentDeliveries = blocked ? new(0, 0, 0) : null,
                IncidentRouteHealth = blocked ? new(1, [new(AgentId, "Sustained CPU", FlowId, AgentId, 2, AgentId,
                    "connector-revision-unavailable") { ActiveVersionNumber = 3 }]) : null
            });

        public Task<IReadOnlyList<OperationsRecentJobDto>> GetJobsAsync(int tenantId, CancellationToken cancellationToken = default)
        {
            JobsCalls++;
            return Task.FromResult<IReadOnlyList<OperationsRecentJobDto>>([]);
        }
    }
}
