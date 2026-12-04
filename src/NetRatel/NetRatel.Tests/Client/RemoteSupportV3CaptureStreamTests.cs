using System.IO.Pipes;
using Grpc.Core;
using NetRatel.AgentGateway.Contracts.V1;
using NetRatel.Client.Service.RemoteSupport.V3;
using Xunit;

namespace NetRatel.Tests.Client;

public sealed class RemoteSupportV3CaptureStreamTests
{
    [Fact]
    public async Task PipeEofWithOutstandingCreditPreservesTheIoFault()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var name = $"netratel-capture-test-{Guid.NewGuid():N}";
        using var pipe = new NamedPipeServerStream(name, PipeDirection.InOut, 1,
            PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
        using var helper = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous);
        var accepting = pipe.WaitForConnectionAsync(timeout.Token);
        await helper.ConnectAsync(timeout.Token);
        await accepting;

        var capture = StartCapture(pipe, timeout.Token);
        var credit = new byte[1];
        await helper.ReadExactlyAsync(credit, timeout.Token);
        Assert.Equal(WindowsSupportViewPipe.Capture, credit[0]);
        await helper.DisposeAsync();

        await Assert.ThrowsAnyAsync<IOException>(() => capture);
    }

    [Fact]
    public async Task BrokenCaptureWritePreservesTheIoFault()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var pipe = new BrokenWritePipe();

        var failure = await Assert.ThrowsAsync<IOException>(() => StartCapture(pipe, timeout.Token));

        Assert.Same(pipe.Failure, failure);
    }

    [Fact]
    public async Task CreditTransportFailurePreservesTheGrpcStatus()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var pipe = new MemoryStream();
        var unavailable = new RpcException(new Status(StatusCode.Unavailable, "test disconnect"));

        var failure = await Assert.ThrowsAsync<RpcException>(() =>
            RemoteSupportV3MediaClient.RunCaptureStreamAsync(1, pipe, () => true,
                () => Task.FromException<RemoteSupportV3RenderCredit?>(unavailable), RejectFrame, timeout.Token));

        Assert.Same(unavailable, failure);
    }

    [Theory]
    [InlineData(WindowsSupportViewPipe.LocalStopExitCode, RemoteSupportV3ViewEndReason.LocalStop, false)]
    [InlineData(WindowsSupportViewPipe.LocalStopExitCode, RemoteSupportV3ViewEndReason.LocalStop, true)]
    [InlineData(WindowsSupportViewPipe.TargetUnavailableExitCode, RemoteSupportV3ViewEndReason.HelperUnavailable, false)]
    [InlineData(WindowsSupportViewPipe.TargetUnavailableExitCode, RemoteSupportV3ViewEndReason.HelperUnavailable, true)]
    [InlineData(WindowsSupportViewPipe.DesktopUnavailableExitCode, RemoteSupportV3ViewEndReason.DesktopUnavailable, true)]
    public async Task ViewStopsInputAndClassifiesTheHelperInEitherCompletionOrder(int code,
        RemoteSupportV3ViewEndReason reason, bool mediaFirst)
    {
        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var view = CancellationTokenSource.CreateLinkedTokenSource(budget.Token);
        using var pipe = new BrokenWritePipe();
        var credit = new TaskCompletionSource<RemoteSupportV3RenderCredit?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var exit = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var released = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var holdInput = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var input = holdInput.Task.WaitAsync(view.Token);
        var capture = RemoteSupportV3MediaClient.RunCaptureStreamAsync(1, pipe, () => true,
            () => credit.Task.WaitAsync(view.Token), RejectFrame, view.Token);
        var outcome = RemoteSupportV3ViewLifetime.CompleteAsync(exit.Task, capture, input, ReleaseInputAsync(),
            () => exit.Task.IsCompletedSuccessfully ? exit.Task.Result : null, view, _ => { });

        if (mediaFirst)
        {
            credit.SetResult(new() { RouteEpoch = 1, Sequence = 1 });
            await Assert.ThrowsAsync<IOException>(() => capture);
        }
        exit.SetResult(code);

        var result = await outcome.WaitAsync(budget.Token);
        Assert.Equal(reason, result.Reason);
        Assert.Equal(code, result.HelperExitCode);
        Assert.True(released.Task.IsCompletedSuccessfully);
        if (mediaFirst) Assert.Same(pipe.Failure, result.FirstFailure);
        else Assert.Null(result.FirstFailure);

        async Task ReleaseInputAsync()
        {
            try { await input; }
            finally { released.SetResult(); }
        }
    }

    private static Task StartCapture(Stream pipe, CancellationToken ct) =>
        RemoteSupportV3MediaClient.RunCaptureStreamAsync(1, pipe, () => true,
            () => Task.FromResult<RemoteSupportV3RenderCredit?>(new() { RouteEpoch = 1, Sequence = 1 }),
            RejectFrame, ct);

    private static Task RejectFrame(RemoteSupportV3Jpeg _) =>
        throw new InvalidOperationException("A failed capture cannot emit a frame.");

    private sealed class BrokenWritePipe : MemoryStream
    {
        public IOException Failure { get; } = new("test broken pipe");

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default) =>
            ValueTask.FromException(Failure);
    }
}
