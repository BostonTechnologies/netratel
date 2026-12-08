using System.Net;
using System.Text.Json;
using Bunit;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using NetRatel.Shared.Contracts.Flows;
using NetRatel.Shared.Contracts.Netclaw;
using NetRatel.Web.Components.Pages.Flows;
using NetRatel.Web.Services.Flows;
using NetRatel.Web.Services;
using Xunit;
using MudBlazor;
using MudBlazor.Extensions;
using MudBlazor.Services;
using Microsoft.AspNetCore.Components;

namespace NetRatel.Web.ComponentTests;

public sealed class FlowEditorTests : AsyncBunitContext
{
    private sealed class LegacyPresentationHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound)); // Older saved peer has no presentation extension.
    }
    private readonly FakeFlowApi _api = new();
    private readonly FakePromptLibraryApi _prompts = new();
    private IRenderedComponent<MudDialogProvider> _dialogs = default!;
    public FlowEditorTests()
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        JSInterop.SetupModule("./_content/VeloxDev.Razor/veloxdev.workflow.js").Mode = JSRuntimeMode.Loose;
        JSInterop.SetupModule("./js/flows-playback.js").Mode = JSRuntimeMode.Loose;
        var editorModule = JSInterop.SetupModule("./js/flows-editor.js");
        editorModule.Mode = JSRuntimeMode.Loose;
        editorModule.Setup<double[]>("geometry", _ => true).SetResult([0, 0, 1000, 800, 1200, 1000]);
        editorModule.Setup<double[]>("centerPosition", _ => true).SetResult([350, 240]);
        editorModule.Setup<double[]>("takeDropPosition", _ => true).SetResult([435, 270]);
        Services.AddHttpClient("FlowsApi", client => client.BaseAddress = new Uri("https://net.example.test/"))
            .ConfigurePrimaryHttpMessageHandler(() => new LegacyPresentationHandler());
        Services.AddSingleton<IFlowApiService>(_api);
        Services.AddSingleton<IPromptLibraryApiService>(_prompts);
        Services.AddMudServices(options => options.PopoverOptions.CheckForPopoverProvider = false);
        _dialogs = Render<MudDialogProvider>();
    }

    [Fact]
    public async Task Dirty_Close_Preserves_Edits_And_Explicit_Discard_Closes()
    {
        var closed = 0;
        var cut = RenderEditor(p => p.Add(e => e.Closed, () => closed++));
        await cut.WaitForAssertionAsync(() => cut.Find("[data-testid=flow-name]").GetAttribute("value").Should().Be("Incident flow"));
        await cut.InvokeAsync(() => cut.Find("[data-testid=flow-name]").InputAsync(new() { Value = "Edited flow" }));
        cut.Find("[data-testid=flow-dirty]").TextContent.Should().Contain("Unsaved");
        await cut.InvokeAsync(() => cut.Find("[data-testid=flow-close]").ClickAsync(new()));
        await _dialogs.WaitForAssertionAsync(() => _dialogs.Find("[data-testid=flow-unsaved]").TextContent.Should().Contain("Unsaved changes"));
        closed.Should().Be(0); _api.SaveCalls.Should().Be(0);
        await _dialogs.InvokeAsync(() => _dialogs.Find("[data-testid=flow-discard]").ClickAsync(new()));
        closed.Should().Be(1);
    }

    [Fact]
    public async Task Double_Save_Is_Fenced_And_Conflict_Preserves_Draft_Name_And_Revision()
    {
        _api.SavePending = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var cut = RenderEditor();
        await cut.WaitForAssertionAsync(() => cut.FindAll("[data-testid=flow-name]").Count.Should().Be(1));
        await cut.InvokeAsync(() => cut.Find("[data-testid=flow-name]").InputAsync(new() { Value = "My unsaved flow" }));
        var save = cut.InvokeAsync(() => cut.Find("[data-testid=flow-save]").ClickAsync(new()));
        await cut.InvokeAsync(() => cut.Find("[data-testid=flow-save]").ClickAsync(new()));
        await cut.WaitForAssertionAsync(() => _api.SaveCalls.Should().Be(1)); _api.LastSave!.ExpectedRevision.Should().Be(7);
        _api.SavePending.SetException(new FlowApiException(HttpStatusCode.Conflict, "flow-revision-conflict"));
        await save;
        await cut.WaitForAssertionAsync(() => cut.Find("[data-testid=flow-error]").TextContent.Should().Contain("saved flow draft changed"));
        cut.Find("[data-testid=flow-name]").GetAttribute("value").Should().Be("My unsaved flow");
        cut.Find("[data-testid=flow-dirty]").TextContent.Should().Contain("Unsaved");
        _api.PublishCalls.Should().Be(0);
    }

    [Fact]
    public async Task An_unchanged_save_receipt_is_authoritative_even_if_the_parent_resends_an_old_draft()
    {
        var definition = Definition();
        var saved = new List<FlowDefinitionDto>();
        _api.SavePending = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var cut = RenderEditor(parameters => parameters.Add(editor => editor.Saved, saved.Add), definition);
        await cut.WaitForAssertionAsync(() => cut.FindAll("[data-testid=flow-name]").Should().ContainSingle());
        await cut.InvokeAsync(() => cut.Find("[data-testid=flow-name]").InputAsync(definition.Name + " "));
        var request = cut.InvokeAsync(() => cut.Find("[data-testid=flow-save]").ClickAsync(new()));
        await cut.WaitForAssertionAsync(() => _api.SaveCalls.Should().Be(1));
        cut.Render(parameters => parameters.Add(editor => editor.Definition, definition with { Revision = definition.Revision - 1, Name = "Older draft" }));
        _api.SavePending.SetResult(definition);
        await request;

        saved.Should().ContainSingle();
        cut.Find("[data-testid=flow-name]").GetAttribute("value").Should().Be(definition.Name);
        cut.Find("[data-testid=flow-dirty]").GetAttribute("title").Should().Contain($"revision {definition.Revision}");
        cut.Find("[data-testid=flow-save]").HasAttribute("disabled").Should().BeTrue();
        cut.FindAll("[data-testid=flow-error]").Should().BeEmpty();
    }

    [Fact]
    public async Task Old_Tenant_Save_Response_Cannot_Replace_The_New_Editor()
    {
        _api.SavePending = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var cut = RenderEditor();
        await cut.WaitForAssertionAsync(() => cut.FindAll("[data-testid=flow-name]").Count.Should().Be(1));
        await cut.InvokeAsync(() => cut.Find("[data-testid=flow-name]").InputAsync(new() { Value = "Old scope" }));
        var save = cut.InvokeAsync(() => cut.Find("[data-testid=flow-save]").ClickAsync(new()));
        await cut.WaitForAssertionAsync(() => _api.SaveCalls.Should().Be(1));
        var replacement = Definition() with { Id = Guid.NewGuid(), TenantId = 23, Name = "Tenant 23", Revision = 1 };
        cut.Render(p => p.Add(e => e.Definition, replacement).Add(e => e.CanEdit, true));
        await cut.WaitForAssertionAsync(() => cut.Find("[data-testid=flow-name]").GetAttribute("value").Should().Be("Tenant 23"));
        _api.SavePending.SetResult(Definition() with { Name = "Late old response", Revision = 8 });
        await save;
        cut.Find("[data-testid=flow-name]").GetAttribute("value").Should().Be("Tenant 23");
        cut.Find("[data-testid=flow-dirty]").GetAttribute("title").Should().Contain("revision 1");
    }

    [Fact]
    public async Task Native_Changes_During_Save_Response_Remain_Dirty_And_Are_Not_Overwritten()
    {
        _api.SavePending = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var cut = RenderEditor();
        await cut.WaitForAssertionAsync(() => cut.FindAll("[data-testid=flow-name]").Count.Should().Be(1));
        await cut.InvokeAsync(() => cut.Find("[data-testid=flow-name]").InputAsync(new() { Value = "Submitted name" }));
        var save = cut.InvokeAsync(() => cut.Find("[data-testid=flow-save]").ClickAsync(new()));
        await cut.WaitForAssertionAsync(() => _api.SaveCalls.Should().Be(1));
        var adapter = cut.FindComponent<FlowCanvas>().Instance.Adapter;
        var mapping = adapter.Capture().Nodes.Single(n => n.Kind == FlowNodeKind.MapIncident);
        await cut.InvokeAsync(() => adapter.Update(mapping with { Mapping = mapping.Mapping! with { TitleTemplate = "Newer native change" } }));
        _api.SavePending.SetResult(Definition() with { Name = _api.LastSave!.Name, Draft = _api.LastSave.Graph, Revision = 8 });
        await save;
        await cut.WaitForAssertionAsync(() => cut.Find("[data-testid=flow-dirty]").TextContent.Should().Contain("Unsaved"));
        adapter.Capture().Nodes.Single(n => n.Id == mapping.Id).Mapping!.TitleTemplate.Should().Be("Newer native change");
        cut.Find("[data-testid=flow-result]").TextContent.Should().Contain("Newer canvas changes remain unsaved");
    }

    [Fact]
    public async Task Validate_And_Sample_Dry_Run_Stay_Inert_And_Empty_Catalog_Does_Not_Invent_A_Connector()
    {
        var cut = RenderEditor();
        await cut.WaitForAssertionAsync(() => cut.FindAll("[data-testid=flow-name]").Count.Should().Be(1));
        await cut.InvokeAsync(() => cut.Find("[data-testid=flow-validate]").ClickAsync(new()));
        await cut.WaitForAssertionAsync(() => cut.Find("[data-testid=flow-result]").TextContent.Should().Contain("Correct the validation issues"));
        await cut.InvokeAsync(() => cut.Find("[data-testid=flow-dry-run-toggle]").ClickAsync(new()));
        await cut.InvokeAsync(() => cut.Find("[data-testid=flow-dry-run]").ClickAsync(new()));
        await cut.WaitForAssertionAsync(() => cut.Find("[data-testid=flow-preview]").TextContent.Should().Contain("Preview could not validate"));
        cut.Find("[data-testid=flow-preview-dialog]").TagName.Should().Be("DIALOG");
        await cut.InvokeAsync(() => cut.Find("[data-testid=flow-preview-close]").ClickAsync(new()));
        cut.FindAll("[data-testid=flow-preview-dialog]").Should().BeEmpty();
        var action = Definition().Draft.Nodes.Single(n => n.Kind == FlowNodeKind.CreateIncident);
        await cut.InvokeAsync(() => cut.Find($"[data-node-id='{action.Id}'] [data-testid=flow-node-settings]").ClickAsync(new()));
        cut.Find("[data-testid=flow-connector-status]").TextContent.Should().Contain("No owned connector");
        await cut.InvokeAsync(() => cut.Find("[data-testid=flow-connector]").ClickAsync());
        cut.FindAll("[data-testid=flow-connector-choice]").Should().BeEmpty();
        _api.SaveCalls.Should().Be(0); _api.PublishCalls.Should().Be(0); _api.ValidateCalls.Should().Be(1); _api.DryRunCalls.Should().Be(1);
    }

    [Fact]
    public async Task Visible_Ports_Connect_Through_Native_Validation_Without_Dirtying_The_Start_Gesture()
    {
        var cut = RenderEditor();
        await cut.WaitForAssertionAsync(() => cut.FindAll("[data-testid=flow-name]").Count.Should().Be(1));
        var canvas = cut.FindComponent<FlowCanvas>().Instance;
        var adapter = canvas.Adapter;
        var trigger = adapter.Capture().Nodes.Single(node => node.Kind == FlowNodeKind.AlertRaised);
        var mapping = adapter.Capture().Nodes.Single(node => node.Kind == FlowNodeKind.MapIncident);
        var edge = adapter.Capture().Edges.Single(link => link.SourceNodeId == trigger.Id);
        await cut.InvokeAsync(() => adapter.DisconnectAsync(edge));
        var before = System.Text.Json.JsonSerializer.Serialize(adapter.Capture());
        cut.FindAll("[data-testid=flow-connect-from],[data-testid=flow-connect-to],[data-testid=flow-connect]").Should().BeEmpty();
        await cut.InvokeAsync(() => cut.Find($"[data-port-node='{trigger.Id}'][data-port-direction=output] button").ClickAsync(new()));
        cut.Find("[data-testid=flow-connection-status]").TextContent.Should().Contain("compatible input");
        System.Text.Json.JsonSerializer.Serialize(adapter.Capture()).Should().Be(before);
        await cut.InvokeAsync(() => cut.Find($"[data-port-node='{mapping.Id}'][data-port-direction=input] button").ClickAsync(new()));
        adapter.Capture().Edges.Should().HaveCount(2);
        canvas.IsConnecting.Should().BeFalse();
        await cut.InvokeAsync(() => canvas.CompletePortConnection(trigger.Id.ToString(), mapping.Id.ToString()));
        adapter.Capture().Edges.Should().HaveCount(2);
        cut.Find("[data-testid=flow-connection-status]").TextContent.Should().NotBeNullOrWhiteSpace();
        adapter.ExecutionCalls.Should().Be(0);
        _api.SaveCalls.Should().Be(0); _api.PublishCalls.Should().Be(0);
    }

    [Fact]
    public async Task Fullscreen_And_Escape_Preserve_The_Draft_Selection_And_Native_Adapter()
    {
        var closed = 0;
        var cut = RenderEditor(p => p.Add(e => e.Closed, () => closed++));
        await cut.WaitForAssertionAsync(() => cut.FindAll("[data-testid=flow-name]").Count.Should().Be(1));
        var adapter = cut.FindComponent<FlowCanvas>().Instance.Adapter;
        var mapping = adapter.Capture().Nodes.Single(node => node.Kind == FlowNodeKind.MapIncident);
        await cut.InvokeAsync(() => cut.Find("[data-testid=flow-name]").InputAsync(new() { Value = "Preserved fullscreen draft" }));
        await cut.InvokeAsync(() => cut.Find($"[data-node-id='{mapping.Id}'] [data-testid=flow-node-settings]").ClickAsync(new()));
        await cut.InvokeAsync(() => cut.Find("[data-testid=flow-focus]").ClickAsync(new()));
        cut.Find("[data-testid=flow-editor]").ClassList.Should().Contain("focused");
        await cut.InvokeAsync(() => cut.Find("[data-testid=flow-editor]").KeyDownAsync(new Microsoft.AspNetCore.Components.Web.KeyboardEventArgs { Key = "Escape" }));
        cut.FindAll("[data-testid=flow-properties]").Should().BeEmpty();
        cut.Find("[data-testid=flow-editor]").ClassList.Should().Contain("focused");
        await cut.InvokeAsync(() => cut.Find("[data-testid=flow-editor]").KeyDownAsync(new Microsoft.AspNetCore.Components.Web.KeyboardEventArgs { Key = "Escape" }));
        cut.Find("[data-testid=flow-editor]").ClassList.Should().NotContain("focused");
        await cut.InvokeAsync(() => cut.Find("[data-testid=flow-editor]").KeyDownAsync(new Microsoft.AspNetCore.Components.Web.KeyboardEventArgs { Key = "Escape" }));
        closed.Should().Be(0);
        cut.FindComponent<FlowCanvas>().Instance.Adapter.Should().BeSameAs(adapter);
        cut.Find("[data-testid=flow-name]").GetAttribute("value").Should().Be("Preserved fullscreen draft");
        cut.Find("[data-testid=flow-dirty]").TextContent.Should().Contain("Unsaved");
        _api.SaveCalls.Should().Be(0); _api.PublishCalls.Should().Be(0);
    }

    [Fact]
    public async Task Published_View_Is_Immutable_And_Has_No_Save_Or_Publish_Action()
    {
        var cut = RenderEditor(p => p.Add(e => e.ReadOnly, true).Add(e => e.VersionNumber, 3));
        await cut.WaitForAssertionAsync(() => cut.Find("[data-testid=flow-dirty]").TextContent.Should().Contain("Immutable version 3"));
        cut.FindAll("[data-testid=flow-save]").Should().BeEmpty(); cut.FindAll("[data-testid=flow-publish]").Should().BeEmpty();
        cut.Find("[data-testid=flow-name]").HasAttribute("disabled").Should().BeTrue();
        cut.Find("[data-testid=flow-add-Condition]").HasAttribute("disabled").Should().BeTrue();
        cut.FindAll("[data-testid=flow-port-button]").Should().OnlyContain(port => port.HasAttribute("disabled"));
        _api.SaveCalls.Should().Be(0);
    }

    [Theory]
    [InlineData("1e309")]
    [InlineData("NaN")]
    public async Task Non_Finite_Condition_Input_Preserves_The_Last_Valid_Value_And_Can_Be_Corrected(string input)
    {
        var cut = RenderEditor();
        await cut.WaitForAssertionAsync(() => cut.FindAll("[data-testid=flow-name]").Count.Should().Be(1));
        await cut.InvokeAsync(() => cut.Find("[data-testid=flow-add-Condition]").ClickAsync(new()));
        await cut.InvokeAsync(() => cut.Find("[data-node-kind=Condition] [data-testid=flow-node-settings]").ClickAsync(new()));
        var adapter = cut.FindComponent<FlowCanvas>().Instance.Adapter;
        var before = System.Text.Json.JsonSerializer.Serialize(adapter.Capture());
        await cut.InvokeAsync(() => cut.Find("[data-testid=flow-condition-value]").ChangeAsync(new() { Value = input }));
        cut.Find("[data-testid=flow-error]").TextContent.Should().Contain("finite numbers").And.Contain("previous valid value is preserved");
        adapter.Capture().Nodes.Single(n => n.Kind == FlowNodeKind.Condition).Condition!.NumericValue.Should().Be(90);
        System.Text.Json.JsonSerializer.Serialize(adapter.Capture()).Should().Be(before);
        await cut.InvokeAsync(() => cut.Find("[data-testid=flow-condition-value]").ChangeAsync(new() { Value = "12.5" }));
        cut.FindAll("[data-testid=flow-error]").Should().BeEmpty();
        adapter.Capture().Nodes.Single(n => n.Kind == FlowNodeKind.Condition).Condition!.NumericValue.Should().Be(12.5);
        System.Text.Json.JsonSerializer.Serialize(adapter.Capture()).Should().Contain("12.5");
        _api.SaveCalls.Should().Be(0); _api.PublishCalls.Should().Be(0);
    }

    [Fact]
    public async Task Palette_Label_And_Selection_Do_Not_Spawn_Or_Open_Properties_And_Cog_Targets_Its_Node()
    {
        var cut = RenderEditor();
        await cut.WaitForAssertionAsync(() => cut.FindAll("[data-testid=flow-name]").Count.Should().Be(1));
        // Canvas initialization refreshes the palette; wait for that render before dispatching its events.
        await cut.WaitForAssertionAsync(() =>
        {
            cut.FindComponent<FlowCanvas>().Instance.IsReady.Should().BeTrue();
            cut.Find("[data-testid=flow-add-Condition]").HasAttribute("disabled").Should().BeFalse();
        });
        cut.FindAll("[data-testid=flow-properties]").Should().BeEmpty();
        await cut.InvokeAsync(() => cut.Find("[data-testid=flow-palette-Condition]").ClickAsync(new()));
        cut.FindAll("[data-testid=flow-node-title]").Should().HaveCount(3);
        var mapping = Definition().Draft.Nodes.Single(n => n.Kind == FlowNodeKind.MapIncident);
        var action = Definition().Draft.Nodes.Single(n => n.Kind == FlowNodeKind.CreateIncident);
        await cut.InvokeAsync(() => cut.Find($"[data-node-id='{action.Id}'] [data-testid=flow-node-title]").ClickAsync(new()));
        cut.FindAll("[data-testid=flow-properties]").Should().BeEmpty();
        await cut.InvokeAsync(() => cut.Find($"[data-node-id='{mapping.Id}'] [data-testid=flow-node-settings]").ClickAsync(new()));
        cut.Find("[data-testid=flow-node-name]").GetAttribute("value").Should().Be(mapping.Name);
        await cut.InvokeAsync(() => cut.Find("[data-testid=flow-properties-close]").ClickAsync(new()));
        cut.FindAll("[data-testid=flow-properties]").Should().BeEmpty();
        _api.SaveCalls.Should().Be(0);
    }

    [Fact]
    public async Task Mud_Palette_Drop_Inserts_Exactly_Once_At_The_Canvas_Position_And_Keeps_The_Item()
    {
        var cut = RenderEditor();
        await cut.WaitForAssertionAsync(() => cut.FindAll("[data-testid=flow-name]").Count.Should().Be(1));
        var container = cut.FindComponent<MudDropContainer<FlowNodeKind>>().Instance;
        await cut.InvokeAsync(() => container.ItemDropped.InvokeAsync(new(FlowNodeKind.Condition, "canvas", 0)));
        var graph = cut.FindComponent<FlowCanvas>().Instance.Adapter.Capture();
        graph.Nodes.Single(n => n.Kind == FlowNodeKind.Condition).Position.Should().Be(new FlowPositionDto(435, 270));
        await cut.InvokeAsync(() => container.ItemDropped.InvokeAsync(new(FlowNodeKind.Condition, "canvas", 0)));
        cut.FindAll("[data-node-kind=Condition]").Should().ContainSingle();
        cut.FindAll("[data-testid=flow-palette-Condition]").Should().ContainSingle();
        cut.FindAll("[data-testid=flow-properties]").Should().BeEmpty();
    }

    [Fact]
    public async Task Connected_Trash_Target_Removes_Its_Edges_And_Preserves_Other_Selection()
    {
        var cut = RenderEditor();
        await cut.WaitForAssertionAsync(() => cut.FindAll("[data-testid=flow-name]").Count.Should().Be(1));
        var mapping = Definition().Draft.Nodes.Single(n => n.Kind == FlowNodeKind.MapIncident);
        var action = Definition().Draft.Nodes.Single(n => n.Kind == FlowNodeKind.CreateIncident);
        await cut.InvokeAsync(() => cut.Find($"[data-node-id='{action.Id}'] [data-testid=flow-node-settings]").ClickAsync(new()));
        await cut.InvokeAsync(() => cut.Find($"[data-node-id='{mapping.Id}'] [data-testid=flow-node-delete]").ClickAsync(new()));
        await _dialogs.WaitForAssertionAsync(() => _dialogs.FindAll("[data-testid=flow-delete-confirm]").Count.Should().Be(1));
        await _dialogs.InvokeAsync(() => _dialogs.Find("[data-testid=flow-delete-confirm]").ClickAsync(new()));
        var graph = cut.FindComponent<FlowCanvas>().Instance.Adapter.Capture();
        graph.Nodes.Should().HaveCount(2); graph.Edges.Should().BeEmpty();
        cut.Find("[data-testid=flow-node-name]").GetAttribute("value").Should().Be(action.Name);
        cut.Find("[data-testid=flow-dirty]").TextContent.Should().Contain("Unsaved");
    }

    [Fact]
    public async Task Save_And_Leave_Failure_Keeps_Dialog_And_Draft_Then_Success_Leaves_Once()
    {
        var closed = 0;
        _api.SavePending = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var cut = RenderEditor(p => p.Add(e => e.Closed, () => closed++));
        await cut.WaitForAssertionAsync(() => cut.FindAll("[data-testid=flow-name]").Count.Should().Be(1));
        await cut.InvokeAsync(() => cut.Find("[data-testid=flow-name]").InputAsync(new() { Value = "Retained draft" }));
        await cut.InvokeAsync(() => cut.Find("[data-testid=flow-close]").ClickAsync(new()));
        await _dialogs.WaitForAssertionAsync(() => _dialogs.FindAll("[data-testid=flow-save-leave]").Count.Should().Be(1));
        var saving = _dialogs.InvokeAsync(() => _dialogs.Find("[data-testid=flow-save-leave]").ClickAsync(new()));
        await cut.WaitForAssertionAsync(() => _api.SaveCalls.Should().Be(1));
        await _dialogs.InvokeAsync(() => _dialogs.Find("[data-testid=flow-unsaved-dialog]").KeyDownAsync(new Microsoft.AspNetCore.Components.Web.KeyboardEventArgs { Key = "Escape" }));
        _dialogs.FindAll("[data-testid=flow-unsaved]").Should().ContainSingle(); closed.Should().Be(0);
        _api.SavePending.SetException(new HttpRequestException("Unavailable")); await saving;
        closed.Should().Be(0); _dialogs.Find("[data-testid=flow-unsaved-error]").TextContent.Should().Contain("unsaved edits are preserved");
        cut.Find("[data-testid=flow-name]").GetAttribute("value").Should().Be("Retained draft");
        _api.SavePending = null;
        await _dialogs.InvokeAsync(() => _dialogs.Find("[data-testid=flow-save-leave]").ClickAsync(new()));
        closed.Should().Be(1); _api.SaveCalls.Should().Be(2); _api.PublishCalls.Should().Be(0);
        _dialogs.FindAll("[data-testid=flow-unsaved]").Should().BeEmpty();
    }

    [Fact]
    public async Task Internal_Navigation_Retains_Destination_And_Keep_Editing_Leaves_Draft_Intact()
    {
        var cut = RenderEditor();
        await cut.WaitForAssertionAsync(() => cut.FindAll("[data-testid=flow-name]").Count.Should().Be(1));
        await cut.InvokeAsync(() => cut.Find("[data-testid=flow-name]").InputAsync(new() { Value = "Retained navigation" }));
        var navigation = Services.GetRequiredService<NavigationManager>();
        var original = navigation.Uri;
        await cut.InvokeAsync(() => navigation.NavigateTo("/monitoring?tenantId=17"));
        navigation.Uri.Should().Be(original);
        await _dialogs.WaitForAssertionAsync(() => _dialogs.FindAll("[data-testid=flow-keep-editing]").Count.Should().Be(1));
        MudDialog InlineLeaveDialog() => cut.FindComponents<MudDialog>().Single(dialog =>
            dialog.Instance.UserAttributes?.ContainsKey("data-testid") == true &&
            Equals(dialog.Instance.UserAttributes["data-testid"], "flow-unsaved-dialog")).Instance;
        var previousVisibleChanged = InlineLeaveDialog().VisibleChanged;
        await _dialogs.InvokeAsync(() => _dialogs.Find("[data-testid=flow-keep-editing]").ClickAsync(new()));
        cut.Find("[data-testid=flow-dirty]").TextContent.Should().Contain("Unsaved");
        cut.Find("[data-testid=flow-name]").GetAttribute("value").Should().Be("Retained navigation");
        await cut.InvokeAsync(() => navigation.NavigateTo("/monitoring?tenantId=17"));
        await _dialogs.WaitForAssertionAsync(() => _dialogs.FindAll("[data-testid=flow-save-leave]").Count.Should().Be(1));
        // Mud's detached close completion can report visibility after the successor opens.
        await cut.InvokeAsync(() => previousVisibleChanged.InvokeAsync(false));
        InlineLeaveDialog().GetState(dialog => dialog.Visible).Should().BeTrue();
        cut.Find("[data-testid=flow-dirty]").TextContent.Should().Contain("Unsaved");
        cut.Find("[data-testid=flow-name]").GetAttribute("value").Should().Be("Retained navigation");
        navigation.Uri.Should().Be(original);
        _api.SaveCalls.Should().Be(0); _api.PublishCalls.Should().Be(0);
        await _dialogs.InvokeAsync(() => _dialogs.Find("[data-testid=flow-save-leave]").ClickAsync(new()));
        navigation.Uri.Should().EndWith("/monitoring?tenantId=17");
        _api.SaveCalls.Should().Be(1); _api.PublishCalls.Should().Be(0);
    }

    [Fact]
    public async Task Save_and_publish_keeps_the_returned_version_when_refresh_fails_then_reconciles()
    {
        var definition = Definition();
        var connectorId = Guid.NewGuid();
        definition = definition with
        {
            Enabled = false,
            Draft = definition.Draft with { Nodes = definition.Draft.Nodes.Select(node =>
                node.Kind == FlowNodeKind.CreateIncident ? node with { ConnectorId = connectorId } : node).ToArray() }
        };
        var immutableId = Guid.NewGuid();
        FlowDefinitionDto? refreshed = null;
        _api.GetDefinition = (_, _, _) => refreshed is { } current ? Task.FromResult(current) :
            Task.FromException<FlowDefinitionDto>(new HttpRequestException("Synthetic metadata failure."));
        FlowPublishRequest? submitted = null;
        _api.PublishAttempt = (tenant, id, request, _) =>
        {
            submitted = request;
            var saved = _api.LastSave!;
            return Task.FromResult(new FlowVersionDto(immutableId, id, tenant, 1, saved.Graph, "synthetic", "tester", DateTimeOffset.UtcNow)
            {
                SourceDraftRevision = request.ExpectedRevision,
                SourceDraftIdentity = FlowGraphSerialization.DraftIdentity(saved.Name, saved.Graph)
            });
        };
        var cut = RenderEditor(definition: definition);
        await cut.WaitForAssertionAsync(() => cut.FindAll("[data-testid=flow-name]").Should().ContainSingle());
        await cut.InvokeAsync(() => cut.Find("[data-testid=flow-name]").InputAsync("Synthetic pending publication"));
        cut.Find("[data-testid=flow-publish]").TextContent.Should().Contain("Save and publish");
        await cut.InvokeAsync(() => cut.Find("[data-testid=flow-publish]").ClickAsync());
        _api.SaveCalls.Should().Be(1);
        _api.PublishCalls.Should().Be(1);
        submitted!.ExpectedRevision.Should().Be(definition.Revision + 1);
        cut.Find("[data-testid=flow-dirty]").TextContent.Should().Contain("Published v1").And.Contain("metadata refresh pending");
        cut.Find("[data-testid=flow-published-version]").GetAttribute("href").Should().Contain(immutableId.ToString("D"));
        cut.Find("[data-testid=flow-published-version]").TextContent.Should().Be("View v1");
        cut.Find("[data-testid=flow-publish]").HasAttribute("disabled").Should().BeTrue();

        refreshed = definition with { Name = _api.LastSave!.Name, Draft = _api.LastSave.Graph, Revision = definition.Revision + 2,
            PublishedVersionId = immutableId, PublishedVersionNumber = 1, DraftMatchesPublishedVersion = true };
        await cut.InvokeAsync(() => cut.Find("[data-testid=flow-refresh-publication]").ClickAsync());
        cut.Find("[data-testid=flow-dirty]").TextContent.Should().Contain("Current draft published as v1");
        cut.Markup.Should().Contain("Execution disabled");
        _api.PublishCalls.Should().Be(1);
        cut.FindComponent<FlowCanvas>().Instance.Adapter.ExecutionCalls.Should().Be(0);
    }

    [Fact]
    public async Task Lost_publish_response_is_reconciled_with_the_exact_immutable_version()
    {
        var definition = Definition();
        definition = definition with { Draft = definition.Draft with { Nodes = definition.Draft.Nodes.Select(node =>
            node.Kind == FlowNodeKind.CreateIncident ? node with { ConnectorId = Guid.NewGuid() } : node).ToArray() } };
        var id = Guid.NewGuid();
        var recovered = new FlowVersionDto(id, definition.Id, definition.TenantId, 1, definition.Draft,
            FlowGraphSerialization.Hash(definition.Draft), "tester", DateTimeOffset.UtcNow)
        {
            SourceDraftRevision = definition.Revision,
            SourceDraftIdentity = FlowGraphSerialization.DraftIdentity(definition.Name, definition.Draft)
        };
        _api.PublishAttempt = (_, _, _, _) => Task.FromException<FlowVersionDto>(new HttpRequestException("Reply interrupted"));
        _api.ReloadDefinition = definition with { Revision = definition.Revision + 1, PublishedVersionId = id, PublishedVersionNumber = 1,
            DraftMatchesPublishedVersion = true };
        _api.VersionLookup = (_, version, _) => Task.FromResult(version == id ? recovered : throw new InvalidOperationException());
        var cut = RenderEditor(definition: definition);
        await cut.WaitForAssertionAsync(() => cut.FindAll("[data-testid=flow-name]").Should().ContainSingle());
        await cut.InvokeAsync(() => cut.Find("[data-testid=flow-publish]").ClickAsync());
        cut.Find("[data-testid=flow-error]").TextContent.Should().Contain("receipt was unavailable");
        await cut.InvokeAsync(() => cut.Find("[data-testid=flow-refresh-publication]").ClickAsync());
        cut.Find("[data-testid=flow-result]").TextContent.Should().Contain("The submitted draft was verified");
        cut.Find("[data-testid=flow-published-version]").TextContent.Should().Be("View v1");
        _api.PublishCalls.Should().Be(1);
    }

    [Fact]
    public async Task Save_and_publish_stops_when_a_newer_local_change_arrives_during_save()
    {
        var definition = Definition();
        _api.SavePending = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var cut = RenderEditor(definition: definition);
        await cut.WaitForAssertionAsync(() => cut.FindAll("[data-testid=flow-name]").Should().ContainSingle());
        await cut.InvokeAsync(() => cut.Find("[data-testid=flow-name]").InputAsync("Submitted review"));
        var publish = cut.InvokeAsync(() => cut.Find("[data-testid=flow-publish]").ClickAsync());
        await cut.WaitForAssertionAsync(() => _api.SaveCalls.Should().Be(1));
        await cut.InvokeAsync(() => cut.Find("[data-testid=flow-name]").InputAsync("Later local edit"));
        _api.SavePending.SetResult(definition with { Revision = 8, Name = _api.LastSave!.Name, Draft = _api.LastSave.Graph });
        await publish;
        _api.PublishCalls.Should().Be(0);
        cut.Find("[data-testid=flow-name]").GetAttribute("value").Should().Be("Later local edit");
        cut.Find("[data-testid=flow-dirty]").TextContent.Should().Contain("Unsaved changes");
    }

    private static async Task SelectConnectorAsync(IRenderedComponent<FlowEditor> cut, Guid id)
    {
        await cut.InvokeAsync(() => cut.Find("[data-testid=flow-connector]").ClickAsync());
        await cut.InvokeAsync(() => cut.Find($"[data-connector-id='{id:D}']").ClickAsync());
        await cut.InvokeAsync(() => cut.Find("[data-testid=flow-configuration-apply]").ClickAsync());
    }

    [Fact]
    public async Task Inserted_Ai_Preserves_Final_Incident_And_Ordered_Guidance_Settings_Through_Save_Reload()
    {
        var prompts = _prompts;
        var incident = new FlowConnectorReferenceDto(Guid.NewGuid(), 17, "Service desk", true, true, Revision: 2);
        var netclaw = new FlowConnectorReferenceDto(Guid.NewGuid(), 17, "Netclaw", true, true, Revision: 3) { Kind = FlowActionKind.NetclawInvestigation };
        var cut = RenderEditor(p => p.Add(e => e.Connectors, new[] { incident, netclaw }));
        await cut.WaitForAssertionAsync(() => cut.Find("[data-testid=flow-add-InvestigateWithAi]").HasAttribute("disabled").Should().BeFalse());
        var oldIncident = Definition().Draft.Nodes.Single(node => node.Kind == FlowNodeKind.CreateIncident);
        await cut.InvokeAsync(() => cut.Find($"[data-node-id='{oldIncident.Id}'] [data-testid=flow-node-settings]").ClickAsync(new()));
        await SelectConnectorAsync(cut, incident.Id);
        await cut.InvokeAsync(() => cut.Find("[data-testid=flow-add-InvestigateWithAi]").ClickAsync(new()));
        var adapter = cut.FindComponent<FlowCanvas>().Instance.Adapter;
        var graph = adapter.Capture();
        var ai = graph.Nodes.Single(node => node.Kind == FlowNodeKind.InvestigateWithAi);
        graph.Nodes.Should().Contain(node => node.Id == oldIncident.Id && node.Kind == FlowNodeKind.CreateIncident);
        graph.Edges.Should().Contain(edge => edge.SourceNodeId == ai.Id && edge.TargetNodeId == oldIncident.Id);
        cut.FindAll($"[data-port-node='{ai.Id}'][data-port-direction=output]").Should().ContainSingle();
        await cut.InvokeAsync(() => cut.Find($"[data-node-id='{ai.Id}'] [data-testid=flow-node-settings]").ClickAsync(new()));
        await SelectConnectorAsync(cut, netclaw.Id);
        await cut.InvokeAsync(() => cut.Find("[data-testid=flow-ai-deadline]").ChangeAsync(new() { Value = "11" }));
        await cut.InvokeAsync(() => cut.Find("[data-testid=flow-ai-failure-behavior]").ChangeAsync(new() { Value = ((int)FlowAiFailureBehavior.StopFlow).ToString() }));
        await cut.InvokeAsync(() => cut.Find("[data-testid=flow-manage-prompts]").ClickAsync());
        await cut.WaitForAssertionAsync(() => cut.FindAll("[data-testid=prompt-add]").Should().HaveCount(2));
        await cut.InvokeAsync(() => cut.Find($"[data-prompt-id='{prompts.Storage.Id}']").ClickAsync(new()));
        await cut.InvokeAsync(() => cut.Find($"[data-prompt-id='{prompts.Windows.Id}']").ClickAsync(new()));
        await cut.WaitForAssertionAsync(() => cut.FindAll("[data-testid=prompt-selected]").Should().HaveCount(2));
        await cut.InvokeAsync(() => cut.FindAll("[data-testid=prompt-move-up]")[1].ClickAsync(new()));
        await cut.InvokeAsync(() => cut.Find("[data-testid=flow-configuration-apply]").ClickAsync());
        await cut.InvokeAsync(() => cut.Find("[data-testid=flow-save]").ClickAsync(new()));
        var saved = _api.LastSave!.Graph;
        var settings = saved.Nodes.Single(node => node.Id == ai.Id).AiSettings!;
        settings.DeadlineMinutes.Should().Be(11); settings.FailureBehavior.Should().Be(FlowAiFailureBehavior.StopFlow);
        settings.OptionalPrompts.Should().Equal(new AiPromptReference(prompts.Windows.Id, 1), new AiPromptReference(prompts.Storage.Id, 1));
        FlowGraphValidator.ValidateComplete(saved).Valid.Should().BeTrue();
        _api.ReloadDefinition = Definition() with { Revision = 8, Draft = saved };
        await cut.InvokeAsync(() => cut.Find("[data-testid=flow-reload]").ClickAsync(new()));
        await cut.WaitForAssertionAsync(() => cut.FindComponent<FlowCanvas>().Instance.Adapter.Capture().Nodes.Single(node => node.Id == ai.Id).AiSettings.Should().BeEquivalentTo(settings));
        adapter.ExecutionCalls.Should().Be(0); _api.PublishCalls.Should().Be(0); _api.DryRunCalls.Should().Be(0);
        prompts.WriteCalls.Should().Be(0);
    }

    [Fact]
    public async Task An_existing_incident_can_gain_a_Discord_sibling_and_save_both_owned_targets_without_execution()
    {
        var incident = new FlowConnectorReferenceDto(Guid.NewGuid(), 17, "Service desk", true, true, Revision: 2);
        var discord = new FlowConnectorReferenceDto(Guid.NewGuid(), 17, "Operations Discord", true, true, Revision: 3) { Kind = FlowActionKind.Discord };
        var foreign = discord with { Id = Guid.NewGuid(), TenantId = 99, Name = "Other tenant Discord" };
        var disabled = discord with { Id = Guid.NewGuid(), Enabled = false, Name = "Disabled Discord" };
        var cut = RenderEditor(p => p.Add(e => e.Connectors, new[] { incident, discord, foreign, disabled }));
        await cut.WaitForAssertionAsync(() => cut.FindAll("[data-testid=flow-name]").Count.Should().Be(1));
        var original = Definition().Draft.Nodes.Single(node => node.Kind == FlowNodeKind.CreateIncident);
        await cut.InvokeAsync(() => cut.Find($"[data-node-id='{original.Id}'] [data-testid=flow-node-settings]").ClickAsync(new()));
        await SelectConnectorAsync(cut, incident.Id);
        await cut.InvokeAsync(() => cut.Find("[data-testid=flow-convert-action-group]").ClickAsync(new()));
        await cut.InvokeAsync(() => cut.Find("[data-testid=flow-manage-action-group]").ClickAsync());
        await cut.InvokeAsync(() => cut.Find("[data-testid=flow-action-add]").ClickAsync(new()));
        await cut.InvokeAsync(() => cut.Find("[data-testid=flow-action-target]").ClickAsync());
        cut.FindAll("[data-testid=flow-connector-choice]").Select(option => option.TextContent).Should()
            .NotContain(text => text.Contains("Other tenant", StringComparison.Ordinal) || text.Contains("Disabled Discord", StringComparison.Ordinal));
        await cut.InvokeAsync(() => cut.FindAll("dialog").Last().QuerySelectorAll("button")
            .Single(button => button.TextContent.Trim() == "Cancel").ClickAsync());
        await cut.InvokeAsync(() => cut.Find("[data-testid=flow-configuration-apply]").ClickAsync());
        var graph = cut.FindComponent<FlowCanvas>().Instance.Adapter.Capture();
        var group = graph.Nodes.Single(node => node.Kind == FlowNodeKind.ActionGroup);
        group.Actions.Should().HaveCount(2);
        group.Actions!.Single(action => action.Kind == FlowActionKind.RatelDeskIncident).ConnectorId.Should().Be(incident.Id);
        group.Actions.Single(action => action.Kind == FlowActionKind.Discord).ConnectorId.Should().Be(discord.Id);
        cut.Render(p => p.Add(e => e.Connectors, new[] { incident, discord with { Revision = 4 }, foreign, disabled }));
        await cut.InvokeAsync(() => cut.Find("[data-testid=flow-manage-action-group]").ClickAsync());
        await cut.InvokeAsync(() => cut.FindAll(".flow-dialog-option")
            .Single(button => button.TextContent.Contains("Discord notification", StringComparison.Ordinal)).ClickAsync());
        cut.Find("[data-testid=flow-action-group]").TextContent.Should().Contain("Select the current connection and apply it");
        group.Actions.Single(action => action.Kind == FlowActionKind.Discord).ConnectorRevision.Should().Be(3);
        await cut.InvokeAsync(() => cut.Find("[data-testid=flow-action-target]").ClickAsync(new()));
        await cut.InvokeAsync(() => cut.Find($"[data-connector-id='{discord.Id:D}']").ClickAsync(new()));
        await cut.InvokeAsync(() => cut.Find("fieldset [data-testid=flow-configuration-apply]").ClickAsync(new()));
        await cut.InvokeAsync(() => cut.Find("[data-testid=flow-configuration-apply]").ClickAsync());
        graph = cut.FindComponent<FlowCanvas>().Instance.Adapter.Capture();
        group = graph.Nodes.Single(node => node.Kind == FlowNodeKind.ActionGroup);
        group.Actions!.Single(action => action.Kind == FlowActionKind.Discord).ConnectorRevision.Should().Be(4);
        FlowGraphValidator.ValidateComplete(graph).Valid.Should().BeTrue();
        await cut.InvokeAsync(() => cut.Find("[data-testid=flow-save]").ClickAsync(new()));
        _api.LastSave!.Graph.Nodes.Single(node => node.Kind == FlowNodeKind.ActionGroup).Actions.Should().BeEquivalentTo(group.Actions);
        _api.SaveCalls.Should().Be(1); _api.PublishCalls.Should().Be(0);
        cut.FindComponent<FlowCanvas>().Instance.Adapter.ExecutionCalls.Should().Be(0);
    }


    [Fact]
    public async Task Pure_trace_closes_setup_and_mounts_playback_without_dispatch_then_invalidates_on_edit()
    {
        _api.Preview = request => Task.FromResult(PreviewResult(request));
        var cut = RenderEditor();
        await cut.WaitForAssertionAsync(() => cut.FindAll("[data-testid=flow-name]").Count.Should().Be(1));
        var adapter = cut.FindComponent<FlowCanvas>().Instance.Adapter;
        await cut.InvokeAsync(() => cut.Find("[data-testid=flow-dry-run-toggle]").ClickAsync(new()));
        await cut.InvokeAsync(() => cut.Find("[data-testid=flow-dry-run]").ClickAsync(new()));
        await cut.WaitForAssertionAsync(() => cut.Find("[data-testid=flow-trace-player]").TextContent.Should().Contain("Synthetic preview output"));
        cut.FindAll("[data-testid=flow-preview-dialog]").Should().BeEmpty();
        cut.FindAll("[data-testid=flow-trace-stale]").Should().BeEmpty();
        cut.FindComponent<FlowTracePlayer>().Instance.ScopeId.Should().StartWith("flow-editor-");
        _api.DryRunCalls.Should().Be(1); _api.SaveCalls.Should().Be(0); _api.PublishCalls.Should().Be(0);
        adapter.ExecutionCalls.Should().Be(0);
        await cut.InvokeAsync(() => cut.Find("[data-testid=flow-name]").InputAsync(new() { Value = "Changed draft" }));
        cut.FindAll("[data-testid=flow-trace-player]").Should().BeEmpty();
    }

    [Fact]
    public async Task Old_tenant_preview_response_cannot_mount_trace_after_context_replacement()
    {
        var pending = new TaskCompletionSource<FlowDryRunResultDto>(TaskCreationOptions.RunContinuationsAsynchronously);
        FlowDryRunRequest? submitted = null;
        _api.Preview = request => { submitted = request; return pending.Task; };
        var cut = RenderEditor();
        await cut.WaitForAssertionAsync(() => cut.FindAll("[data-testid=flow-name]").Count.Should().Be(1));
        await cut.InvokeAsync(() => cut.Find("[data-testid=flow-dry-run-toggle]").ClickAsync(new()));
        var preview = cut.InvokeAsync(() => cut.Find("[data-testid=flow-dry-run]").ClickAsync(new()));
        await cut.WaitForAssertionAsync(() => _api.DryRunCalls.Should().Be(1));
        var next = Definition() with { Id = Guid.NewGuid(), TenantId = 23, Name = "Other tenant flow" };
        cut.Render(p => p.Add(e => e.Definition, next).Add(e => e.CanEdit, true).Add(e => e.TenantName, "Tenant 23"));
        await cut.WaitForAssertionAsync(() => cut.Find("[data-testid=flow-name]").GetAttribute("value").Should().Be("Other tenant flow"));
        pending.SetResult(PreviewResult(submitted!));
        await preview;
        cut.Find("[data-testid=flow-name]").GetAttribute("value").Should().Be("Other tenant flow");
        cut.FindAll("[data-testid=flow-trace-player]").Should().BeEmpty();
        cut.FindAll("[data-testid=flow-preview-dialog]").Should().BeEmpty();
        _api.SaveCalls.Should().Be(0); _api.PublishCalls.Should().Be(0);
    }

    [Fact]
    public async Task Execution_preview_uses_the_submitted_graph_and_keeps_sample_setup_when_closed()
    {
        FlowExecutionDryRunRequest? submitted = null;
        _api.ExecutionPreview = request => { submitted = request; return Task.FromResult(PreviewResult(request.Graph)); };
        var definition = Definition() with { Draft = ExecutionPreviewGraph() };
        var cut = RenderEditor(definition: definition);
        await cut.WaitForAssertionAsync(() => cut.FindAll("[data-testid=flow-name]").Should().ContainSingle());
        var adapter = cut.FindComponent<FlowCanvas>().Instance.Adapter;
        await cut.InvokeAsync(() => cut.Find("[data-testid=flow-dry-run-toggle]").ClickAsync(new()));
        cut.FindAll("[data-testid=flow-dry-run-form]").Should().BeEmpty();
        await cut.InvokeAsync(() => cut.Find("[data-testid=flow-sample-execution-id]").ChangeAsync(new() { Value = "9223372036854775807" }));
        await cut.InvokeAsync(() => cut.Find("[data-testid=flow-execution-preview]").ClickAsync(new()));
        await cut.WaitForAssertionAsync(() => cut.FindAll("[data-testid=flow-trace-player]").Should().ContainSingle());
        cut.FindAll("[data-testid=flow-trace-stale]").Should().BeEmpty();
        cut.FindComponent<FlowTracePlayer>().Instance.ExpectedGraphSchemaVersion.Should().Be(2);
        cut.FindComponent<FlowTracePlayer>().Instance.ScopeId.Should().StartWith("flow-editor-");
        submitted!.Input!.ExecutionId.Should().Be("9223372036854775807");
        submitted.Alert.Should().BeNull();
        submitted.Graph.SchemaVersion.Should().Be(2);
        cut.FindAll("[data-testid=flow-preview-dialog]").Should().ContainSingle();
        await cut.InvokeAsync(() => cut.Find("[data-testid=flow-dry-run-toggle]").ClickAsync(new()));
        cut.Find("[data-testid=flow-sample-execution-id]").GetAttribute("value").Should().Be("9223372036854775807");
        _api.DryRunCalls.Should().Be(1); _api.SaveCalls.Should().Be(0); _api.PublishCalls.Should().Be(0);
        adapter.ExecutionCalls.Should().Be(0);
    }

    [Fact]
    public async Task Execution_sample_submit_rejects_changed_graph_then_uses_the_refreshed_graph_without_losing_sample()
    {
        _api.ExecutionPreview = request => Task.FromResult(PreviewResult(request.Graph));
        var definition = Definition() with { Draft = ExecutionPreviewGraph() };
        var cut = RenderEditor(definition: definition);
        await cut.WaitForAssertionAsync(() => cut.FindAll("[data-testid=flow-name]").Should().ContainSingle());
        await cut.InvokeAsync(() => cut.Find("[data-testid=flow-dry-run-toggle]").ClickAsync(new()));
        await cut.InvokeAsync(() => cut.Find("[data-testid=flow-sample-execution-id]").ChangeAsync(new() { Value = "sample-to-keep" }));
        var adapter = cut.FindComponent<FlowCanvas>().Instance.Adapter;
        var source = adapter.Capture().Nodes.Single(node => node.Kind == FlowNodeKind.ExecutionEvent);
        await cut.InvokeAsync(() => adapter.Update(source with { Name = "Current execution trigger" }));
        await cut.InvokeAsync(() => cut.Find("[data-testid=flow-execution-preview]").ClickAsync(new()));
        _api.DryRunCalls.Should().Be(0);
        cut.Find("[data-testid=flow-error]").TextContent.Should().Contain("graph changed");
        cut.Find("[data-testid=flow-sample-execution-id]").GetAttribute("value").Should().Be("sample-to-keep");
        cut.FindComponent<FlowExecutionPreviewSetup>().Instance.Graph.Nodes.Single(node => node.Id == source.Id).Name.Should().Be("Current execution trigger");
        await cut.InvokeAsync(() => cut.Find("[data-testid=flow-execution-preview]").ClickAsync(new()));
        await cut.WaitForAssertionAsync(() => cut.Find("[data-testid=flow-trace-player]").TextContent.Should().Contain("Current execution trigger"));
        cut.FindAll("[data-testid=flow-trace-stale]").Should().BeEmpty();
        _api.DryRunCalls.Should().Be(1); _api.SaveCalls.Should().Be(0); _api.PublishCalls.Should().Be(0);
        adapter.ExecutionCalls.Should().Be(0);
    }

    [Fact]
    public async Task Execution_preview_from_an_old_tenant_cannot_mount_or_restore_old_sample_data()
    {
        var pending = new TaskCompletionSource<FlowDryRunResultDto>(TaskCreationOptions.RunContinuationsAsynchronously);
        FlowExecutionDryRunRequest? submitted = null;
        _api.ExecutionPreview = request => { submitted = request; return pending.Task; };
        var definition = Definition() with { Draft = ExecutionPreviewGraph() };
        var cut = RenderEditor(definition: definition);
        await cut.WaitForAssertionAsync(() => cut.FindAll("[data-testid=flow-name]").Should().ContainSingle());
        await cut.InvokeAsync(() => cut.Find("[data-testid=flow-dry-run-toggle]").ClickAsync(new()));
        await cut.InvokeAsync(() => cut.Find("[data-testid=flow-sample-execution-id]").ChangeAsync(new() { Value = "old-tenant-sample" }));
        var preview = cut.InvokeAsync(() => cut.Find("[data-testid=flow-execution-preview]").ClickAsync(new()));
        await cut.WaitForAssertionAsync(() => _api.DryRunCalls.Should().Be(1));
        var next = definition with { Id = Guid.NewGuid(), TenantId = 23, Name = "Other tenant execution flow" };
        cut.Render(p => p.Add(e => e.Definition, next).Add(e => e.CanEdit, true).Add(e => e.TenantName, "Tenant 23"));
        await cut.WaitForAssertionAsync(() => cut.Find("[data-testid=flow-name]").GetAttribute("value").Should().Be("Other tenant execution flow"));
        pending.SetResult(PreviewResult(submitted!.Graph));
        await preview;
        cut.FindAll("[data-testid=flow-trace-player]").Should().BeEmpty();
        cut.FindAll("[data-testid=flow-preview-dialog]").Should().BeEmpty();
        await cut.InvokeAsync(() => cut.Find("[data-testid=flow-dry-run-toggle]").ClickAsync(new()));
        cut.Find("[data-testid=flow-sample-execution-id]").GetAttribute("value").Should().NotBe("old-tenant-sample");
        _api.SaveCalls.Should().Be(0); _api.PublishCalls.Should().Be(0);
    }

    private static FlowGraphDto ExecutionPreviewGraph()
    {
        var source = new FlowNodeDto(Guid.NewGuid(), FlowNodeKind.ExecutionEvent, "Synthetic execution event", new(40, 100))
        { ExecutionTrigger = new([FlowExecutionSourceKind.Job], [FlowExecutionOutcome.Failed], FlowExecutionScope.AllInTenant) };
        var finish = new FlowNodeDto(Guid.NewGuid(), FlowNodeKind.Finish, "Finish sample", new(420, 100));
        return new(2, [source, finish], [new(source.Id, FlowNodeCatalogue.Event, finish.Id, FlowNodeCatalogue.Input) { Id = Guid.NewGuid() }], new());
    }

    private static FlowDryRunResultDto PreviewResult(FlowDryRunRequest request) => PreviewResult(request.Graph);

    private static FlowDryRunResultDto PreviewResult(FlowGraphDto graph)
    {
        var hash = FlowGraphSerialization.Hash(graph);
        return new(true, false, "inert-preview", null, [graph.Nodes[0].Id], [])
        {
            Trace = new(graph.SchemaVersion, hash, FlowTraceProvenance.Simulated,
                [new(0, graph.Nodes[0].Id, graph.Nodes[0].Name, FlowTraceStepStatus.Completed, "event",
                    FlowTraceProvenance.Simulated, new(FlowTraceDataState.Empty) { Value = JsonSerializer.SerializeToElement("") },
                    new(FlowTraceDataState.Present) { Value = JsonSerializer.SerializeToElement("Synthetic preview output") })])
        };
    }

    [Fact]
    public async Task Local_Undo_Redo_Coalesces_Name_Input_And_Preserves_Current_Viewport_Without_Writes()
    {
        var cut = RenderEditor();
        await cut.WaitForAssertionAsync(() => cut.FindAll("[data-testid=flow-name]").Count.Should().Be(1));
        var original = cut.FindComponent<FlowCanvas>().Instance.Adapter;
        await cut.InvokeAsync(() => cut.Find("[data-testid=flow-name]").InputAsync(new() { Value = "Edited" }));
        await cut.InvokeAsync(() => cut.Find("[data-testid=flow-name]").InputAsync(new() { Value = "Edited name" }));
        await cut.InvokeAsync(() => cut.Find("[data-testid=flow-zoom-out]").ClickAsync(new()));
        var scale = original.Tree.Layout.Scale.Horizontal;
        await cut.InvokeAsync(() => cut.Find("[data-testid=flow-undo]").ClickAsync(new()));
        await cut.WaitForAssertionAsync(() => cut.Find("[data-testid=flow-name]").GetAttribute("value").Should().Be("Incident flow"));
        var undone = cut.FindComponent<FlowCanvas>().Instance.Adapter;
        undone.Should().NotBeSameAs(original);
        undone.Tree.Layout.Scale.Horizontal.Should().Be(scale);
        await cut.WaitForAssertionAsync(() => cut.Find("[data-testid=flow-redo]").HasAttribute("disabled").Should().BeFalse());
        await cut.InvokeAsync(() => cut.Find("[data-testid=flow-redo]").ClickAsync(new()));
        await cut.WaitForAssertionAsync(() => cut.Find("[data-testid=flow-name]").GetAttribute("value").Should().Be("Edited name"));
        cut.FindComponent<FlowCanvas>().Instance.Adapter.Tree.Layout.Scale.Horizontal.Should().Be(scale);
        _api.SaveCalls.Should().Be(0); _api.PublishCalls.Should().Be(0); _api.DryRunCalls.Should().Be(0);
        original.ExecutionCalls.Should().Be(0); undone.ExecutionCalls.Should().Be(0);
    }

    [Fact]
    public async Task Undo_After_Save_Keeps_The_Current_Revision_For_The_Next_Compare_And_Swap()
    {
        var cut = RenderEditor();
        await cut.WaitForAssertionAsync(() => cut.FindAll("[data-testid=flow-name]").Count.Should().Be(1));
        await cut.InvokeAsync(() => cut.Find("[data-testid=flow-name]").InputAsync(new() { Value = "Saved name" }));
        await cut.InvokeAsync(() => cut.Find("[data-testid=flow-save]").ClickAsync(new()));
        _api.LastSave!.ExpectedRevision.Should().Be(7);
        await cut.InvokeAsync(() => cut.Find("[data-testid=flow-undo]").ClickAsync(new()));
        await cut.WaitForAssertionAsync(() => cut.Find("[data-testid=flow-name]").GetAttribute("value").Should().Be("Incident flow"));
        cut.Find("[data-testid=flow-dirty]").TextContent.Should().Contain("Unsaved");
        await cut.InvokeAsync(() => cut.Find("[data-testid=flow-save]").ClickAsync(new()));
        _api.LastSave!.ExpectedRevision.Should().Be(8);
        _api.LastSave.Name.Should().Be("Incident flow");
        _api.PublishCalls.Should().Be(0);
    }

    [Fact]
    public async Task Failed_New_Tenant_Draft_Replacement_Cannot_Display_Or_Save_The_Previous_Graph()
    {
        var cut = RenderEditor();
        await cut.WaitForAssertionAsync(() => cut.FindAll("[data-testid=flow-name]").Count.Should().Be(1));
        await cut.InvokeAsync(() => cut.Find("[data-testid=flow-name]").InputAsync(new() { Value = "Private old tenant draft" }));
        var next = Definition() with { Id = Guid.NewGuid(), TenantId = 23, Name = "Invalid new tenant graph",
            Draft = Definition().Draft with { SchemaVersion = 99 } };
        cut.Render(p => p.Add(e => e.Definition, next).Add(e => e.TenantName, "Tenant 23"));
        await cut.WaitForAssertionAsync(() => cut.Find("[data-testid=flow-error]").TextContent.Should().Contain("cannot be displayed safely"));
        cut.FindAll("[data-testid=flow-name]").Should().BeEmpty();
        cut.FindAll("[data-testid=flow-canvas]").Should().BeEmpty();
        cut.FindAll("[data-testid=flow-save]").Should().BeEmpty();
        _api.SaveCalls.Should().Be(0); _api.PublishCalls.Should().Be(0);
    }

    private IRenderedComponent<FlowEditor> RenderEditor(Action<ComponentParameterCollectionBuilder<FlowEditor>>? extra = null, FlowDefinitionDto? definition = null) => Render<FlowEditor>(p =>
    { p.Add(e => e.Definition, definition ?? Definition()).Add(e => e.CanEdit, true).Add(e => e.CanPublish, true).Add(e => e.TenantName, "Tenant 17"); extra?.Invoke(p); });
    private static readonly Guid FlowId = Guid.NewGuid();
    private static readonly FlowGraphDto Graph = FlowGraphTemplates.IncidentFromAlert();
    internal static FlowDefinitionDto Definition() => new(FlowId, 17, "Incident flow", 7, false, Graph, null, 0, DateTimeOffset.UtcNow);
}

internal sealed class FakeFlowApi : IFlowApiService
{
    public Func<int, FlowQueryDto, CancellationToken, Task<FlowPageDto>>? QueryLookup;
    public Func<int, Guid, FlowDeleteRequest, CancellationToken, Task<FlowDeleteResultDto>>? DeleteLookup;
    public Func<int, Guid, FlowEnabledRequest, CancellationToken, Task<FlowDefinitionDto>>? EnabledLookup;
    public Func<int, Guid, CancellationToken, Task<FlowSummaryDto>>? MetadataLookup;
    public IReadOnlyList<FlowTenantAccessDto>? TenantAccess;
    public readonly List<FlowQueryDto> Queries = [];
    public int DeleteCalls, EnabledCalls;
    public static FlowSummaryDto Summary(FlowDefinitionDto row) => new(row.Id, row.TenantId, row.Name, row.Revision,
        row.Enabled, row.PublishedVersionId, row.PublishedVersionNumber, row.UpdatedAtUtc, row.LatestRun);
    public async Task<FlowPageDto> QueryAsync(int tenantId, FlowQueryDto query, CancellationToken token = default)
    {
        Queries.Add(query);
        if (QueryLookup is not null) return await QueryLookup(tenantId, query, token);
        var rows = (await ListAsync(tenantId, token)).Select(Summary).Where(row => row.TenantId == tenantId &&
            (string.IsNullOrWhiteSpace(query.Search) || row.Name.Contains(query.Search, StringComparison.OrdinalIgnoreCase))).ToArray();
        return new(rows.Skip(query.PageIndex * query.PageSize).Take(query.PageSize).ToArray(), rows.Length, query.PageIndex, query.PageSize);
    }
    public async Task<FlowSummaryDto> GetMetadataAsync(int tenantId, Guid flowId, CancellationToken token = default) =>
        MetadataLookup is null ? Summary(await GetAsync(tenantId, flowId, token)) : await MetadataLookup(tenantId, flowId, token);
    public Task<FlowDeleteResultDto> DeleteAsync(int tenantId, Guid flowId, FlowDeleteRequest request, CancellationToken token = default)
    { DeleteCalls++; return DeleteLookup?.Invoke(tenantId, flowId, request, token) ?? throw new NotSupportedException(); }
    public int CapabilityReads;
    public Func<int, CancellationToken, Task<FlowSchemaCapabilitiesDto>>? Capabilities;
    public int DefinitionSearchCalls, DefinitionDetailsCalls, TargetSearchCalls, TargetSelectionCalls, TemplateReads, TemplateCreates;
    public Func<int, FlowExecutionSourceKind, string?, string?, int, CancellationToken, Task<FlowExecutionDefinitionsPageDto>>? DefinitionSearch;
    public Func<int, FlowExecutionSourceKind, string, CancellationToken, Task<FlowExecutionActionSettingsDto>>? DefinitionDetails;
    public Func<int, FlowExecutionSourceKind, string?, string?, int, CancellationToken, Task<FlowExecutionTargetsPageDto>>? TargetSearch;
    public Func<int, FlowExecutionSourceKind, IReadOnlyList<Guid>, CancellationToken, Task<IReadOnlyList<FlowExecutionTargetSelectionDto>>>? TargetSelections;
    public Func<int, CancellationToken, Task<IReadOnlyList<FlowTemplateDescriptorDto>>>? Templates;
    public Func<int, FlowCreateFromTemplateRequest, CancellationToken, Task<FlowDefinitionDto>>? TemplateCreate;

    public int SaveCalls, PublishCalls, ValidateCalls, DryRunCalls;
    public Func<FlowExecutionDryRunRequest, Task<FlowDryRunResultDto>>? ExecutionPreview;
    public Func<FlowDryRunRequest, Task<FlowDryRunResultDto>>? Preview;
    public FlowSaveDraftRequest? LastSave;
    public TaskCompletionSource<FlowDefinitionDto>? SavePending;
    public FlowDefinitionDto? ReloadDefinition;
    public Func<int, Guid, CancellationToken, Task<FlowVersionDto>>? VersionLookup;
    public Func<int, Guid, CancellationToken, Task<FlowRunDetailDto>>? RunLookup;
    public Func<int, Guid, CancellationToken, Task<IReadOnlyList<FlowVersionDto>>>? VersionsLookup;
    public Func<int, Guid, CancellationToken, Task<IReadOnlyList<FlowRunSummaryDto>>>? RunsLookup;
    public Func<int, Guid, Guid, CancellationToken, Task<FlowRunDetailDto>>? FlowRunLookup;
    public Task<FlowSchemaCapabilitiesDto> GetSchemaCapabilitiesAsync(int tenantId, CancellationToken token = default)
    { CapabilityReads++; return Capabilities?.Invoke(tenantId, token) ?? Task.FromResult(FlowSchemaCapabilities.Current); }
    public Task<FlowExecutionDefinitionsPageDto> SearchExecutionDefinitionsAsync(int tenantId, FlowExecutionSourceKind sourceKind, string? search = null, string? afterId = null, int limit = 50, CancellationToken token = default)
    { DefinitionSearchCalls++; return DefinitionSearch?.Invoke(tenantId, sourceKind, search, afterId, limit, token) ?? Task.FromResult(new FlowExecutionDefinitionsPageDto([])); }
    public Task<FlowExecutionActionSettingsDto> GetExecutionDefinitionAsync(int tenantId, FlowExecutionSourceKind sourceKind, string definitionId, CancellationToken token = default)
    { DefinitionDetailsCalls++; return DefinitionDetails?.Invoke(tenantId, sourceKind, definitionId, token) ?? throw new FlowApiException(HttpStatusCode.NotFound, "execution-definition-unavailable"); }
    public Task<FlowExecutionTargetsPageDto> SearchExecutionTargetsAsync(int tenantId, FlowExecutionSourceKind sourceKind, string? search = null, string? afterId = null, int limit = 50, CancellationToken token = default)
    { TargetSearchCalls++; return TargetSearch?.Invoke(tenantId, sourceKind, search, afterId, limit, token) ?? Task.FromResult(new FlowExecutionTargetsPageDto([])); }
    public Task<IReadOnlyList<FlowExecutionTargetSelectionDto>> GetSelectedExecutionTargetsAsync(int tenantId, FlowExecutionSourceKind sourceKind, IReadOnlyList<Guid> ids, CancellationToken token = default)
    { TargetSelectionCalls++; return TargetSelections?.Invoke(tenantId, sourceKind, ids, token) ?? Task.FromResult<IReadOnlyList<FlowExecutionTargetSelectionDto>>(ids.Select(id => new FlowExecutionTargetSelectionDto(new(id), false)).ToArray()); }
    public Task<IReadOnlyList<FlowTemplateDescriptorDto>> GetTemplatesAsync(int tenantId, CancellationToken token = default)
    { TemplateReads++; return Templates?.Invoke(tenantId, token) ?? Task.FromResult<IReadOnlyList<FlowTemplateDescriptorDto>>([]); }
    public Task<FlowDefinitionDto> CreateFromTemplateAsync(int tenantId, FlowCreateFromTemplateRequest request, CancellationToken token = default)
    { TemplateCreates++; return TemplateCreate?.Invoke(tenantId, request, token) ?? throw new NotSupportedException(); }
    public Task<IReadOnlyList<FlowTenantAccessDto>> GetTenantsAsync(CancellationToken token = default) => Task.FromResult<IReadOnlyList<FlowTenantAccessDto>>(TenantAccess ?? [new(17, "Tenant 17", true, true, true) { CanDelete = true }]);
    public Task<IReadOnlyList<FlowDefinitionDto>> ListAsync(int tenantId, CancellationToken token = default) => Task.FromResult<IReadOnlyList<FlowDefinitionDto>>([FlowEditorTests.Definition()]);
    public Task<FlowDefinitionDto> GetAsync(int tenantId, Guid flowId, CancellationToken token = default) => GetDefinition?.Invoke(tenantId, flowId, token) ?? Task.FromResult(ReloadDefinition ?? FlowEditorTests.Definition());
    public Task<FlowDefinitionDto> CreateAsync(int tenantId, FlowCreateRequest request, CancellationToken token = default) => throw new NotSupportedException();
    public Task<FlowDefinitionDto> SaveAsync(int tenantId, Guid flowId, FlowSaveDraftRequest request, CancellationToken token = default)
    { SaveCalls++; LastSave = request; return SavePending?.Task ?? Task.FromResult(FlowEditorTests.Definition() with { Revision = request.ExpectedRevision + 1, Name = request.Name, Draft = request.Graph }); }
    public Task<FlowDefinitionDto> CloneAsync(int tenantId, Guid flowId, FlowCloneRequest request, CancellationToken token = default) => throw new NotSupportedException();
    public Task<FlowDefinitionDto> SetEnabledAsync(int tenantId, Guid flowId, FlowEnabledRequest request, CancellationToken token = default)
    { EnabledCalls++; return EnabledLookup?.Invoke(tenantId, flowId, request, token) ?? throw new NotSupportedException(); }
    public Func<int, Guid, FlowPublishRequest, CancellationToken, Task<FlowVersionDto>>? PublishAttempt;
    public Func<int, Guid, CancellationToken, Task<FlowDefinitionDto>>? GetDefinition;
    public Task<FlowVersionDto> PublishAsync(int tenantId, Guid flowId, FlowPublishRequest request, CancellationToken token = default)
    {
        PublishCalls++;
        return PublishAttempt?.Invoke(tenantId, flowId, request, token) ?? throw new NotSupportedException();
    }
    public Task<FlowValidationResultDto> ValidateAsync(int tenantId, FlowGraphDto graph, CancellationToken token = default) { ValidateCalls++; return Task.FromResult(graph.SchemaVersion == FlowGraphV2Limits.SchemaVersion ? FlowGraphV2Validator.ValidateComplete(graph) : FlowGraphValidator.ValidateComplete(graph)); }
    public Task<FlowDryRunResultDto> DryRunAsync(int tenantId, FlowDryRunRequest request, CancellationToken token = default) { DryRunCalls++; return Preview?.Invoke(request) ?? Task.FromResult(new FlowDryRunResultDto(false, false, "connector-required", null, [], [new("connector-required")])); }
    public Task<FlowDryRunResultDto> DryRunExecutionAsync(int tenantId, FlowExecutionDryRunRequest request, CancellationToken token = default)
    { DryRunCalls++; return ExecutionPreview?.Invoke(request) ?? throw new InvalidOperationException("No execution preview fixture configured."); }
    public Task<IReadOnlyList<FlowConnectorReferenceDto>> GetConnectorsAsync(int tenantId, CancellationToken token = default) => Task.FromResult<IReadOnlyList<FlowConnectorReferenceDto>>([]);
    public Task<IReadOnlyList<FlowVersionDto>> GetVersionsAsync(int tenantId, Guid flowId, CancellationToken token = default) => VersionsLookup?.Invoke(tenantId, flowId, token) ?? Task.FromResult<IReadOnlyList<FlowVersionDto>>([]);
    public Task<IReadOnlyList<FlowRunSummaryDto>> GetRunsAsync(int tenantId, Guid flowId, CancellationToken token = default) => RunsLookup?.Invoke(tenantId, flowId, token) ?? Task.FromResult<IReadOnlyList<FlowRunSummaryDto>>([]);
    public Task<FlowRunDetailDto> GetRunAsync(int tenantId, Guid flowId, Guid runId, CancellationToken token = default) => FlowRunLookup?.Invoke(tenantId, flowId, runId, token) ?? throw new NotSupportedException();
    public Task<FlowVersionDto> GetVersionAsync(int tenantId, Guid versionId, CancellationToken token = default) => VersionLookup?.Invoke(tenantId, versionId, token) ?? throw new NotSupportedException();
    public Task<FlowRunDetailDto> GetRunByIdAsync(int tenantId, Guid runId, CancellationToken token = default) => RunLookup?.Invoke(tenantId, runId, token) ?? throw new NotSupportedException();
}
