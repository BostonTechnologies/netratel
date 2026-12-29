using Bunit;
using Microsoft.Extensions.DependencyInjection;
using MudBlazor;
using MudBlazor.Services;
using NetRatel.Shared.Contracts.Services;
using NetRatel.Shared.Contracts.Monitoring;
using NetRatel.Shared.Contracts;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.WebUtilities;
using NetRatel.Web.Components.Dialogs;
using NetRatel.Web.Components.Pages.Monitoring;
using NetRatel.Web.Services.Monitoring;
using NetRatel.Web.Services.Services;
using Xunit;

namespace NetRatel.Web.ComponentTests;

public sealed class MonitoringPageTests : AsyncBunitContext
{
    private readonly MonitoringTestApi _api = new();
    public MonitoringPageTests()
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        Services.AddMudServices(options => options.PopoverOptions.CheckForPopoverProvider = false);
        Services.AddSingleton<IMonitoringApiService>(_api);
        Services.AddSingleton<IClientServicesApiService>(new EmptyServices());
    }

    [Theory]
    [InlineData("/monitoring")]
    [InlineData("/monitoring?tenantId=2")]
    public async Task Active_alerts_default_to_firing_and_keep_other_states_explicit(string url)
    {
        ConfigureMixedAlertStates();
        Services.GetRequiredService<NavigationManager>().NavigateTo(url);
        var cut = Render<MonitoringPage>();
        cut.WaitForAssertion(() => Assert.Single(cut.FindAll("[data-testid=monitoring-series-row]")));
        Assert.Equal("true", cut.Find("[data-testid=monitoring-state-firing]").GetAttribute("aria-pressed"));
        Assert.Contains("Firing", cut.Find("[data-testid=monitoring-series-row]").TextContent);
        Assert.Contains("1", cut.Find("[data-testid=monitoring-state-firing]").TextContent);

        cut.Find("[data-testid=monitoring-state-unknown]").Click();
        Assert.Contains("Unknown", Assert.Single(cut.FindAll("[data-testid=monitoring-series-row]")).TextContent);
        Assert.Null(cut.FindComponent<ClientToolsLauncher>().Instance.MetricsHref);
        cut.Find("[data-testid=monitoring-state-all]").Click();
        Assert.Equal(3, cut.FindAll("[data-testid=monitoring-series-row]").Count);
        cut.Find("[data-testid=monitoring-state-firing]").Click();
        cut.Find("[data-testid=monitoring-state-firing]").Click();
        Assert.Single(cut.FindAll("[data-testid=monitoring-series-row]"));
        cut.Find("[data-testid=monitoring-refresh]").Click();
        cut.WaitForAssertion(() => Assert.Single(cut.FindAll("[data-testid=monitoring-series-row]")));

        cut.Find("[data-testid=monitoring-state-unknown]").Click();
        await cut.InvokeAsync(() => cut.FindComponent<MudSelect<int>>().Instance.ValueChanged.InvokeAsync(url.Contains("tenantId=2", StringComparison.Ordinal) ? 1 : 2));
        cut.WaitForAssertion(() => Assert.Equal("true", cut.Find("[data-testid=monitoring-state-firing]").GetAttribute("aria-pressed")));
        Assert.Contains("Firing", Assert.Single(cut.FindAll("[data-testid=monitoring-series-row]")).TextContent);
    }

    [Fact]
    public async Task Explicit_state_links_are_respected_and_unfiltered_tenant_links_restore_firing()
    {
        ConfigureMixedAlertStates();
        var navigation = Services.GetRequiredService<NavigationManager>();
        navigation.NavigateTo("/monitoring?tenantId=2&state=unknown");
        var cut = Render<MonitoringPage>();
        await cut.WaitForAssertionAsync(() => Assert.Equal("true", cut.Find("[data-testid=monitoring-state-unknown]").GetAttribute("aria-pressed")));
        Assert.Contains("Unknown", Assert.Single(cut.FindAll("[data-testid=monitoring-series-row]")).TextContent);
        await cut.InvokeAsync(() => navigation.NavigateTo("/monitoring?tenantId=1"));
        await cut.WaitForAssertionAsync(() => Assert.Equal("true", cut.Find("[data-testid=monitoring-state-firing]").GetAttribute("aria-pressed")));
        Assert.Contains("Firing", Assert.Single(cut.FindAll("[data-testid=monitoring-series-row]")).TextContent);
    }

    [Fact]
    public async Task DisclosureRendersOnlyItsChildAndReplacementOccurrenceCannotInheritExpansion()
    {
        var alert = Alert("Backup free space");
        var row = new MonitoringSeriesState(new(1, alert.RuleId, alert.AgentId, alert.Resource), 1, 1, MonitoringPhase.Firing,
            MonitoringEvidenceQuality.Fresh, LatestEvidence: alert.Occurrence.RaisedEvidence, Occurrence: alert.Occurrence with { EndedAtUtc = null });
        _api.SeriesRead = (_, _, _) => Task.FromResult(new MonitoringSeriesPageDto([row], null));
        var cut = Render<MonitoringPage>();
        await cut.WaitForAssertionAsync(() => Assert.Single(cut.FindAll("[data-testid=monitoring-series-row]")));
        Assert.Empty(cut.FindAll("[data-testid=monitoring-detail-row]"));
        var disclosure = cut.Find("[data-testid=monitoring-alert-details]");
        Assert.Equal("false", disclosure.GetAttribute("aria-expanded"));
        disclosure.Click(); Assert.Single(cut.FindAll("[data-testid=monitoring-detail-row]"));
        disclosure.Click(); Assert.Empty(cut.FindAll("[data-testid=monitoring-detail-row]"));
        disclosure.Click();
        row = row with { Occurrence = row.Occurrence! with { OccurrenceId = Guid.NewGuid() } };
        await cut.Find("[data-testid=monitoring-refresh]").ClickAsync(new());
        Assert.Empty(cut.FindAll("[data-testid=monitoring-detail-row]"));
        Assert.Equal("false", cut.Find("[data-testid=monitoring-alert-details]").GetAttribute("aria-expanded"));
        cut.Find("[data-testid=monitoring-alert-details]").Click();
        await cut.InvokeAsync(() => cut.FindComponent<MudSelect<int>>().Instance.ValueChanged.InvokeAsync(2));
        Assert.Empty(cut.FindAll("[data-testid=monitoring-detail-row]"));
    }
    [Theory]
    [InlineData("active", "", "1 active filter")]
    [InlineData("history", "&search=backup", "2 active filters")]
    public async Task Source_is_counted_and_clearable(string view, string search, string count)
    {
        var nav = Services.GetRequiredService<NavigationManager>();
        nav.NavigateTo($"/monitoring?tenantId=1&view={view}&source=Sensors{search}");
        var cut = Render<MonitoringPage>();
        await cut.WaitForAssertionAsync(() =>
        {
            var chips = cut.Find("[data-testid=monitoring-filter-chips]").TextContent;
            Assert.Contains(count, chips);
            Assert.Contains("Source: Sensors", chips);
        });
        await cut.Find("[data-testid=monitoring-clear-filters]").ClickAsync(new());
        Assert.Empty(cut.FindAll("[data-testid=monitoring-filter-chips]"));
        Assert.DoesNotContain("source=", nav.Uri);
        Assert.DoesNotContain("search=", nav.Uri);
    }

    [Fact]
    public async Task CombinedFiltersRealSizeAndClearAreReflectedInServerQueryAndUrl()
    {
        var calls = new List<MonitoringQueryDto>();
        _api.QuerySeriesRead = (query, _, _) => { calls.Add(query); return Task.FromResult(new MonitoringSeriesPageDto([], null)); };
        var nav = Services.GetRequiredService<NavigationManager>();
        nav.NavigateTo("/monitoring?tenantId=1&severity=Critical&from=2026-11-07&to=2026-11-07&timeZone=Africa%2FJohannesburg&pageSize=50&search=backup");
        var cut = Render<MonitoringPage>();
        await cut.WaitForAssertionAsync(() => Assert.NotEmpty(calls));
        Assert.Equal(50, calls[^1].MaximumCount); Assert.Equal("backup", calls[^1].Text); Assert.Equal(MonitoringSeverity.Critical, calls[^1].Severity);
        Assert.Equal(DateTimeOffset.Parse("2026-11-06T22:00:00Z"), calls[^1].FromUtc);
        Assert.Equal(DateTimeOffset.Parse("2026-11-07T22:00:00Z"), calls[^1].ToExclusiveUtc);
        Assert.Contains("4 active filters", cut.Find("[data-testid=monitoring-filter-chips]").TextContent);
        await cut.Find("[data-testid=monitoring-page-size]").ChangeAsync(new() { Value = "100" });
        Assert.Equal(100, calls[^1].MaximumCount); Assert.Contains("pageSize=100", nav.Uri);
        var count = calls.Count;
        await cut.Find("[data-testid=monitoring-from]").ChangeAsync(new() { Value = "2026-11-08" });
        Assert.Equal(count, calls.Count); Assert.Contains("From must", cut.Find("[data-testid=monitoring-filter-error]").TextContent);
        await cut.Find("[data-testid=monitoring-clear-filters]").ClickAsync(new());
        Assert.Equal(1, calls[^1].TenantId); Assert.Equal(100, calls[^1].MaximumCount); Assert.Null(calls[^1].Severity); Assert.Null(calls[^1].Text);
        Assert.Empty(cut.FindAll("[data-testid=monitoring-filter-chips]")); Assert.DoesNotContain("alert=", nav.Uri);
    }

    [Fact]
    public async Task InvalidDateOnAnotherTenantLinkClearsPriorTenantEvidenceImmediately()
    {
        ConfigureMixedAlertStates(); var calls = 0;
        var original = _api.SeriesRead;
        _api.QuerySeriesRead = (query, cursor, token) => { calls++; return original!(query.TenantId, cursor, token); };
        var nav = Services.GetRequiredService<NavigationManager>(); nav.NavigateTo("/monitoring?tenantId=1");
        var cut = Render<MonitoringPage>();
        await cut.WaitForAssertionAsync(() => Assert.NotEmpty(cut.FindAll("[data-testid=monitoring-series-row]")));
        var before = calls;
        await cut.InvokeAsync(() => nav.NavigateTo("/monitoring?tenantId=2&from=2026-11-08&to=2026-11-07"));
        await cut.WaitForAssertionAsync(() => Assert.Contains("From must", cut.Find("[data-testid=monitoring-filter-error]").TextContent));
        Assert.Empty(cut.FindAll("[data-testid=monitoring-series-row]")); Assert.Equal(before, calls);
        Assert.Equal("2", cut.Find("[data-testid=monitoring-tenant]").GetAttribute("data-tenant-id"));
        await cut.Find("[data-testid=monitoring-refresh]").ClickAsync(new());
        Assert.Equal(before, calls); Assert.Empty(cut.FindAll("[data-testid=monitoring-series-row]"));
        var invalidInitial = Render<MonitoringPage>();
        await invalidInitial.WaitForAssertionAsync(() => Assert.NotEmpty(invalidInitial.FindAll("[data-testid=monitoring-filter-error]")));
        Assert.Equal(before, calls);
    }
    [Fact]
    public async Task DirectoryFailureAfterTenantChangeCannotDisplayPreviousTenantNames()
    {
        var pending = new TaskCompletionSource<MonitoringClientPageDto>();
        _api.ClientSearch = (tenant, _, _, _) => tenant == 2 ? pending.Task : _api.GetClientsAsync(tenant);
        var cut = Render<NetRatel.Web.Components.Shared.Monitoring.MonitoringClientFilter>(parameters => parameters
            .Add(component => component.TenantId, 1).Add(component => component.SelectFirst, true));
        await cut.WaitForAssertionAsync(() => Assert.Contains("SQL Server", cut.Markup));
        cut.Render(parameters => parameters.Add(component => component.TenantId, 2));
        await cut.WaitForAssertionAsync(() => Assert.DoesNotContain("SQL Server", cut.Markup));
        await cut.InvokeAsync(() => pending.SetException(new HttpRequestException("Directory unavailable")));
        await cut.WaitForAssertionAsync(() => Assert.Contains("Could not search", cut.Markup));
        Assert.DoesNotContain("SQL Server", cut.Markup); Assert.Contains("Could not search", cut.Markup);
    }

    private void ConfigureMixedAlertStates()
    {
        var draft = MonitoringRuleDraft.Create();
        draft.Name = "CPU threshold";
        var rules = new Dictionary<int, MonitoringRuleDto> { [1] = draft.Build(1), [2] = draft.Build(2) };
        _api.ConfigurationRead = (tenant, _) => Task.FromResult(_api.Configuration(tenant) with { Rules = [rules[tenant]] });
        _api.SummaryRead = (tenant, _) => Task.FromResult(new MonitoringSummaryDto(tenant, 3, 1, 1, 1, 0, 0, DateTimeOffset.UtcNow, FiringOccurrences: 1));
        _api.SeriesRead = (tenant, _, _) =>
        {
            var rule = rules[tenant];
            var now = DateTimeOffset.UtcNow;
            var evidence = new MonitoringEvidenceDto(new(1, 1), Guid.NewGuid(), now, now, MonitoringEvidenceQuality.Fresh, MonitoringClassification.Breach, 95, 0, null);
            var occurrence = new MonitoringOccurrenceDto(Guid.NewGuid(), Guid.NewGuid(), now, now, rule, evidence, MonitoringFlowDispatchDisposition.NoFlowSelected);
            MonitoringSeriesState firing = new(new(tenant, rule.RuleId, Guid.NewGuid(), "cpu"), 1, 1, MonitoringPhase.Firing,
                MonitoringEvidenceQuality.Fresh, LatestEvidence: evidence, Occurrence: occurrence, ApplicableBypassIds: []);
            MonitoringSeriesState unknown = new(new(tenant, rule.RuleId, Guid.NewGuid(), "cpu"), 1, 1, MonitoringPhase.Healthy,
                MonitoringEvidenceQuality.Unknown, ApplicableBypassIds: []);
            MonitoringSeriesState pending = new(new(tenant, rule.RuleId, Guid.NewGuid(), "cpu"), 1, 1, MonitoringPhase.Pending,
                MonitoringEvidenceQuality.Fresh, LatestEvidence: evidence, ApplicableBypassIds: []);
            return Task.FromResult(new MonitoringSeriesPageDto([unknown, firing, pending], null));
        };
    }

    [Fact]
    public void Active_alert_menu_targets_the_occurrence_even_without_live_evidence()
    {
        var rule = MonitoringRuleDraft.Create().Build(2);
        var agent = Guid.NewGuid();
        var raised = DateTimeOffset.UtcNow.AddDays(-1);
        var evidence = new MonitoringEvidenceDto(new(1, 1), rule.RuleId, raised, raised,
            MonitoringEvidenceQuality.Fresh, MonitoringClassification.Breach, 95, 0, null);
        var occurrence = new MonitoringOccurrenceDto(Guid.NewGuid(), Guid.NewGuid(), raised, raised, rule,
            evidence, MonitoringFlowDispatchDisposition.NoFlowSelected);
        var row = new MonitoringSeriesState(new(2, rule.RuleId, agent, "disk:/data"), 1, 1, MonitoringPhase.Firing,
            MonitoringEvidenceQuality.Fresh, Occurrence: occurrence);
        _api.SeriesRead = (_, _, _) => Task.FromResult(new MonitoringSeriesPageDto([row], null));
        var navigation = Services.GetRequiredService<NavigationManager>();
        navigation.NavigateTo("/monitoring?tenantId=2&metricsDisk=1&metricsInterface=old&metricsService=2");

        var cut = Render<MonitoringPage>();
        var launcher = cut.FindComponent<ClientToolsLauncher>();
        Assert.Empty(cut.FindAll(".monitoring-row-actions > a"));
        Assert.Null(launcher.Find("button[aria-label='Open metrics']").GetAttribute("disabled"));

        var query = QueryHelpers.ParseQuery(new Uri(launcher.Instance.MetricsHref!).Query);
        Assert.Equal("metrics", query["view"].ToString());
        Assert.Equal("2", query["tenantId"].ToString());
        Assert.Equal(agent.ToString("D"), query["metricsClient"].ToString());
        Assert.Equal("disk:/data", query["metricsResource"].ToString());
        Assert.Equal("custom", query["metricsRange"].ToString());
        Assert.Equal(raised.AddHours(-1), DateTimeOffset.Parse(query["metricsFrom"].ToString()));
        Assert.Equal(raised.AddHours(1), DateTimeOffset.Parse(query["metricsTo"].ToString()));
        Assert.DoesNotContain(query.Keys, key => key is "metricsDisk" or "metricsInterface" or "metricsService");
    }

    [Theory]
    [InlineData("/monitoring?tenantId=1&view=manage&manageMetrics=1")]
    [InlineData("/monitoring?tenantId=1&view=metrics")]
    public void Monitoring_has_no_policy_editor_or_settings_link(string url)
    {
        Services.GetRequiredService<NavigationManager>().NavigateTo(url);
        var cut = Render<MonitoringPage>();
        Assert.Empty(cut.FindAll("[data-testid=metric-settings]"));
        Assert.DoesNotContain("Metrics settings", cut.Markup);
        Assert.DoesNotContain(cut.FindAll("a:not([aria-current=page])"), link => link.GetAttribute("href")?.Contains("manageMetrics=1") == true);
    }
    [Fact]
    public async Task Selected_closed_alert_loads_exact_persisted_occurrence_and_fences_a_prior_response()
    {
        var old = Alert("Old closed alert"); var latest = Alert("Latest closed alert");
        var pending = new TaskCompletionSource<MonitoringAlertDetailDto>(); CancellationToken oldToken = default;
        _api.AlertRead = (tenant, id, token) =>
        {
            Assert.Equal(1, tenant);
            if (id != old.Occurrence.OccurrenceId) return Task.FromResult(latest);
            oldToken = token; return pending.Task;
        };
        var nav = Services.GetRequiredService<NavigationManager>();
        nav.NavigateTo($"/monitoring?tenantId=1&alert={old.Occurrence.OccurrenceId:D}");
        var cut = Render<MonitoringPage>();
        await cut.WaitForAssertionAsync(() => Assert.True(oldToken.CanBeCanceled));
        await cut.InvokeAsync(() => nav.NavigateTo($"/monitoring?tenantId=1&alert={latest.Occurrence.OccurrenceId:D}"));
        await cut.WaitForAssertionAsync(() => Assert.Contains("Latest closed alert", cut.Find("[data-testid=monitoring-selected-alert]").TextContent));
        Assert.True(oldToken.IsCancellationRequested);
        await cut.InvokeAsync(() => pending.SetResult(old));
        Assert.DoesNotContain("Old closed alert", cut.Markup);
        Assert.Contains("Closed", cut.Find("[data-testid=monitoring-selected-alert]").TextContent);
        Assert.Empty(cut.FindAll("[data-testid=monitoring-series-row]"));
    }

    [Fact]
    public async Task Unauthorized_alert_tenant_clears_previous_details_without_requesting_the_resource()
    {
        var alert = Alert("Authorized alert"); var reads = 0;
        _api.AlertRead = (_, _, _) => { ++reads; return Task.FromResult(alert); };
        var nav = Services.GetRequiredService<NavigationManager>(); nav.NavigateTo($"/monitoring?tenantId=1&alert={alert.Occurrence.OccurrenceId:D}");
        var cut = Render<MonitoringPage>();
        await cut.WaitForAssertionAsync(() => Assert.NotEmpty(cut.FindAll("[data-testid=monitoring-selected-alert]")));
        await cut.InvokeAsync(() => nav.NavigateTo($"/monitoring?tenantId=99&alert={alert.Occurrence.OccurrenceId:D}"));
        await cut.WaitForAssertionAsync(() => Assert.Contains("does not grant Monitoring access", cut.Markup));
        Assert.Empty(cut.FindAll("[data-testid=monitoring-selected-alert]")); Assert.Equal(1, reads);
    }

    private static MonitoringAlertDetailDto Alert(string name)
    {
        var draft = MonitoringRuleDraft.Create(); draft.Name = name;
        var rule = draft.Build(1); var now = DateTimeOffset.UtcNow;
        var evidence = new MonitoringEvidenceDto(new(1, 1), Guid.NewGuid(), now, now, MonitoringEvidenceQuality.Fresh, MonitoringClassification.Breach, 95, 0, null);
        return new(1, rule.RuleId, Guid.NewGuid(), "cpu", new(Guid.NewGuid(), Guid.NewGuid(), now.AddHours(-1), now.AddHours(-1), rule, evidence,
            MonitoringFlowDispatchDisposition.NoFlowSelected, EndedAtUtc: now));
    }
    [Fact]
    public void Offline_checkbox_and_grace_are_saved_with_the_rule_scope()
    {
        MonitoringRuleDto? saved = null;
        _api.RuleSave = (tenant, request, _) =>
        {
            saved = request.Rule;
            return Task.FromResult(_api.Configuration(tenant) with { Revision = 2, Rules = [request.Rule] });
        };
        var cut = Render<MonitoringPage>();
        cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll("[data-testid='monitoring-tab-manage']")));
        cut.Find("[data-testid='monitoring-tab-manage']").Click();
        cut.Find("[data-testid='monitoring-new-rule']").Click();
        cut.Find("[data-testid='monitoring-rule-name']").Input("Factory monitoring");
        cut.Find("[data-testid='monitoring-client-choice']").Change(true);
        cut.Find("[data-testid='monitoring-alert-if-offline']").Change(true);
        cut.Find("[data-testid='monitoring-offline-grace']").Change("120");
        cut.Find("[data-testid='monitoring-reason']").Input("Notify if this client loses presence");
        cut.Find("[data-testid='monitoring-save']").Click();
        cut.WaitForAssertion(() => Assert.NotNull(saved));
        var captured = Assert.IsType<MonitoringRuleDto>(saved);
        Assert.True(captured.AlertIfOffline);
        Assert.Equal(120, captured.OfflineGraceSeconds);
        Assert.Single(captured.Targets.AgentIds);
    }

    [Fact]
    public void One_offline_row_exposes_full_membership_without_per_client_service_actions()
    {
        var ids = Enumerable.Range(0, 11).Select(_ => Guid.NewGuid()).ToArray();
        var draft = MonitoringRuleDraft.Create(); draft.Name = "Factory monitoring"; draft.Enabled = true; draft.AlertIfOffline = true;
        draft.AgentIds.UnionWith(ids);
        var rule = draft.Build(1);
        var now = DateTimeOffset.UtcNow;
        var evidence = new MonitoringEvidenceDto(new(1, 3), rule.RuleId, now, now,
            MonitoringEvidenceQuality.Fresh, MonitoringClassification.Breach, 11, 0, null,
            OfflineSummary: new(11, 11, "", true));
        var occurrence = new MonitoringOccurrenceDto(Guid.NewGuid(), Guid.NewGuid(), now, now.AddMinutes(-1), rule, evidence,
            MonitoringFlowDispatchDisposition.NoFlowSelected);
        var state = new MonitoringSeriesState(MonitoringOfflinePresentation.Series(1, rule.RuleId), 3, 1, MonitoringPhase.Firing,
            MonitoringEvidenceQuality.Fresh, LatestEvidence: evidence, Occurrence: occurrence, ApplicableBypassIds: [], OfflineAgentIds: [.. ids]);
        _api.ConfigurationRead = (tenant, _) => Task.FromResult(_api.Configuration(tenant) with { Rules = [rule] });
        _api.SeriesRead = (_, _, _) => Task.FromResult(new MonitoringSeriesPageDto([state], null));
        var cut = Render<MonitoringPage>();
        cut.WaitForAssertion(() => Assert.Contains("11 clients are offline.", cut.Markup));
        Assert.Single(cut.FindAll("[data-testid='monitoring-series-row']"));
        Assert.Equal(11, cut.FindAll("[data-testid='monitoring-offline-members'] small").Count);
        Assert.Empty(cut.FindAll("[data-testid='client-tools-launcher']"));
        Assert.Single(cut.FindAll("[data-testid='monitoring-ai-investigation']"));
        Assert.Single(cut.FindAll("[data-testid='monitoring-ack']"));
        cut.Find("[data-testid='monitoring-alert-details']").Click();
        Assert.Single(cut.FindAll("[data-testid='monitoring-detail-row'] [data-testid='monitoring-ai-investigation']"));
    }
    [Theory]
    [InlineData("network", "Network unavailable")]
    [InlineData("conflict", "Configuration conflict")]
    [InlineData("timeout", "timed out")]
    [InlineData("json", "confirm the save")]
    public void FailedSaveRetainsDirtyInputsAndCancelDoesNotWrite(string failure, string feedback)
    {
        var calls = 0;
        _api.RuleSave = (_, _, _) =>
        {
            calls++;
            throw failure switch
            {
                "conflict" => new HttpRequestException("Configuration conflict; edits retained", null, System.Net.HttpStatusCode.Conflict),
                "timeout" => new TaskCanceledException(),
                "json" => new System.Text.Json.JsonException(),
                _ => new HttpRequestException("Network unavailable; edits retained")
            };
        };
        var cut = Render<MonitoringPage>();
        cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll("[data-testid='monitoring-tab-manage']")));
        cut.Find("[data-testid='monitoring-tab-manage']").Click();
        cut.Find("[data-testid='monitoring-new-rule']").Click();
        cut.Find("[data-testid='monitoring-rule-name']").Input("SQL CPU");
        cut.Find("[data-testid='monitoring-client-choice']").Change(true);
        cut.Find("[data-testid='monitoring-reason']").Input("add explicit CPU rule");
        cut.Find("[data-testid='monitoring-save']").Click();
        cut.WaitForAssertion(() => Assert.Contains(feedback, cut.Find("[data-testid='monitoring-editor-error']").TextContent));
        Assert.Equal("SQL CPU", cut.Find("[data-testid='monitoring-rule-name']").GetAttribute("value"));
        Assert.Equal("add explicit CPU rule", cut.Find("[data-testid='monitoring-reason']").GetAttribute("value"));
        Assert.Contains("Unsaved", cut.Find("[data-testid='monitoring-dirty']").TextContent);
        Assert.Single(cut.FindAll("[data-testid='monitoring-save']"));
        Assert.Single(cut.FindAll("[data-testid='monitoring-cancel']"));
        cut.Find("[data-testid='monitoring-cancel']").Click();
        cut.WaitForAssertion(() => Assert.Empty(cut.FindAll("[data-testid='monitoring-editor']"))); Assert.Equal(1, calls);
    }
    [Fact]
    public async Task DuplicateSubmissionIsGuardedWhileSaveIsOutstanding()
    {
        var calls = 0; var saving = new TaskCompletionSource<MonitoringConfigurationDto>();
        _api.RuleSave = (_, _, _) => { calls++; return saving.Task; };
        var cut = Render<MonitoringPage>();
        cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll("[data-testid='monitoring-tab-manage']")));
        cut.Find("[data-testid='monitoring-tab-manage']").Click(); cut.Find("[data-testid='monitoring-new-rule']").Click();
        cut.Find("[data-testid='monitoring-rule-name']").Input("SQL CPU"); cut.Find("[data-testid='monitoring-client-choice']").Change(true);
        cut.Find("[data-testid='monitoring-reason']").Input("configure CPU");
        var first = cut.Find("[data-testid='monitoring-save']").ClickAsync(new());
        cut.WaitForAssertion(() => Assert.True(cut.Find("[data-testid='monitoring-save']").HasAttribute("disabled")));
        Assert.True(cut.FindComponent<MudSelect<int>>().Instance.Disabled);
        await cut.Find("[data-testid='monitoring-save']").ClickAsync(new());
        Assert.Contains("Saving", cut.Find("[data-testid='monitoring-saving']").TextContent);
        Assert.Equal(1, calls);
        saving.SetResult(_api.Configuration(1) with { Revision = 2 }); await first;
        Assert.Equal(1, calls);
    }
    [Fact]
    public void PendingWatchActivationIsShownWithoutInventingFreshEvidence()
    {
        _api.ConfigurationRead = (tenant, _) => Task.FromResult(_api.Configuration(tenant) with { WatchPolicyUpdatePending = true });
        var cut = Render<MonitoringPage>();
        cut.WaitForAssertion(() => Assert.Contains("pending", cut.Find("[data-testid='monitoring-watch-pending']").TextContent));
        Assert.DoesNotContain("green", cut.Markup, StringComparison.OrdinalIgnoreCase);
    }
    [Fact]
    public async Task PendingAtSaveNoticeSurvivesDefaultGetAndRefreshButClearsOnTenantChange()
    {
        var calls = 0;
        _api.RuleSave = (tenant, request, _) =>
        {
            calls++;
            var saved = _api.Configuration(tenant) with { Revision = request.ExpectedConfigurationRevision + 1, Rules = [request.Rule] };
            _api.ConfigurationRead = (id, _) => Task.FromResult(id == tenant ? saved : _api.Configuration(id));
            return Task.FromResult(saved with { WatchPolicyUpdatePending = true });
        };
        var cut = Render<MonitoringPage>();
        cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll("[data-testid='monitoring-tab-manage']")));
        cut.Find("[data-testid='monitoring-tab-manage']").Click(); cut.Find("[data-testid='monitoring-new-rule']").Click();
        cut.Find("[data-testid='monitoring-rule-name']").Input("SQL CPU"); cut.Find("[data-testid='monitoring-client-choice']").Change(true);
        cut.Find("[data-testid='monitoring-reason']").Input("save selected targets");
        cut.Find("[data-testid='monitoring-save']").Click();
        cut.WaitForAssertion(() => Assert.Contains("pending at save time", cut.Find("[data-testid='monitoring-watch-pending-at-save']").TextContent));
        Assert.Empty(cut.FindAll("[data-testid='monitoring-editor']"));
        Assert.Empty(cut.FindAll("[data-testid='monitoring-watch-pending']"));
        Assert.Empty(cut.FindAll("[data-testid='monitoring-refresh']"));
        cut.Find("button[aria-label='Refresh configuration']").Click();
        cut.WaitForAssertion(() => Assert.Contains("revision 2", cut.Find("[data-testid='monitoring-watch-pending-at-save']").TextContent));
        await cut.InvokeAsync(() => cut.FindComponent<MudSelect<int>>().Instance.ValueChanged.InvokeAsync(2));
        cut.WaitForAssertion(() => Assert.Empty(cut.FindAll("[data-testid='monitoring-watch-pending-at-save']")));
        Assert.Equal(1, calls);
    }
    [Fact]
    public void SuccessfulIncidentReceiptIsShownWithTenantQualifiedRunLink()
    {
        var agent = Guid.Parse("11111111-1111-1111-1111-111111111111");
        var draft = MonitoringRuleDraft.Create(); draft.Name = "SQL CPU"; draft.Enabled = true; draft.AgentIds.Add(agent);
        var rule = draft.Build(1) with { PublishedFlowVersionId = Guid.NewGuid(), ExecutionPrincipalId = "server-attributed-operator" };
        var now = DateTimeOffset.UtcNow;
        var evidence = new MonitoringEvidenceDto(new(1, 1), Guid.NewGuid(), now, now, MonitoringEvidenceQuality.Fresh, MonitoringClassification.Breach, 95, 0, null);
        var runId = Guid.NewGuid();
        var receipt = new MonitoringIncidentReceiptDto("incident-123", "NR-123", "https://desk.example/incidents/incident-123");
        var occurrence = new MonitoringOccurrenceDto(Guid.NewGuid(), Guid.NewGuid(), now, now.AddMinutes(-1), rule, evidence,
            MonitoringFlowDispatchDisposition.Completed, FlowOutcome: new(runId, MonitoringFlowOutcomeKind.Succeeded, now, Receipt: receipt));
        var state = new MonitoringSeriesState(new(1, rule.RuleId, agent, "cpu"), 1, 1, MonitoringPhase.Firing, MonitoringEvidenceQuality.Fresh,
            LatestEvidence: evidence, Occurrence: occurrence, ApplicableBypassIds: []);
        _api.ConfigurationRead = (tenant, _) => Task.FromResult(_api.Configuration(tenant) with { Rules = [rule] });
        _api.SeriesRead = (_, _, _) => Task.FromResult(new MonitoringSeriesPageDto([state], null));
        var cut = Render<MonitoringPage>();
        cut.WaitForAssertion(() => Assert.Single(cut.FindAll("[data-testid=monitoring-alert-details]")));
        Assert.Empty(cut.FindAll("[data-testid=monitoring-detail-row]"));
        cut.Find("[data-testid=monitoring-alert-details]").Click();
        cut.WaitForAssertion(() => Assert.Contains("NR-123", cut.Find("[data-testid='monitoring-incident-receipt']").TextContent));
        Assert.Equal(receipt.IncidentUrl, cut.Find("[data-testid='monitoring-incident-receipt'] a").GetAttribute("href"));
        Assert.Contains("noopener", cut.Find("[data-testid='monitoring-incident-receipt'] a").GetAttribute("rel"));
        Assert.Contains(cut.FindAll("a"), link => link.GetAttribute("href") == $"/flows?tenantId=1&run={runId:D}");
        var detailRow = cut.Find("[data-testid=monitoring-detail-row]");
        Assert.Equal("7", detailRow.QuerySelector("td")!.GetAttribute("colspan"));
        Assert.Equal(4, detailRow.QuerySelectorAll(".monitoring-detail-card").Length);
        Assert.NotNull(detailRow.QuerySelector(".monitoring-alert-details[role=region]"));
        var disclosure = cut.Find("[data-testid=monitoring-alert-details]");
        Assert.Equal("true", disclosure.GetAttribute("aria-expanded"));
        Assert.Equal(detailRow.Id, disclosure.GetAttribute("aria-controls"));
        Assert.Equal("monitoring-alert-details", cut.Find("[data-testid=monitoring-series-row] td:first-child button").GetAttribute("data-testid"));
        Assert.Contains("monitoring-detail-button", cut.Find("[data-testid=monitoring-rateldesk-ticket]").ClassName);
        Assert.Empty(cut.Find("[data-testid=monitoring-series-row]").QuerySelectorAll(".monitoring-detail-card"));
    }
    [Theory]
    [InlineData(null, true)]
    [InlineData("javascript:alert(1)", false)]
    [InlineData("http://desk.example/incidents/incident-123", false)]
    public void Incident_card_never_invents_or_renders_an_unsafe_ticket_link(string? incidentUrl, bool receiptVisible)
    {
        var agent = Guid.Parse("11111111-1111-1111-1111-111111111111");
        var draft = MonitoringRuleDraft.Create(); draft.Name = "SQL CPU"; draft.Enabled = true; draft.AgentIds.Add(agent);
        var rule = draft.Build(1) with { PublishedFlowVersionId = Guid.NewGuid(), ExecutionPrincipalId = "server-attributed-operator" };
        var now = DateTimeOffset.UtcNow;
        var evidence = new MonitoringEvidenceDto(new(1, 1), Guid.NewGuid(), now, now, MonitoringEvidenceQuality.Fresh, MonitoringClassification.Breach, 95, 0, null);
        var runId = Guid.NewGuid();
        var receipt = new MonitoringIncidentReceiptDto("incident-123", "NR-123", incidentUrl);
        var occurrence = new MonitoringOccurrenceDto(Guid.NewGuid(), Guid.NewGuid(), now, now.AddMinutes(-1), rule, evidence,
            MonitoringFlowDispatchDisposition.Completed, FlowOutcome: new(runId, MonitoringFlowOutcomeKind.Succeeded, now, Receipt: receipt));
        var state = new MonitoringSeriesState(new(1, rule.RuleId, agent, "cpu"), 1, 1, MonitoringPhase.Firing, MonitoringEvidenceQuality.Fresh,
            LatestEvidence: evidence, Occurrence: occurrence, ApplicableBypassIds: []);
        _api.ConfigurationRead = (tenant, _) => Task.FromResult(_api.Configuration(tenant) with { Rules = [rule] });
        _api.SeriesRead = (_, _, _) => Task.FromResult(new MonitoringSeriesPageDto([state], null));
        var cut = Render<MonitoringPage>();
        cut.WaitForAssertion(() => Assert.Single(cut.FindAll("[data-testid=monitoring-alert-details]")));
        cut.Find("[data-testid=monitoring-alert-details]").Click();
        Assert.Single(cut.FindAll("[data-testid=monitoring-detail-row]"));
        Assert.Empty(cut.FindAll("[data-testid=monitoring-rateldesk-ticket]"));
        Assert.Equal(receiptVisible ? 1 : 0, cut.FindAll("[data-testid=monitoring-incident-receipt]").Count);
        if (receiptVisible) Assert.Contains("no ticket link was provided", cut.Markup);
        else Assert.Contains("No validated incident receipt", cut.Markup);
        Assert.DoesNotContain("javascript:", cut.Markup);
    }
    [Fact]
    public void GroupOnlyCreateAndFlowOnlyEditSaveDirectlyAndReadBackExactVersion()
    {
        var agent = Guid.Parse("11111111-1111-1111-1111-111111111111");
        var group = new MonitoringGroupDto(1, Guid.NewGuid(), 1, "SQL servers", [agent]);
        var firstFlow = Guid.NewGuid(); var secondFlow = Guid.NewGuid();
        _api.PublishedFlows = [new(firstFlow, "Incident from alert", 1), new(secondFlow, "Incident from alert", 2)];
        var current = _api.Configuration(1) with { Groups = [group] };
        _api.ConfigurationRead = (_, _) => Task.FromResult(current);
        MonitoringRuleWriteDto? write = null;
        _api.RuleSave = (_, request, _) =>
        {
            write = request;
            current = current with { Revision = current.Revision + 1, Rules = [request.Rule] };
            return Task.FromResult(current);
        };
        var cut = Render<MonitoringPage>();
        cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll("[data-testid='monitoring-tab-manage']")));
        cut.Find("[data-testid='monitoring-tab-manage']").Click(); cut.Find("[data-testid='monitoring-new-rule']").Click();
        cut.Find("[data-testid='monitoring-rule-name']").Input("Group CPU");
        cut.FindAll("[role='tab']").Single(tab => tab.TextContent.Trim() == "Groups").Click();
        cut.FindAll("[data-testid='monitoring-target-picker'] input[type='checkbox']").Last().Change(true);
        cut.Find("[data-testid='monitoring-flow']").Change(firstFlow.ToString());
        cut.Find("[data-testid='monitoring-reason']").Input("create rule");
        Assert.Empty(cut.FindAll("[data-testid='monitoring-preview']"));
        cut.Find("[data-testid='monitoring-save']").Click();
        cut.WaitForAssertion(() => Assert.Empty(cut.FindAll("[data-testid='monitoring-editor']")));
        Assert.NotNull(write); Assert.Empty(write.Rule.Targets.AgentIds); Assert.Equal([group.GroupId], write.Rule.Targets.GroupIds);
        Assert.Equal(firstFlow, current.Rules[0].PublishedFlowVersionId);
        var evaluation = current.Rules[0].EvaluationRevision; var condition = current.Rules[0].Condition;
        cut.WaitForAssertion(() => Assert.Single(cut.FindAll("[data-testid='monitoring-edit-rule']")));
        cut.Find("[data-testid='monitoring-edit-rule']").Click();
        Assert.Equal("Group CPU", cut.Find("[data-testid='monitoring-rule-name']").GetAttribute("value"));
        Assert.Equal(firstFlow.ToString(), cut.Find("[data-testid='monitoring-flow']").GetAttribute("value"));
        cut.Find("[data-testid='monitoring-flow']").Change(secondFlow.ToString());
        cut.Find("[data-testid='monitoring-reason']").Input("bind another published version");
        cut.Find("[data-testid='monitoring-save']").Click();
        cut.WaitForAssertion(() => Assert.Empty(cut.FindAll("[data-testid='monitoring-editor']")));
        Assert.Equal(secondFlow, current.Rules[0].PublishedFlowVersionId);
        Assert.Equal(evaluation, current.Rules[0].EvaluationRevision); Assert.Equal(condition, current.Rules[0].Condition);
        Assert.Null(write!.ResetPolicy); Assert.Equal(0, _api.PreviewCalls);
        cut.Find("[data-testid='monitoring-edit-rule']").Click();
        Assert.Equal(secondFlow.ToString(), cut.Find("[data-testid='monitoring-flow']").GetAttribute("value"));
    }
    [Fact]
    public void ValidationRetainsDraftAndAssociatesErrorWithRequiredReasonInFooter()
    {
        var cut = Render<MonitoringPage>();
        cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll("[data-testid='monitoring-tab-manage']")));
        cut.Find("[data-testid='monitoring-tab-manage']").Click(); cut.Find("[data-testid='monitoring-new-rule']").Click();
        cut.Find("[data-testid='monitoring-rule-name']").Input("Draft retained"); cut.Find("[data-testid='monitoring-client-choice']").Change(true);
        cut.Find("[data-testid='monitoring-save']").Click();
        cut.WaitForAssertion(() => Assert.Contains("512", cut.Find("footer [data-testid='monitoring-editor-error']").TextContent));
        var reason = cut.Find("[data-testid='monitoring-reason']");
        Assert.Equal("true", reason.GetAttribute("aria-invalid")); Assert.True(reason.HasAttribute("required"));
        Assert.Contains("512", cut.Find("#" + reason.GetAttribute("aria-describedby")).TextContent);
        Assert.Equal("alert", cut.Find("[data-testid='monitoring-editor-error']").GetAttribute("role"));
        Assert.Equal("Draft retained", cut.Find("[data-testid='monitoring-rule-name']").GetAttribute("value"));
        Assert.Equal("true", cut.Find("[data-testid='monitoring-tab-manage']").GetAttribute("aria-selected"));
        Assert.Equal(0, _api.PreviewCalls);
    }
    private sealed class EmptyServices : IClientServicesApiService
    {
        public Task<ClientServicesReadModelDto?> GetAsync(int tenantId, Guid agentId, CancellationToken cancellationToken = default) => Task.FromResult<ClientServicesReadModelDto?>(null);
        public Task<ClientServicesRefreshResponse> RefreshAsync(int tenantId, Guid agentId, CancellationToken cancellationToken = default) => throw new InvalidOperationException("Read-only editor must not request collection.");
    }
}
