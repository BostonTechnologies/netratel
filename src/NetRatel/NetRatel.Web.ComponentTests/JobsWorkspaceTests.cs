using System.Net;
using System.Net.Http.Json;
using AngleSharp.Dom;
using AwesomeAssertions;
using Bunit;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using MudBlazor;
using MudBlazor.Services;
using NetRatel.Shared;
using NetRatel.Shared.Contracts;
using NetRatel.Shared.Contracts.Jobs;
using NetRatel.Shared.Contracts.Requests;
using NetRatel.Shared.Contracts.Scripts;
using NetRatel.Web.Components.Pages.Jobs;
using NetRatel.Web.Models.Clients;
using NetRatel.Web.Services.Clients;
using NetRatel.Web.Services.Jobs;
using NetRatel.Web.Services.Script;
using NetRatel.Web.Services.Telemetry;
using NetRatel.Web.Services.Tenants;
using Xunit;

namespace NetRatel.Web.ComponentTests;

public sealed class JobsWorkspaceTests : AsyncBunitContext
{
    private readonly JobTransport _transport = new();
    private readonly IRenderedComponent<MudDialogProvider> _dialogs;
    private static readonly Guid AgentId = Guid.Parse("e71aeb4d-022d-4cfa-9141-8cf7f2b3f3b6");
    private static readonly TenantDto Tenant = new(7, "Fixture", null, null, [], null, null, true, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow);
    private static readonly ClientPresentationModel Client = new(7, AgentId, "Fixture agent", "fixture-host", "Fixture", "Linux", "x64", true, true, null, null, [], null, null);

    public JobsWorkspaceTests()
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        Services.AddMudServices(options => options.PopoverOptions.CheckForPopoverProvider = false);
        Services.AddLogging();
        Services.AddSingleton<IHttpClientFactory>(_transport);
        Services.AddScoped<IJobApiClient, JobApiClient>();
        Services.AddScoped<JobsWorkspaceState>();
        Services.AddScoped<ClientPresenceApiService>();
        Services.AddScoped<GatewayTelemetryApiService>();
        Services.AddScoped<ClientPresentationService>();
        Services.AddSingleton<ITenantApiService, Tenants>();
        Services.AddSingleton<IScriptLibraryService, ScriptLibrary>();
        _dialogs = Render<MudDialogProvider>();
    }

    [Fact]
    public async Task Definitions_load_and_refresh_without_history_and_can_reopen_while_history_is_pending()
    {
        _transport.PendingHistory = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var page = Render<JobsPage>();
        page.WaitForElement(".jobs-branch-toggle[aria-expanded='false']").Click();
        page.WaitForElement("button[aria-label='Run Nightly backup']");
        Assert.Equal(0, _transport.HistoryReads);

        page.Find("button[aria-label='Refresh current Jobs tab']").Click();
        page.WaitForAssertion(() => Assert.Equal(2, _transport.DefinitionReads));
        Assert.Equal(0, _transport.HistoryReads);

        var openingHistory = page.InvokeAsync(() => JobsTab("Recent Runs").ClickAsync(new MouseEventArgs()));
        try
        {
            page.WaitForAssertion(() => Assert.Equal(1, _transport.HistoryReads));
            page.WaitForAssertion(() => Assert.Contains("Loading runs", page.Markup));
            await page.InvokeAsync(() => JobsTab("Definitions").ClickAsync(new MouseEventArgs()));
            page.WaitForAssertion(() => Assert.Equal("Definitions", page.Find(".jobs-workspace .mud-tab-active").TextContent.Trim()));
            Assert.Equal(1, _transport.HistoryReads);
        }
        finally
        {
            _transport.PendingHistory.TrySetResult(HttpStatusCode.ServiceUnavailable);
            await openingHistory;
        }

        await page.InvokeAsync(() => JobsTab("Recent Runs").ClickAsync(new MouseEventArgs()));
        page.WaitForAssertion(() => Assert.Contains("Runs could not be refreshed", page.Markup));
        Assert.Equal(2, _transport.HistoryReads);
        IElement JobsTab(string title) => page.FindAll(".jobs-workspace .mud-tab").Single(tab => tab.TextContent.Trim() == title);
    }

    [Fact]
    public async Task Inline_run_opens_correct_parameter_flow_once_and_cancel_does_not_execute()
    {
        var page = Render<JobsPage>();
        page.WaitForElement(".jobs-branch-toggle[aria-expanded='false']").Click();
        page.WaitForElement("button[aria-label='Run Nightly backup']");
        page.FindAll(".jobs-row-actions button").Should().HaveCount(4);
        page.Markup.Should().NotContain("Workflow Control");
        page.Find("button[aria-label='Run Nightly backup']").Click();
        _dialogs.WaitForAssertion(() => _dialogs.FindComponent<RunJobDialog>().Instance.Job.Id.Should().Be(42));
        page.Find("button[aria-label='Run Nightly backup']").HasAttribute("disabled").Should().BeTrue();
        page.Find("button[aria-label='Run Nightly backup']").Click();
        _dialogs.FindComponents<RunJobDialog>().Should().ContainSingle();
        _transport.ParamReads.Should().Be(1);
        Button(_dialogs, "Cancel").Click();
        await page.WaitForAssertionAsync(() => page.Find("button[aria-label='Run Nightly backup']").HasAttribute("disabled").Should().BeFalse());
        _transport.RunCalls.Should().Be(0);
        page.Find("button[aria-label='Delete Nightly backup']").Click();
        _dialogs.WaitForElement(".mud-message-box");
        Button(_dialogs, "Cancel").Click();
        _transport.DeleteCalls.Should().Be(0);
    }

    [Fact]
    public async Task Pending_run_ignores_escape_backdrop_and_stale_cancel_without_releasing_page_guard()
    {
        var page = Render<JobsPage>();
        page.WaitForElement(".jobs-branch-toggle[aria-expanded='false']").Click();
        page.WaitForElement("button[aria-label='Run Nightly backup']");
        page.Find("button[aria-label='Run Nightly backup']").Click();
        _dialogs.WaitForElement(".run-job-dialog");
        Button(_dialogs, "Cancel").Click();
        page.WaitForAssertion(() => page.Find("button[aria-label='Run Nightly backup']").HasAttribute("disabled").Should().BeFalse());
        _transport.RunCalls.Should().Be(0);

        _transport.PendingRun = new(TaskCreationOptions.RunContinuationsAsynchronously);
        page.Find("button[aria-label='Run Nightly backup']").Click();
        _dialogs.WaitForAssertion(() => Button(_dialogs, "Start Run").HasAttribute("disabled").Should().BeFalse());
        var starting = _dialogs.InvokeAsync(() => Button(_dialogs, "Start Run").ClickAsync(new MouseEventArgs()));
        try
        {
            _dialogs.WaitForAssertion(() => _transport.RunCalls.Should().Be(1));
            var container = _dialogs.FindComponent<MudDialogContainer>();
            var keyInterceptor = Services.GetRequiredService<IKeyInterceptorService>();
            // Dispatch through the registered public keyboard service: Escape dismissal
            // is not a native DOM keydown handler on the dialog div.
            await _dialogs.InvokeAsync(() => keyInterceptor.DispatchAsync(
                ((IMudDialogInstance)container.Instance).ElementId, KeyEventKind.Down,
                new KeyboardEventArgs { Key = "Escape", Code = "Escape" }));
            _dialogs.Find(".mud-overlay").Click();
            Button(_dialogs, "Cancel").Click();
            _dialogs.FindComponents<RunJobDialog>().Should().ContainSingle();
            page.Find("button[aria-label='Run Nightly backup']").HasAttribute("disabled").Should().BeTrue();
            page.Find("button[aria-label='Run Nightly backup']").Click();
            _transport.RunCalls.Should().Be(1);
        }
        finally
        {
            _transport.PendingRun.TrySetResult(new(HttpStatusCode.OK) { Content = JsonContent.Create(
                new JobRunDto(9, 42, "Nightly backup", 7, "fixture-host", "ui", JobRunStatusDto.Pending, 0, 0, null, null, null, "{}")) });
            await starting;
        }
    }

    [Fact]
    public async Task Create_continues_with_persisted_id_steps_and_same_job_save_without_execution()
    {
        var (cut, reference) = await OpenEditorAsync();
        await FillNewDefinitionAsync(cut, "New workflow");
        _transport.PendingCreate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var create = cut.InvokeAsync(() => Button(cut, "Create and add steps").ClickAsync(new MouseEventArgs()));
        await cut.InvokeAsync(() => Button(cut, "Saving…").ClickAsync(new MouseEventArgs()));
        _transport.CreateCalls.Should().Be(1);
        _transport.PendingCreate.SetResult(new(HttpStatusCode.OK) { Content = JsonContent.Create(_transport.Job) });
        await create;
        cut.WaitForAssertion(() => cut.Markup.Should().Contain("Job #43 created"));
        _transport.CreateCalls.Should().Be(1);
        Button(cut, "Add Step").HasAttribute("disabled").Should().BeFalse();
        Button(cut, "Add Step").Click();
        _dialogs.WaitForAssertion(() => _dialogs.FindComponent<StepEditDialog>().Instance.JobId.Should().Be(43));
        var step = _dialogs.FindComponent<StepEditDialog>();
        step.FindComponents<MudTextField<string>>().Single(field => field.Instance.Label == "Command").Find("textarea").Change("echo fixture");
        Button(step, "Save").Click();
        cut.WaitForAssertion(() => cut.Markup.Should().Contain("echo fixture"));
        _transport.StepJobId.Should().Be(43);
        Button(cut, "Save").Click();
        var result = await reference.Result;
        result!.Canceled.Should().BeFalse();
        _transport.UpdatedJobId.Should().Be(43);
        _transport.CreateCalls.Should().Be(1);
        _transport.RunCalls.Should().Be(0);
    }

    [Fact]
    public async Task Child_refresh_retains_definition_schedule_runtime_and_tab_drafts()
    {
        var (cut, _) = await OpenEditorAsync(jobId: 42);
        Name(cut).Change("Unsaved renamed workflow");
        cut.FindComponents<MudTextField<string>>().Single(field => field.Instance.Label == "Folder (within tenant)").Find("input").Change("Changed/Nested");
        Tab(cut, "Execution").Click();
        cut.FindComponents<MudNumericField<int>>().Single(field => field.Instance.Label == "Expected Runtime (minutes)").Find("input").Change("47");
        Tab(cut, "Schedule").Click();
        await cut.InvokeAsync(() => cut.FindComponent<MudTimePicker>().Instance.TimeChanged.InvokeAsync(new TimeSpan(9, 30, 0)));
        var enabled = cut.FindComponents<MudSwitch<bool>>().Single(toggle => toggle.Instance.ValueChanged.HasDelegate && toggle.Instance.Label is null);
        await cut.InvokeAsync(() => enabled.Instance.ValueChanged.InvokeAsync(false));
        cut.WaitForAssertion(() => _transport.StepUpdates.Should().Be(1));
        Name(cut).GetAttribute("value").Should().Be("Unsaved renamed workflow");
        cut.FindComponent<MudTimePicker>().Instance.Time.Should().Be(new TimeSpan(9, 30, 0));
        cut.Find(".jobs-editor-definition-tabs .mud-tab-active").TextContent.Trim().Should().Be("Schedule");
        Button(cut, "Save").Click();
        cut.WaitForAssertion(() => _transport.Update.Should().NotBeNull());
        _transport.Update!.Name.Should().Be("Unsaved renamed workflow");
        _transport.Update.FolderPath.Should().Be("/Fixture/Changed/Nested/");
        _transport.Update.ExpectedRuntimeSeconds.Should().Be(47 * 60);
        _transport.Update.Schedule!.TimeOfDay.Should().Be("09:30");
        _transport.Update.Schedule.DaysOfWeek.Should().Equal("Monday", "Wednesday", "Friday");
    }

    [Fact]
    public async Task Saving_parameter_updates_parent_in_place_and_preserves_unsaved_definition_and_tab()
    {
        var (cut, _) = await OpenEditorAsync(jobId: 42);
        Name(cut).Change("Unsaved definition");
        cut.FindAll(".mud-tab").Single(tab => tab.TextContent.Contains("Parameters")).Click();
        var reads = _transport.ParamReads;
        Button(cut, "Add Param").Click();
        _dialogs.WaitForElement(".param-editor");
        var editor = _dialogs.FindComponent<ParamEditDialog>();
        editor.FindComponents<MudTextField<string>>().Single(field => field.Instance.Label == "Name").Find("input").Change("Extra");
        Button(editor, "Save").Click();
        cut.WaitForAssertion(() => cut.Markup.Should().Contain("Extra"));
        Name(cut).GetAttribute("value").Should().Be("Unsaved definition");
        _transport.ParamReads.Should().Be(reads, "a saved child is returned directly without reloading the parent");
        cut.Find(".jobs-editor-tabs .mud-tab-active").TextContent.Should().Contain("Parameters");
        Button(cut, "Add Param").Click();
        _dialogs.WaitForElement(".param-editor");
        Button(_dialogs.FindComponent<ParamEditDialog>(), "Cancel").Click();
        cut.Markup.Should().Contain("Extra");
        Name(cut).GetAttribute("value").Should().Be("Unsaved definition");
    }

    [Fact]
    public async Task Confirmed_missing_engine_disables_save_and_preserves_the_draft()
    {
        var (cut, _) = await OpenEditorAsync(jobId: 42);
        Name(cut).Change("Retained incompatible draft");
        _transport.ShellPreview = new(false, true, "Step 1 on Fixture agent requires Bash.");
        var target = JobTargetDefinition.FromLegacy(AgentId);

        await cut.InvokeAsync(() => cut.FindComponent<JobTargetPicker>().Instance.ValueChanged.InvokeAsync(target));

        _transport.LastShellPreview!.Target!.AgentIds.Should().Equal(AgentId);
        cut.Markup.Should().Contain("Step 1 on Fixture agent requires Bash.");
        Button(cut, "Save").HasAttribute("disabled").Should().BeTrue();
        Name(cut).GetAttribute("value").Should().Be("Retained incompatible draft");
        _transport.UpdateCalls.Should().Be(0);

        _transport.ShellPreview = new(true, true);
        await cut.InvokeAsync(() => cut.FindComponent<JobTargetPicker>().Instance.ValueChanged.InvokeAsync(target));
        Button(cut, "Save").HasAttribute("disabled").Should().BeFalse();
    }

    [Fact]
    public async Task Failed_validation_and_save_retain_input_and_require_target_reselection()
    {
        var (cut, _) = await OpenEditorAsync(jobId: 42);
        Name(cut).Change("Retained edit");
        await cut.InvokeAsync(() => cut.FindComponents<MudSelect<ClientEnvironment?>>().Single(select => select.Instance.Label == "Environment").Instance.ValueChanged.InvokeAsync(ClientEnvironment.Prod));
        Button(cut, "Save").Click();
        cut.WaitForAssertion(() => cut.Markup.Should().Contain("Exactly one complete job target source is required"));
        _transport.UpdateCalls.Should().Be(0);
        await cut.InvokeAsync(() => cut.FindComponent<JobTargetPicker>().Instance.ValueChanged.InvokeAsync(JobTargetDefinition.FromLegacy(AgentId)));
        _transport.FailSave = true;
        Button(cut, "Save").Click();
        cut.WaitForAssertion(() => cut.Markup.Should().Contain("Failed to save:"));
        Name(cut).GetAttribute("value").Should().Be("Retained edit");
        Button(cut, "Save").HasAttribute("disabled").Should().BeFalse();
        _transport.RunCalls.Should().Be(0);
    }

    [Fact]
    public async Task Cancel_keep_editing_retains_draft_and_explicit_discard_closes()
    {
        var (cut, reference) = await OpenEditorAsync(jobId: 42);
        await cut.InvokeAsync(() => Name(cut).Change("Draft to keep"));
        await cut.InvokeAsync(() => Button(cut, "Cancel").Click());
        _dialogs.WaitForElement(".mud-message-box");
        await _dialogs.InvokeAsync(() => Button(_dialogs, "Keep editing").Click());
        Name(cut).GetAttribute("value").Should().Be("Draft to keep");
        await cut.InvokeAsync(() => Button(cut, "Cancel").Click());
        _dialogs.WaitForElement(".mud-message-box");
        await _dialogs.InvokeAsync(() => Button(_dialogs, "Discard").Click());
        (await reference.Result)!.Canceled.Should().BeTrue();
        _transport.UpdateCalls.Should().Be(0);
    }

    [Fact]
    public async Task Run_load_failure_stays_disabled_and_double_submission_sends_one_request()
    {
        _transport.FailParams = true;
        var reference = await Services.GetRequiredService<IDialogService>().ShowAsync<RunJobDialog>("Run",
            new DialogParameters { ["Job"] = _transport.Job });
        _dialogs.WaitForAssertion(() => _dialogs.Markup.Should().Contain("Parameters could not be loaded."));
        Button(_dialogs, "Start Run").HasAttribute("disabled").Should().BeTrue();
        Button(_dialogs, "Start Run").Click();
        _transport.RunCalls.Should().Be(0);
        _transport.FailParams = false;
        Button(_dialogs, "Retry parameters").Click();
        _dialogs.WaitForAssertion(() => Button(_dialogs, "Start Run").HasAttribute("disabled").Should().BeFalse());
        Button(_dialogs, "Cancel").Click();
        (await reference.Result)!.Canceled.Should().BeTrue();

        _transport.FailParams = false;
        _transport.PendingRun = new(TaskCreationOptions.RunContinuationsAsynchronously);
        await Services.GetRequiredService<IDialogService>().ShowAsync<RunJobDialog>("Run", new DialogParameters { ["Job"] = _transport.Job });
        _dialogs.WaitForAssertion(() => Button(_dialogs, "Start Run").HasAttribute("disabled").Should().BeFalse());
        var first = _dialogs.InvokeAsync(() => Button(_dialogs, "Start Run").ClickAsync(new MouseEventArgs()));
        await _dialogs.InvokeAsync(() => Button(_dialogs, "Start Run").ClickAsync(new MouseEventArgs()));
        _transport.RunCalls.Should().Be(1);
        _transport.PendingRun.SetResult(new(HttpStatusCode.OK) { Content = JsonContent.Create(
            new JobRunDto(9, 42, "Nightly backup", 7, "fixture-host", "ui", JobRunStatusDto.Pending, 0, 0, null, null, null, "{}")) });
        await first;
    }

    [Fact]
    public async Task Clone_creates_new_identity_and_copies_steps_and_parameters_without_running()
    {
        _transport.Job = _transport.Job with
        {
            Description = "Preserve the workflow description", DetailedDescriptionMarkdown = "## Operator instructions",
            Environment = ClientEnvironment.Both,
            ExpectedRuntimeSeconds = 61, GraceSeconds = 5, HardTimeoutSeconds = 149,
            Schedule = new(true, "UTC", "09:15", ["Tuesday", "Thursday"])
        };
        var (cut, reference) = await OpenEditorAsync(cloneId: 42);
        Name(cut).GetAttribute("value").Should().Be("Nightly backup (copy)");
        Button(cut, "Create and add steps").Click();
        cut.WaitForAssertion(() => _transport.StepJobId.Should().Be(43));
        _transport.ParamJobId.Should().Be(43);
        _transport.CreateCalls.Should().Be(1);
        _transport.Create!.Description.Should().Be("Preserve the workflow description");
        _transport.Create.DetailedDescriptionMarkdown.Should().Be("## Operator instructions");
        _transport.Create.Environment.Should().Be(ClientEnvironment.Both);
        _transport.Create.ExpectedRuntimeSeconds.Should().Be(61);
        _transport.Create.GraceSeconds.Should().Be(5);
        _transport.Create.HardTimeoutSeconds.Should().Be(149);
        _transport.Create.Schedule.Should().BeNull("a draft must not start scheduled execution while its steps are being copied");
        Button(cut, "Save").Click();
        (await reference.Result)!.Canceled.Should().BeFalse();
        _transport.Update!.Schedule!.TimeZoneId.Should().Be("UTC");
        _transport.Update.Schedule.TimeOfDay.Should().Be("09:15");
        _transport.Update.Schedule.DaysOfWeek.Should().Equal("Tuesday", "Thursday");
        _transport.Update.Description.Should().BeNull();
        _transport.Update.DetailedDescriptionMarkdown.Should().BeNull();
        _transport.Job.Description.Should().Be(_transport.Create.Description);
        _transport.Job.DetailedDescriptionMarkdown.Should().Be(_transport.Create.DetailedDescriptionMarkdown);
        _transport.Update.Environment.Should().Be(_transport.Create.Environment);
        _transport.Update.ExpectedRuntimeSeconds.Should().Be(61);
        _transport.Update.GraceSeconds.Should().Be(5);
        _transport.Update.HardTimeoutSeconds.Should().Be(149);
        _transport.RunCalls.Should().Be(0);
    }

    [Fact]
    public async Task New_editor_cancel_has_no_server_draft_and_created_draft_close_is_explicit()
    {
        var (unsaved, unsavedReference) = await OpenEditorAsync();
        Button(unsaved, "Cancel").Click();
        (await unsavedReference.Result)!.Canceled.Should().BeTrue();
        _transport.CreateCalls.Should().Be(0);

        var (draft, reference) = await OpenEditorAsync(cloneId: 42);
        Button(draft, "Create and add steps").Click();
        draft.WaitForAssertion(() => draft.Markup.Should().Contain("Job #43 created"));
        Button(draft, "Close draft").Click();
        _dialogs.WaitForElement(".mud-message-box");
        Button(_dialogs, "Keep editing").Click();
        _transport.DeleteCalls.Should().Be(0);
        Button(draft, "Close draft").Click();
        _dialogs.WaitForElement(".mud-message-box");
        Button(_dialogs, "Keep draft and close").Click();
        (await reference.Result)!.Canceled.Should().BeFalse();
        _transport.CreateCalls.Should().Be(1);
        _transport.UpdateCalls.Should().Be(0);
        _transport.Create!.Schedule.Should().BeNull();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Failed_clone_copy_never_exposes_or_mutates_original_child_ids(bool reloadFails)
    {
        var (cut, _) = await OpenEditorAsync(cloneId: 42);
        var originalStepCallback = cut.FindComponents<MudSwitch<bool>>()
            .Single(toggle => toggle.Instance.Label is null).Instance.ValueChanged;
        _transport.FailCloneParamCopy = true;
        _transport.FailCloneDetailsLoad = reloadFails;
        Button(cut, "Create and add steps").Click();
        cut.WaitForAssertion(() => cut.Markup.Should().Contain("not all steps or parameters were copied"));
        cut.Markup.Should().NotContain("echo backup");
        _transport.CreateCalls.Should().Be(1);
        _transport.ParamJobId.Should().Be(43);
        // A callback retained from the original draft must also be fenced by child ownership.
        await cut.InvokeAsync(() => originalStepCallback.InvokeAsync(false));
        _transport.StepUpdates.Should().Be(0);
        Button(cut, "Add Step").HasAttribute("disabled").Should().Be(reloadFails);
        if (reloadFails)
        {
            cut.Markup.Should().Contain("Saved steps and parameters could not be loaded");
            _transport.FailCloneDetailsLoad = false;
            Button(cut, "Retry details").Click();
            cut.WaitForAssertion(() => Button(cut, "Add Step").HasAttribute("disabled").Should().BeFalse());
        }
        _transport.RunCalls.Should().Be(0);
        _transport.CreateCalls.Should().Be(1);
    }

    [Fact]
    public async Task Renaming_a_legacy_job_keeps_its_single_agent_request_shape_and_absent_policy()
    {
        var (cut, _) = await OpenEditorAsync(jobId: 42);
        await cut.InvokeAsync(() => Name(cut).Change("Renamed legacy workflow"));
        await cut.InvokeAsync(() => Button(cut, "Save").Click());
        cut.WaitForAssertion(() => _transport.Update.Should().NotBeNull());
        _transport.Update!.Name.Should().Be("Renamed legacy workflow");
        _transport.Update.AgentId.Should().Be(AgentId);
        _transport.Update.Target.Should().BeNull();
        _transport.Update.ExecutionPolicy.Should().BeNull();
        _transport.Update.TenantId.Should().Be(7);
        _transport.Update.Environment.Should().Be(ClientEnvironment.Dev);
    }

    [Fact]
    public async Task Replacing_a_legacy_target_with_runtime_input_clears_agent_and_preserves_execution_settings()
    {
        var (cut, _) = await OpenEditorAsync(jobId: 42);
        await cut.InvokeAsync(() => cut.FindComponent<JobTargetPicker>().Instance.ValueChanged.InvokeAsync(new()
        {
            Source = JobTargetSource.RuntimeInput,
            RuntimeInput = new(JobRuntimeTargetKind.ClientId, "ClientId")
        }));
        await cut.InvokeAsync(() => cut.FindComponents<MudSwitch<bool>>().Single(toggle => toggle.Instance.Label == "Run on a schedule").Instance.ValueChanged.InvokeAsync(false));
        await cut.InvokeAsync(() => cut.FindComponents<MudNumericField<int>>().Single(field => field.Instance.Label == "Thread Count").Instance.ValueChanged.InvokeAsync(100));
        await cut.InvokeAsync(() => cut.FindComponent<MudRadioGroup<JobNodeFailurePolicy>>().Instance.ValueChanged.InvokeAsync(JobNodeFailurePolicy.ContinueRemaining));
        Button(cut, "Save").Click();
        cut.WaitForAssertion(() => _transport.Update.Should().NotBeNull());
        _transport.Update!.AgentId.Should().BeNull();
        _transport.Update.Target!.Source.Should().Be(JobTargetSource.RuntimeInput);
        _transport.Update.Target.RuntimeInput!.Kind.Should().Be(JobRuntimeTargetKind.ClientId);
        _transport.Update.ExecutionPolicy.Should().Be(new JobExecutionPolicy(100, JobNodeFailurePolicy.ContinueRemaining));
        _transport.RunCalls.Should().Be(0);
    }

    [Fact]
    public async Task Incomplete_runtime_schedule_retains_the_draft_and_does_not_save()
    {
        var (cut, _) = await OpenEditorAsync(jobId: 42);
        await cut.InvokeAsync(() => cut.FindComponent<JobTargetPicker>().Instance.ValueChanged.InvokeAsync(new()
        {
            Source = JobTargetSource.RuntimeInput,
            RuntimeInput = new(JobRuntimeTargetKind.Hostnames, "Hosts")
        }));
        Button(cut, "Save").Click();
        cut.WaitForAssertion(() => cut.Markup.Should().Contain("Scheduled runtime-target jobs require complete default target values"));
        _transport.UpdateCalls.Should().Be(0);
        cut.FindComponent<JobTargetPicker>().Instance.Value.RuntimeInput!.Name.Should().Be("Hosts");
    }

    private async Task<(IRenderedComponent<JobEditDialog> Cut, IDialogReference Reference)> OpenEditorAsync(ulong? jobId = null, ulong? cloneId = null)
    {
        var reference = await Services.GetRequiredService<IDialogService>().ShowAsync<JobEditDialog>("Job",
            new DialogParameters { ["JobId"] = jobId, ["CloneFromJobId"] = cloneId });
        _dialogs.WaitForElement(".jobs-editor-fields:not([disabled])");
        return (_dialogs.FindComponent<JobEditDialog>(), reference);
    }
    private static IElement Button<T>(IRenderedComponent<T> cut, string text) where T : Microsoft.AspNetCore.Components.IComponent =>
        cut.FindAll("button").Single(button => button.TextContent.Trim() == text);
    private static IElement Name(IRenderedComponent<JobEditDialog> cut) =>
        cut.FindComponents<MudTextField<string>>().Single(field => field.Instance.Label == "Job Name").Find("input");
    private static IElement Tab(IRenderedComponent<JobEditDialog> cut, string text) =>
        cut.FindAll(".mud-tab").Single(tab => tab.TextContent.Trim() == text);
    private static async Task FillNewDefinitionAsync(IRenderedComponent<JobEditDialog> cut, string name)
    {
        Name(cut).Change(name);
        await cut.InvokeAsync(() => cut.FindComponent<MudAutocomplete<TenantDto>>().Instance.ValueChanged.InvokeAsync(Tenant));
        await cut.InvokeAsync(() => cut.FindComponent<JobTargetPicker>().Instance.ValueChanged.InvokeAsync(JobTargetDefinition.FromLegacy(AgentId)));
    }

    private sealed class Tenants : ITenantApiService
    {
        public Task<IReadOnlyList<TenantDto>> GetTenantsAsync(CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<TenantDto>>([Tenant]);
        public Task CreateTenantAsync(CreateTenantRequest request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task UpdateTenantAsync(int tenantId, UpdateTenantRequest request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task DeleteTenantAsync(int tenantId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }
    private sealed class ScriptLibrary : IScriptLibraryService
    {
        public Task<PagedResult<ScriptSummaryDto>> SearchAsync(string? search = null, int page = 1, int pageSize = 25, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<ScriptSummaryDto?> GetByIdAsync(ulong id, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    private sealed class JobTransport : HttpMessageHandler, IHttpClientFactory
    {
        public JobDto Job { get; set; } = new(42, "Nightly backup", "/Fixture/Backups/", null, 7, "fixture-host", 0, 0,
            Environment: ClientEnvironment.Dev, Schedule: new(true, "Africa/Johannesburg", "08:00", ["Monday", "Wednesday", "Friday"]), AgentId: AgentId);
        private static JobNodeInventoryDto Node() => new(AgentId, "fixture-host", "Fixture agent", "Fixture agent", [], "Linux", "x64", ClientEnvironment.Dev, true, true, null);
        private List<JobStepDto> _steps = [new(1, 42, 1, JobStepTypeDto.RunCommand, "bash", "echo backup", null, null, true)];
        private List<JobParamDto> _parameters = [new(1, 42, "Path", "string", true, "/fixture/backup", null, null)];
        public int CreateCalls { get; private set; }
        public int UpdateCalls { get; private set; }
        public int DeleteCalls { get; private set; }
        public int RunCalls { get; private set; }
        public int ParamReads { get; private set; }
        public int DefinitionReads { get; private set; }
        public int HistoryReads { get; private set; }
        public int StepUpdates { get; private set; }
        public ulong? UpdatedJobId { get; private set; }
        public ulong? StepJobId { get; private set; }
        public ulong? ParamJobId { get; private set; }
        public UpdateJobRequest? Update { get; private set; }
        public CreateJobRequest? Create { get; private set; }
        public JobShellPreviewRequest? LastShellPreview { get; private set; }
        public JobShellPreviewDto ShellPreview { get; set; } = new(true, false);
        public bool FailSave { get; set; }
        public bool FailParams { get; set; }
        public bool FailCloneParamCopy { get; set; }
        public bool FailCloneDetailsLoad { get; set; }
        public TaskCompletionSource<HttpResponseMessage>? PendingRun { get; set; }
        public TaskCompletionSource<HttpStatusCode>? PendingHistory { get; set; }
        public TaskCompletionSource<HttpResponseMessage>? PendingCreate { get; set; }
        public HttpClient CreateClient(string name) => new(this, disposeHandler: false) { BaseAddress = new("https://jobs.example.test") };
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (request.Method == HttpMethod.Get)
            {
                if (path == "/api/v1/jobs/query")
                {
                    DefinitionReads++;
                    var activation = Job.Schedule?.Enabled == true ? JobScheduleActivation.Active : JobScheduleActivation.None;
                    var item = new JobDefinitionListItem(Job.Id, Job.TenantId, Job.FolderPath, Job.Name, Job.Description,
                        activation, Job.AgentId.HasValue || Job.Target is not null);
                    return Ok(new JobDefinitionPage([item], [new(Job.TenantId, Job.FolderPath, 1)], [new(Tenant.TenantId, Tenant.Name)], true, 1));
                }
                if (path == "/api/v1/jobruns/query")
                {
                    HistoryReads++;
                    return PendingHistory is null ? Ok(new PagedJobRunsDto([], 0)) : new(await PendingHistory.Task.WaitAsync(cancellationToken));
                }
                if (path.EndsWith("/params")) { ParamReads++; return FailParams || FailCloneDetailsLoad && path == "/api/v1/jobs/43/params" ? new(HttpStatusCode.ServiceUnavailable) : Ok(_parameters); }
                if (path.EndsWith("/steps")) return Ok(_steps);
                if (path.EndsWith("/details")) return Ok(new JobWithDetailsDto(Job, _steps, _parameters));
                if (path == "/api/v1/jobs/42") return Ok(Job);
                if (path == "/api/v2/tenants/7/job-targets/nodes") return Ok(new JobNodePageDto([Node()], 1, 25, 1, null));
                if (path == "/api/v2/client-presence") return Ok(new ClientPresenceListDto("v2", 1, [new("fixture", 7, AgentId, "Fixture agent", "fixture-host", "Linux", "x64", true, true, null, null, [], "fixture", "gateway", true, 1)]));
                if (path == "/api/v2/agent-telemetry") return Ok(Array.Empty<GatewayTelemetrySummary>());
            }
            if (request.Method == HttpMethod.Post)
            {
                if (path == "/api/v2/tenants/7/job-targets/nodes/identities") return Ok(new[] { Node() });
                if (path.EndsWith("/shell-compatibility", StringComparison.Ordinal))
                {
                    LastShellPreview = await request.Content!.ReadFromJsonAsync<JobShellPreviewRequest>(cancellationToken);
                    return Ok(ShellPreview);
                }
                if (path == "/api/v1/jobs")
                {
                    CreateCalls++;
                    if (FailSave) return new(HttpStatusCode.BadRequest);
                    var body = (await request.Content!.ReadFromJsonAsync<CreateJobRequest>(cancellationToken))!;
                    Create = body;
                    Job = Job with { Id = 43, Name = body.Name, Description = body.Description, FolderPath = body.FolderPath,
                        DetailedDescriptionMarkdown = body.DetailedDescriptionMarkdown,
                        Schedule = body.Schedule, AgentId = body.AgentId, Environment = body.Environment, Target = body.Target, ExecutionPolicy = body.ExecutionPolicy,
                        ExpectedRuntimeSeconds = body.ExpectedRuntimeSeconds ?? 1800, GraceSeconds = body.GraceSeconds ?? 0,
                        HardTimeoutSeconds = body.HardTimeoutSeconds ?? 1800 };
                    _steps = []; _parameters = [];
                    return PendingCreate is null ? Ok(Job) : await PendingCreate.Task.WaitAsync(cancellationToken);
                }
                if (path.EndsWith("/steps"))
                {
                    var body = (await request.Content!.ReadFromJsonAsync<AddJobStepRequest>(cancellationToken))!;
                    StepJobId = ulong.Parse(path.Split('/')[4]);
                    var step = new JobStepDto(2, StepJobId.Value, body.Ordinal ?? 1, body.Type, body.Runner, body.Command, body.ScriptId, body.PayloadJson, body.Enabled ?? true);
                    _steps.Add(step); return Ok(step);
                }
                if (path.EndsWith("/params"))
                {
                    var body = (await request.Content!.ReadFromJsonAsync<AddJobParamRequest>(cancellationToken))!;
                    ParamJobId = ulong.Parse(path.Split('/')[4]);
                    if (FailCloneParamCopy) return new(HttpStatusCode.ServiceUnavailable);
                    var param = new JobParamDto(2, ParamJobId.Value, body.Name, body.Type, body.Required, body.Default, body.Description, body.OptionsJson);
                    _parameters.Add(param); return Ok(param);
                }
                if (path == "/api/v1/jobruns/start/42")
                {
                    RunCalls++;
                    return PendingRun is null ? throw new InvalidOperationException("Execution was not expected.") : await PendingRun.Task.WaitAsync(cancellationToken);
                }
            }
            if (request.Method == HttpMethod.Put)
            {
                if (path == "/api/v1/jobs/steps/1")
                {
                    StepUpdates++;
                    var body = (await request.Content!.ReadFromJsonAsync<UpdateJobStepRequest>(cancellationToken))!;
                    _steps[0] = _steps[0] with { Enabled = body.Enabled ?? _steps[0].Enabled }; return Ok(_steps[0]);
                }
                UpdateCalls++; UpdatedJobId = ulong.Parse(path.Split('/')[4]);
                Update = (await request.Content!.ReadFromJsonAsync<UpdateJobRequest>(cancellationToken))!;
                return FailSave ? new(HttpStatusCode.BadRequest) : Ok(Job with { Name = Update.Name ?? Job.Name });
            }
            if (request.Method == HttpMethod.Delete) { DeleteCalls++; return new(HttpStatusCode.NoContent); }
            throw new InvalidOperationException($"Unexpected API request: {request.Method} {path}");
        }
        private static HttpResponseMessage Ok<T>(T value) => new(HttpStatusCode.OK) { Content = JsonContent.Create(value) };
    }
}
