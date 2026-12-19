using NetRatel.AgentGateway.Contracts.V1;
using NetRatel.Client.Service.RemoteSupport.V3;
using Xunit;

namespace NetRatel.Tests.Client;

public sealed class RemoteSupportV3LocalPriorityTests
{
    [Fact]
    public async Task Voice_prompt_blocks_pending_and_new_remote_clicks_and_never_restores_control()
    {
        var indicator = new WindowsSupportControlIndicator();
        indicator.SetDispatcher(() => true);
        using var grant = new CancellationTokenSource();
        indicator.Begin(grant);
        indicator.SetActive(true);
        var queued = indicator.ApplyAsync(() => RemoteSupportV3InputOutcome.Injected, TestContext.Current.CancellationToken);
        indicator.VoicePrompt(true);
        indicator.Dispatch();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => queued);
        using var concurrent = new CancellationTokenSource();
        indicator.Begin(concurrent);
        indicator.VoicePrompt(false);
        Assert.True(grant.IsCancellationRequested);
        Assert.True(concurrent.IsCancellationRequested);
        Assert.Equal(WindowsSupportControlState.ViewOnly, indicator.State);
    }

    [Fact]
    public async Task Physical_priority_prevents_dispatch_of_queued_input_from_the_stopped_grant()
    {
        using var grant = new CancellationTokenSource();
        using var exchange = new CancellationTokenSource();
        var indicator = new WindowsSupportControlIndicator();
        indicator.SetDispatcher(() => true);
        indicator.Begin(grant);
        indicator.SetActive(true);
        var injected = false;
        var work = indicator.ApplyAsync(() =>
        {
            injected = true;
            return RemoteSupportV3InputOutcome.Injected;
        }, exchange.Token);

        indicator.Stop(RemoteSupportV3InputOutcome.LocalPriority);
        indicator.Dispatch();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => work);
        Assert.False(exchange.IsCancellationRequested);
        Assert.False(injected);
        Assert.Equal(RemoteSupportV3InputOutcome.LocalPriority, indicator.StopReason);
        Assert.Equal(WindowsSupportControlState.ViewOnly, indicator.State);
    }

    [Fact]
    public async Task Physical_input_while_paused_preserves_approval_but_explicit_stop_revokes_it()
    {
        using var grant = new CancellationTokenSource();
        var indicator = new WindowsSupportControlIndicator();
        indicator.SetDispatcher(() => true);
        indicator.Begin(grant);

        indicator.Stop(RemoteSupportV3InputOutcome.LocalPriority);
        Assert.Equal(WindowsSupportControlState.Paused, indicator.State);
        var activation = indicator.ApplyAsync(() => RemoteSupportV3InputOutcome.Lifecycle, grant.Token);
        indicator.Stop();
        indicator.Dispatch();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => activation);
        Assert.Equal(RemoteSupportV3InputOutcome.LocalStop, indicator.StopReason);
    }
}
