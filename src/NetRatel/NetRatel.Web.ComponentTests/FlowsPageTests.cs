using System.Net;
using System.Text.Json;
using Bunit;
using AwesomeAssertions;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using NetRatel.Shared.Contracts.Flows;
using NetRatel.Web.Components.Pages.Flows;
using NetRatel.Web.Services.Flows;
using Xunit;
using MudBlazor;
using MudBlazor.Services;

namespace NetRatel.Web.ComponentTests;

public sealed partial class FlowsPageTests : AsyncBunitContext
{
    private readonly FakeFlowApi _api = new();
    private readonly IRenderedComponent<MudDialogProvider> _dialogs;
    public FlowsPageTests()
    {
        Services.AddSingleton<IHttpClientFactory>(new AutomationRelatedResourcesFixture());

        JSInterop.Mode = JSRuntimeMode.Loose;
        JSInterop.SetupModule("./_content/VeloxDev.Razor/veloxdev.workflow.js").Mode = JSRuntimeMode.Loose;
        JSInterop.SetupModule("./js/flows-playback.js").Mode = JSRuntimeMode.Loose;
        var module = JSInterop.SetupModule("./js/flows-editor.js"); module.Mode = JSRuntimeMode.Loose;
        module.Setup<double[]>("geometry", _ => true).SetResult([0, 0, 1000, 800, 1200, 1000]);
        Services.AddSingleton<IFlowApiService>(_api);
        Services.AddMudServices(options => options.PopoverOptions.CheckForPopoverProvider = false);
        _dialogs = Render<MudDialogProvider>();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task New_Result_Query_Cancels_And_Fences_The_Prior_Same_Tenant_Response(bool oldFails)
    {
        var old = Version(1, "Old result"); var latest = Version(2, "Latest result");
        // Deliberately ignore cancellation so the old HTTP completion still exercises admission.
        var pending = new TaskCompletionSource<FlowVersionDto>(); CancellationToken oldToken = default;
        _api.VersionLookup = (_, id, token) => id == old.Id ? CaptureOld(token) : Task.FromResult(latest);
        Task<FlowVersionDto> CaptureOld(CancellationToken token) { oldToken = token; return pending.Task; }
        var navigation = Services.GetRequiredService<NavigationManager>();
        navigation.NavigateTo($"/flows?tenantId=17&version={old.Id:D}");
        var cut = Render<FlowsPage>();
        await cut.WaitForAssertionAsync(() => oldToken.CanBeCanceled.Should().BeTrue());
        await cut.InvokeAsync(() => navigation.NavigateTo($"/flows?tenantId=17&version={latest.Id:D}"));
        await cut.WaitForAssertionAsync(() => cut.Find("[data-testid=flow-dirty]").TextContent.Should().Contain("Immutable version 2"));
        oldToken.IsCancellationRequested.Should().BeTrue();
        await cut.InvokeAsync(() =>
        {
            if (oldFails) pending.SetException(new FlowApiException(HttpStatusCode.NotFound)); else pending.SetResult(old);
        });
        cut.Find("[data-testid=flow-dirty]").TextContent.Should().Contain("Immutable version 2");
        cut.Markup.Should().Contain("Latest result").And.NotContain("Old result");
        cut.FindAll("[data-testid=flows-error]").Should().BeEmpty();
    }

    [Fact]
    public async Task Unauthorized_Result_Query_Clears_The_Previous_Tenant_Viewer()
    {
        var version = Version(1, "Authorized graph"); var lookups = 0;
        _api.VersionLookup = (_, _, _) => { lookups++; return Task.FromResult(version); };
        var navigation = Services.GetRequiredService<NavigationManager>(); navigation.NavigateTo($"/flows?tenantId=17&version={version.Id:D}");
        var cut = Render<FlowsPage>();
        await cut.WaitForAssertionAsync(() => cut.Find("[data-testid=flow-dirty]").TextContent.Should().Contain("Immutable version 1"));
        await cut.InvokeAsync(() => navigation.NavigateTo($"/flows?tenantId=91&version={version.Id:D}"));
        await cut.WaitForAssertionAsync(() => cut.Find("[data-testid=flows-error]").TextContent.Should().Contain("does not grant Flows access"));
        cut.FindAll("[data-testid=flow-editor]").Should().BeEmpty();
        cut.Find("[data-testid=flow-tenant]").GetAttribute("data-tenant-id").Should().Be("0");
        lookups.Should().Be(1);
    }

    [Theory]
    [InlineData("NR-2026-000123", "https://fixture.invalid/incidents/123", true)]
    [InlineData(null, "javascript:alert(1)", false)]
    public async Task Run_Receipt_Separates_Code_Identity_Tracking_And_The_Optional_Safe_Link(string? tracking, string link, bool hasLink)
    {
        var version = Version(1, "Receipt graph"); var definition = FlowEditorTests.Definition(); var runId = Guid.NewGuid();
        var run = new FlowRunDetailDto(new(runId, definition.Id, version.Id, Guid.NewGuid(), Guid.NewGuid(), FlowRunStatus.Succeeded, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, "incident-created"),
            new(Guid.NewGuid(), Guid.NewGuid(), "CPU rule", "SQL server", "cpu", "cpu.usage.percent", "warning", 96, null, DateTimeOffset.UtcNow),
            [new(Guid.NewGuid(), "action", FlowActionStatus.Succeeded, 1, 1, "incident-created", new("123", tracking, link))]);
        _api.RunLookup = (tenant, id, _) => { tenant.Should().Be(17); id.Should().Be(runId); return Task.FromResult(run); };
        _api.VersionLookup = (_, _, _) => Task.FromResult(version);
        Services.GetRequiredService<NavigationManager>().NavigateTo($"/flows?tenantId=17&run={runId:D}");
        var cut = Render<FlowsPage>();
        await _dialogs.WaitForAssertionAsync(() => _dialogs.Find("[data-testid=flow-action-result]").TextContent.Should().Contain("Status: Succeeded · Attempts: 1"));
        var result = _dialogs.Find("[data-testid=flow-action-result]");
        result.QuerySelector("[data-testid=flow-action-code]")!.TextContent.Should().Be("incident-created");
        result.QuerySelector("[data-testid=flow-incident-id]")!.TextContent.Should().Be("123");
        result.QuerySelectorAll("dt").Select(e => e.TextContent).Should().Contain("Incident ID");
        if (tracking is not null)
        {
            result.QuerySelectorAll("dt").Select(e => e.TextContent).Should().Contain("Tracking number");
            result.QuerySelector("[data-testid=flow-incident-tracking]")!.TextContent.Should().Be(tracking);
        }
        else result.QuerySelector("[data-testid=flow-incident-tracking]").Should().BeNull();
        var anchor = result.QuerySelector("a");
        if (hasLink) { anchor!.GetAttribute("href").Should().Be(link); anchor.GetAttribute("rel").Should().Be("noopener noreferrer"); }
        else anchor.Should().BeNull();
        _api.SaveCalls.Should().Be(0); _api.PublishCalls.Should().Be(0);
    }

    [Fact]
    public async Task History_Opens_While_Loading_And_Close_Cancels_Without_Resetting_The_List()
    {
        var pending = new TaskCompletionSource<IReadOnlyList<FlowVersionDto>>();
        CancellationToken historyToken = default;
        _api.VersionsLookup = (_, _, token) => { historyToken = token; return pending.Task; };
        var cut = Render<FlowsPage>();
        cut.Find("[data-testid=flows-search]").Input("Incident");
        await cut.WaitForAssertionAsync(() => _api.Queries.Should().Contain(query => query.Search == "Incident"));
        Task opening = Task.CompletedTask;
        await cut.InvokeAsync(() => { opening = cut.Find("[data-testid=flow-history]").ClickAsync(new()); });
        await _dialogs.WaitForAssertionAsync(() => _dialogs.Find("[data-testid=flow-history-loading]").TextContent.Should().Contain("Loading flow history"));
        _dialogs.Find("[role=dialog]").GetAttribute("aria-modal").Should().Be("true");
        await _dialogs.Find("[data-testid=flow-history-close]").ClickAsync(new());
        historyToken.IsCancellationRequested.Should().BeTrue();
        await cut.InvokeAsync(() => pending.SetResult([Version(1, "Late history")]));
        await opening;
        await _dialogs.WaitForAssertionAsync(() => _dialogs.FindAll("[data-testid=flow-history-panel]").Should().BeEmpty());
        cut.Find("[data-testid=flows-search]").GetAttribute("value").Should().Be("Incident");
        cut.FindAll(".mud-table-body .mud-table-row").Should().HaveCount(1);
        await cut.WaitForAssertionAsync(() => JSInterop.Invocations["restoreFocus"].Should().Contain(call =>
            call.Arguments.Count > 0 && Equals(call.Arguments[0], $"flow-history-{FlowEditorTests.Definition().Id:N}")));
        _api.SaveCalls.Should().Be(0); _api.PublishCalls.Should().Be(0);
    }

    [Fact]
    public async Task History_Read_Error_Retries_Inside_The_Dialog_And_Run_Result_Returns_To_History()
    {
        var attempts = 0;
        var definition = FlowEditorTests.Definition(); var version = Version(1, "History graph"); var now = DateTimeOffset.UtcNow;
        var run = new FlowRunSummaryDto(Guid.NewGuid(), definition.Id, version.Id, Guid.NewGuid(), Guid.NewGuid(), FlowRunStatus.Succeeded, now, now, "complete");
        _api.VersionsLookup = (_, _, _) => ++attempts == 1
            ? Task.FromException<IReadOnlyList<FlowVersionDto>>(new HttpRequestException("Unavailable"))
            : Task.FromResult<IReadOnlyList<FlowVersionDto>>([version]);
        _api.RunsLookup = (_, _, _) => Task.FromResult<IReadOnlyList<FlowRunSummaryDto>>([run]);
        _api.FlowRunLookup = (tenant, flowId, runId, _) =>
        {
            tenant.Should().Be(17); flowId.Should().Be(definition.Id); runId.Should().Be(run.Id);
            return Task.FromResult(new FlowRunDetailDto(run,
                new(Guid.NewGuid(), Guid.NewGuid(), "CPU rule", "Fixture client", "cpu", "CPU", "warning", 96, null, now), []));
        };
        var cut = Render<FlowsPage>();
        await cut.Find("[data-testid=flow-history]").ClickAsync(new());
        await _dialogs.WaitForAssertionAsync(() => _dialogs.Find("[data-testid=flow-history-error]").TextContent.Should().Contain("The flow request failed"));
        cut.FindAll("[data-testid=flows-error]").Should().BeEmpty();
        await _dialogs.Find("[data-testid=flow-history-retry]").ClickAsync(new());
        await _dialogs.WaitForAssertionAsync(() => _dialogs.FindAll("[data-testid=flow-view-version]").Should().HaveCount(1));
        _dialogs.Find(".history-version-number").TextContent.Should().Be("v1");
        attempts.Should().Be(2);
        await _dialogs.Find("[data-testid=flow-run-detail]").ClickAsync(new());
        await _dialogs.WaitForAssertionAsync(() => _dialogs.Find("[data-testid=flow-run-result]").TextContent.Should().Contain("Fixture client").And.Contain("Succeeded"));
        await _dialogs.Find("[data-testid=flow-history-back]").ClickAsync(new());
        _dialogs.FindAll("[data-testid=flow-run-result]").Should().BeEmpty();
        _dialogs.FindAll("[data-testid=flow-run-detail]").Should().HaveCount(1);
        _api.SaveCalls.Should().Be(0); _api.PublishCalls.Should().Be(0);
    }


    [Theory]
    [InlineData(true, 1)]
    [InlineData(false, 1)]
    [InlineData(true, 2)]
    [InlineData(false, 2)]
    public async Task Historical_playback_loads_the_exact_immutable_version_and_keeps_old_missing_snapshots_explicit(bool captured, int schema)
    {
        var version = Version(1, "Published captured trigger");
        string hash;
        if (schema == FlowGraphV2Limits.SchemaVersion)
        {
            var original = FlowDraftMigration.UpgradeToSchemaTwo(version.Graph);
            var bindings = new Dictionary<string, FlowInputBindingDto>
            {
                ["z"] = new(FlowInputSource.Literal, FlowDataType.Text, Literal: JsonSerializer.SerializeToElement("Second")),
                ["a"] = new(FlowInputSource.Literal, FlowDataType.Text, Literal: JsonSerializer.SerializeToElement("First"))
            };
            original = original with { Nodes = original.Nodes.Select(node => node.Kind == FlowNodeKind.MapIncident
                ? node with { Inputs = bindings } : node).ToArray() };
            hash = FlowGraphSerialization.Hash(original);
            // JSONB reorders object keys; the immutable graph proof must survive that storage representation.
            var stored = original with { Nodes = original.Nodes.Select(node => node.Kind == FlowNodeKind.MapIncident
                ? node with { Inputs = bindings.OrderBy(pair => pair.Key, StringComparer.Ordinal).ToDictionary(pair => pair.Key, pair => pair.Value) }
                : node).ToArray() };
            JsonSerializer.Serialize(stored).Should().NotBe(JsonSerializer.Serialize(original));
            FlowGraphSerialization.Hash(stored).Should().Be(hash);
            version = version with { Graph = stored };
        }
        else hash = FlowGraphSerialization.Hash(version.Graph);
        version = version with { ConfigurationHash = hash };
        var definition = FlowEditorTests.Definition(); var now = DateTimeOffset.UtcNow;
        var detail = new FlowRunDetailDto(new(Guid.NewGuid(), definition.Id, version.Id, Guid.NewGuid(), Guid.NewGuid(), FlowRunStatus.Succeeded, now, now),
            new(Guid.NewGuid(), Guid.NewGuid(), "Recorded rule", "Recorded client", "cpu", "CPU", "warning", 95, null, now), []);
        if (captured)
            detail = detail with { Trace = new(schema, hash, FlowTraceProvenance.Recorded,
                [new(0, version.Graph.Nodes[0].Id, "Published captured trigger", FlowTraceStepStatus.Completed, "event", FlowTraceProvenance.Recorded,
                    new(FlowTraceDataState.Empty) { Value = JsonSerializer.SerializeToElement("") },
                    new(FlowTraceDataState.Present) { Value = JsonSerializer.SerializeToElement("Exact recorded output") })]) };
        var reads = 0;
        _api.RunLookup = (_, _, _) => Task.FromResult(detail);
        _api.VersionLookup = (tenant, id, _) => { tenant.Should().Be(17); id.Should().Be(version.Id); reads++; return Task.FromResult(version); };
        Services.GetRequiredService<NavigationManager>().NavigateTo($"/flows?tenantId=17&run={detail.Run.Id:D}");
        var cut = Render<FlowsPage>();
        await _dialogs.WaitForAssertionAsync(() => _dialogs.FindAll("[data-testid=flow-run-replay]").Should().ContainSingle());
        await _dialogs.InvokeAsync(() => _dialogs.Find("[data-testid=flow-run-replay]").ClickAsync(new()));
        await cut.WaitForAssertionAsync(() => cut.FindAll("[data-testid=flow-trace-player]").Should().ContainSingle());
        var player = cut.Find("[data-testid=flow-trace-player]");
        cut.FindComponent<FlowEditor>().Instance.RecordedConfigurationHash.Should().Be(hash);
        cut.FindComponent<FlowTracePlayer>().Instance.ScopeId.Should().StartWith("flow-editor-");
        player.TextContent.Should().Contain(captured ? "Recorded playback" : "no captured node snapshots");
        if (captured) player.TextContent.Should().Contain("Exact recorded output");
        cut.FindComponent<FlowCanvas>().Instance.Adapter.Capture().Nodes[0].Name.Should().Be("Published captured trigger");
        cut.FindAll("[data-testid=flow-dry-run-toggle]").Should().BeEmpty();
        reads.Should().Be(2); _api.DryRunCalls.Should().Be(0); _api.SaveCalls.Should().Be(0); _api.PublishCalls.Should().Be(0);
        cut.FindComponent<FlowCanvas>().Instance.Adapter.ExecutionCalls.Should().Be(0);
    }

    [Fact]
    public async Task Historical_playback_rejects_a_version_whose_graph_does_not_match_its_configuration_hash()
    {
        var version = Version(1, "Unverified immutable graph");
        var definition = FlowEditorTests.Definition(); var now = DateTimeOffset.UtcNow;
        var detail = new FlowRunDetailDto(new(Guid.NewGuid(), definition.Id, version.Id, Guid.NewGuid(), Guid.NewGuid(), FlowRunStatus.Succeeded, now, now),
            new(Guid.NewGuid(), Guid.NewGuid(), "Recorded rule", "Recorded client", "cpu", "CPU", "warning", 95, null, now), []);
        _api.RunLookup = (_, _, _) => Task.FromResult(detail);
        _api.VersionLookup = (_, _, _) => Task.FromResult(version);
        Services.GetRequiredService<NavigationManager>().NavigateTo($"/flows?tenantId=17&run={detail.Run.Id:D}");
        var cut = Render<FlowsPage>();
        await _dialogs.WaitForAssertionAsync(() => _dialogs.FindAll("[data-testid=flow-run-replay]").Should().ContainSingle());
        await _dialogs.InvokeAsync(() => _dialogs.Find("[data-testid=flow-run-replay]").ClickAsync(new()));
        await _dialogs.WaitForAssertionAsync(() => _dialogs.Find("[data-testid=flow-history-error]").TextContent.Should().Contain("could not be verified"));
        cut.FindAll("[data-testid=flow-editor]").Should().BeEmpty();
        cut.FindAll("[data-testid=flow-trace-player]").Should().BeEmpty();
        _api.DryRunCalls.Should().Be(0); _api.SaveCalls.Should().Be(0); _api.PublishCalls.Should().Be(0);
    }

    private static FlowVersionDto Version(int number, string triggerName)
    {
        var definition = FlowEditorTests.Definition();
        var graph = definition.Draft with { Nodes = definition.Draft.Nodes.Select(n => n.Kind == FlowNodeKind.AlertRaised ? n with { Name = triggerName } : n).ToArray() };
        return new(Guid.NewGuid(), definition.Id, 17, number, graph, "component-proof", "Operator", DateTimeOffset.UtcNow);
    }

    [Fact]
    public async Task Ai_history_displays_actual_completion_and_published_failure_policy()
    {
        var version = Version(1, "AI result graph"); var definition = FlowEditorTests.Definition(); var runId = Guid.NewGuid(); var investigationId = Guid.NewGuid();
        var nodeId = Guid.NewGuid(); var now = DateTimeOffset.UtcNow;
        var detail = new FlowRunDetailDto(new(runId, definition.Id, version.Id, Guid.NewGuid(), Guid.NewGuid(), FlowRunStatus.Failed, now, now, "ai-timeout"),
            new(Guid.NewGuid(), Guid.NewGuid(), "CPU rule", "SQL host", "cpu", "CPU", "warning", 95, null, now),
            [new FlowActionSummaryDto(nodeId, "action", FlowActionStatus.Failed, 1, null, "ai-timeout", null)
            { Kind = FlowActionKind.NetclawInvestigation, AiFailureBehavior = FlowAiFailureBehavior.StopFlow,
                AiResult = new(17, runId, version.Id, nodeId, investigationId, Guid.NewGuid(), FlowAiResultStatus.Timeout, now, now) }]);
        _api.RunLookup = (_, _, _) => Task.FromResult(detail); _api.VersionLookup = (_, _, _) => Task.FromResult(version);
        Services.GetRequiredService<NavigationManager>().NavigateTo($"/flows?tenantId=17&run={runId:D}");
        var cut = Render<FlowsPage>();
        await _dialogs.WaitForAssertionAsync(() => Assert.Contains("AI result: Timeout", _dialogs.Find("[data-testid=flow-ai-result]").TextContent));
        Assert.Contains("Stop the flow", _dialogs.Find("[data-testid=flow-ai-result]").TextContent);
        Assert.Equal($"/ai/ops?tenantId=17&investigation={investigationId:D}", _dialogs.Find("[data-testid=flow-ai-result] a").GetAttribute("href"));
    }
}
