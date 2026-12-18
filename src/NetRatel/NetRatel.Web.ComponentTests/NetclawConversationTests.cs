using Bunit;
using Microsoft.Extensions.DependencyInjection;
using MudBlazor.Services;
using NetRatel.Shared.Contracts.Netclaw;
using NetRatel.Web.Components.Shared.Netclaw;
using Xunit;

namespace NetRatel.Web.ComponentTests;

public sealed class NetclawConversationTests : AsyncBunitContext
{
    public NetclawConversationTests()
    {
        Services.AddLogging();
        Services.AddMudServices(options => options.PopoverOptions.CheckForPopoverProvider = false);
        JSInterop.Mode = JSRuntimeMode.Loose;
        JSInterop.SetupModule("./js/netclaw-conversation.js");
        JSInterop.SetupModule("./js/netclaw-chat.js");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Unconfirmed_report_copies_only_saved_identifiers_without_recovery(bool chat)
    {
        var now = DateTimeOffset.UtcNow;
        var message = Guid.NewGuid();
        var conversation = Guid.NewGuid();
        var snapshot = new InvestigationSnapshotDto(new(conversation, 17, "sensitive title", InvestigationState.DeliveryUnknown,
            chat ? [] : [Guid.NewGuid()], null, null, now, "sensitive actor"), 9, message, [], [], [],
            Draft: "sensitive draft", Recovery: new(now, "sensitive detail"))
        {
            UnconfirmedReportSessionId = "original-session",
            FollowUp = new(3, now, [], [new("reminder-7", false) { Unconfirmed = true }, new("other", true)])
        };
        var sends = 0;
        var cut = Render<NetclawConversation>(p => p.Add(x => x.Snapshot, snapshot)
            .Add(x => x.Send, () => { sends++; }).Add(x => x.Recover, () => { sends++; }));
        var button = Assert.Single(cut.FindAll(".chat-recovery button"));
        Assert.Equal("Copy report details", button.TextContent);
        button.Click();
        var receipt = Assert.IsType<string>(JSInterop.VerifyInvoke("navigator.clipboard.writeText").Arguments.Single());
        Assert.Contains(conversation.ToString(), receipt);
        Assert.Contains(message.ToString(), receipt);
        Assert.Contains("original-session", receipt);
        Assert.Contains("reminder-7", receipt);
        Assert.Contains("DeliveryUnknown", receipt);
        Assert.DoesNotContain("sensitive", receipt);
        Assert.DoesNotContain("other", receipt);
        Assert.Equal(0, sends);
    }

    [Fact]
    public void Recovered_terminal_count_keeps_business_outcome_uncertainty_visible_when_continuation_is_ready()
    {
        var now = DateTimeOffset.UtcNow;
        const string summary = "The remote turn ended. Historical success/failure is unavailable; verify side effects before continuing.";
        var snapshot = new InvestigationSnapshotDto(new(Guid.NewGuid(), 17, "Recovered conversation", InvestigationState.Idle, [], null, null, now, "operator"),
            0, null, [], [], [], Recovery: new(now, summary));
        var cut = Render<NetclawConversation>(p => p.Add(x => x.Snapshot, snapshot).Add(x => x.CanEditMessage, true).Add(x => x.CanInvestigate, true));
        Assert.Contains(summary, cut.Find(".chat-recovery").TextContent);
        Assert.False(cut.Find("textarea").HasAttribute("disabled"));
    }

    [Theory]
    [InlineData(InvestigationState.DeliveryUnknown)]
    [InlineData(InvestigationState.Processing)]
    [InlineData(InvestigationState.AwaitingApproval)]
    public void Shared_chat_and_ops_surface_keeps_recovery_result_and_last_attempt_visible(InvestigationState state)
    {
        var now = DateTimeOffset.UtcNow;
        const string summary = "The daemon cannot provide the exact historical outcome. Nothing was resent.";
        var snapshot = new InvestigationSnapshotDto(new(Guid.NewGuid(), 17, "Saved conversation", state, [], null, null, now, "operator"),
            0, Guid.NewGuid(), [], [], [], Recovery: new(now, summary));
        var cut = Render<NetclawConversation>(p => p.Add(x => x.Snapshot, snapshot).Add(x => x.Busy, true).Add(x => x.CanInvestigate, true));
        Assert.Contains(summary, cut.Find(".chat-recovery").TextContent);
        Assert.Contains("Last recovery attempt:", cut.Find(".chat-recovery").TextContent);
        if (state != InvestigationState.DeliveryUnknown) Assert.True(cut.Find("textarea").HasAttribute("disabled"));
        else Assert.Contains("before sending another message", cut.Find(".chat-archived").TextContent);
        if (state == InvestigationState.DeliveryUnknown)
        {
            Assert.Contains("connection", cut.Find(".chat-recovery").TextContent, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("Recovering…", cut.Find(".chat-recovery button").TextContent);
            Assert.True(cut.Find(".chat-recovery button").HasAttribute("disabled"));
        }
    }

    [Fact]
    public void Attachment_limitation_is_visible_without_fabricating_a_recovery_attempt()
    {
        var now = DateTimeOffset.UtcNow;
        const string summary = "A terminal event alone cannot confirm this message without a turn snapshot.";
        var snapshot = new InvestigationSnapshotDto(new(Guid.NewGuid(), 17, "Attached session", InvestigationState.Processing, [], null, null, now, "operator"),
            0, Guid.NewGuid(), [], [], [], Recovery: new(null, summary));
        var cut = Render<NetclawConversation>(p => p.Add(x => x.Snapshot, snapshot));
        Assert.Contains("Session status", cut.Find(".chat-recovery").TextContent);
        Assert.Contains(summary, cut.Find(".chat-recovery").TextContent);
        Assert.DoesNotContain("Last recovery attempt:", cut.Find(".chat-recovery").TextContent);
    }

    [Theory]
    [InlineData(InvestigationState.Idle)]
    [InlineData(InvestigationState.DeliveryUnknown)]
    public void Rejected_history_has_an_actionable_status_instead_of_an_ineffective_recover_button(InvestigationState state)
    {
        var now = DateTimeOffset.UtcNow;
        var snapshot = new InvestigationSnapshotDto(new(Guid.NewGuid(), 17, "Failed conversation", state, [], null, null, now, "operator"),
            0, Guid.NewGuid(), [], [], [], Recovery: new(null, "Archive this conversation and start a new chat. Nothing was resent.", "provider_history_invalid_name"));
        var cut = Render<NetclawConversation>(p => p.Add(x => x.Snapshot, snapshot).Add(x => x.CanInvestigate, true));
        Assert.Contains("History rejected", cut.Find(".chat-assistant-identity").TextContent);
        Assert.Contains("Archive this conversation", cut.Find(".chat-recovery").TextContent);
        Assert.Empty(cut.FindAll(".chat-recovery button"));
        Assert.NotEmpty(cut.FindAll("[aria-label='Archive chat']"));
    }

    [Fact]
    public async Task Fullscreen_stays_on_same_shared_surface_with_draft_trace_and_read_only_authority()
    {
        var id = Guid.NewGuid(); var now = DateTimeOffset.UtcNow;
        InvestigationEventDto[] events = [new(1, "tool_call", "netclaw/tool: started", null, "call-1", null, now)];
        var snapshot = new InvestigationSnapshotDto(new(id, 17, "Saved conversation", InvestigationState.Archived, [], null, null, now, "reader"), 1, null, events, [], []);
        var cut = Render<NetclawConversation>(p => p.Add(x => x.Snapshot, snapshot).Add(x => x.Events, events).Add(x => x.Message, "retained draft").Add(x => x.Error, "Retained validation error"));
        var instance = cut.Instance;
        Assert.Empty(cut.FindAll("[aria-label='Archive chat']"));
        Assert.Contains("netclaw/tool: started", cut.Find("summary").TextContent);
        Assert.Contains("Details were not recorded", cut.Markup);
        var trace = cut.FindComponent<NetclawTraceRow>().Instance;
        await cut.Find("[data-testid=conversation-fullscreen]").ClickAsync(new());
        Assert.Same(instance, cut.Instance); Assert.Same(trace, cut.FindComponent<NetclawTraceRow>().Instance);
        Assert.Equal("retained draft", cut.Instance.Message);
        Assert.Contains("Retained validation error", cut.Find("[role=alert]").TextContent);
        Assert.NotEmpty(cut.FindAll("[aria-label='Restore conversation']"));
        await cut.InvokeAsync(() => cut.Instance.RestoreConversation());
        Assert.NotEmpty(cut.FindAll("[aria-label='Maximise conversation']"));
        Assert.Same(trace, cut.FindComponent<NetclawTraceRow>().Instance);
    }
}
