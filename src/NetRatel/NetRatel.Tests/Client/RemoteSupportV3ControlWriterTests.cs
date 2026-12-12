using Grpc.Core;
using NetRatel.AgentGateway.Contracts.V1;
using NetRatel.Client.Service.RemoteSupport.V3;
using Xunit;

namespace NetRatel.Tests.Client;

public sealed class RemoteSupportV3ControlWriterTests
{
    [Fact]
    public void ControlReconnectsOnServerFailureButNeverOnDeniedOrInvalidRequests()
    {
        var unknown = new RpcException(new(StatusCode.Unknown, "Server failure"));
        Assert.True(RemoteSupportV3ControlWriter.CanReconnect(unknown));
        Assert.True(RemoteSupportV3ControlWriter.CanReconnect(new AggregateException(unknown, new IOException())));
        foreach (var status in new[] { StatusCode.PermissionDenied, StatusCode.InvalidArgument, StatusCode.Unauthenticated })
            Assert.False(RemoteSupportV3ControlWriter.CanReconnect(
                new AggregateException(unknown, new RpcException(new(status, "Rejected")))));
    }

    [Fact]
    public async Task CancellingOneViewDoesNotCancelAnAlreadyStartedControlWrite()
    {
        var ct = TestContext.Current.CancellationToken;
        using var connection = CancellationTokenSource.CreateLinkedTokenSource(ct);
        using var view = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var transport = new GatedWrite();
        using var writer = new RemoteSupportV3ControlWriter(transport, connection.Token);
        var firstMessage = new RemoteSupportV3AgentControl { Status = new() { SessionId = Guid.NewGuid().ToString("D") } };
        var sent = writer.SendAsync(firstMessage, view.Token);
        Assert.Equal(connection.Token, await transport.Started.Task.WaitAsync(ct));

        var stale = writer.SendAsync(firstMessage, view.Token);
        await view.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => stale);
        Assert.False(sent.IsCompleted);
        transport.Continue.SetResult();
        await sent;
        await writer.SendAsync(new() { Inventory = new() { Generation = 1 } }, connection.Token);
        Assert.Equal(2, transport.Sent);
    }

    [Fact]
    public async Task Fresh_tunnel_offer_waits_for_cleanup_and_observes_control_cancellation()
    {
        var cleanup = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var slot = RemoteSupportV3ControlWriter.WaitForRdpSlotAsync(cleanup.Task, TestContext.Current.CancellationToken);
        Assert.False(slot.IsCompleted);
        using var stopped = new CancellationTokenSource();
        var duplicate = RemoteSupportV3ControlWriter.WaitForRdpSlotAsync(cleanup.Task, stopped.Token);
        await stopped.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => duplicate);
        cleanup.SetResult();
        Assert.True(await slot);
    }

    private sealed class GatedWrite : IClientStreamWriter<RemoteSupportV3AgentControl>
    {
        public TaskCompletionSource<CancellationToken> Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Continue { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Sent { get; private set; }
        public WriteOptions? WriteOptions { get; set; }

        public Task CompleteAsync() => Task.CompletedTask;

        public Task WriteAsync(RemoteSupportV3AgentControl message) => WriteAsync(message, CancellationToken.None);

        public async Task WriteAsync(RemoteSupportV3AgentControl message, CancellationToken cancellationToken)
        {
            Started.TrySetResult(cancellationToken);
            await Continue.Task.WaitAsync(cancellationToken);
            Sent++;
        }
    }
}
