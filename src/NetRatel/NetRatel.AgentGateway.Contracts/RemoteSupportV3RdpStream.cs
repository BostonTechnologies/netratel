using Google.Protobuf;
using Grpc.Core;

namespace NetRatel.AgentGateway.Contracts.V1;

public static class RemoteSupportV3RdpStream
{
    public const int MaximumChunkBytes = 32 * 1024;
    public const int MaximumMessageBytes = MaximumChunkBytes + 1024;

    public static async Task RelayAsync(Stream source, Stream destination, IAsyncStreamReader<RemoteSupportV3RdpFrame> input,
        IAsyncStreamWriter<RemoteSupportV3RdpFrame> output, CancellationToken ct)
    {
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var send = SendAsync(source, output, lifetime.Token);
        var receive = ReceiveAsync(destination, input, lifetime.Token);
        var first = await Task.WhenAny(send, receive).ConfigureAwait(false);
        // A Windows listener can send a final NLA response immediately before EOF.
        // Cancelling the outstanding gRPC read resets the entire call. Half-close
        // the Client request first so the gateway can drain the ordered response.
        if (first == send && send.IsCompletedSuccessfully && !receive.IsCompleted &&
            output is IClientStreamWriter<RemoteSupportV3RdpFrame> request && !ct.IsCancellationRequested)
        {
            using var drain = CancellationTokenSource.CreateLinkedTokenSource(ct);
            drain.CancelAfter(TimeSpan.FromSeconds(1));
            try
            {
                await request.CompleteAsync().WaitAsync(drain.Token).ConfigureAwait(false);
                await Task.WhenAny(receive, Task.Delay(Timeout.InfiniteTimeSpan, drain.Token)).ConfigureAwait(false);
            }
            catch (Exception error) when (error is RpcException or OperationCanceledException or InvalidOperationException)
            {
                // The peer can close concurrently. Both pumps are observed below.
                drain.Cancel();
            }
        }
        await lifetime.CancelAsync().ConfigureAwait(false);
        try { await Task.WhenAll(send, receive).ConfigureAwait(false); }
        catch (OperationCanceledException) { ct.ThrowIfCancellationRequested(); }
    }

    private static async Task SendAsync(Stream source, IAsyncStreamWriter<RemoteSupportV3RdpFrame> output, CancellationToken ct)
    {
        var buffer = new byte[MaximumChunkBytes];
        int length;
        while ((length = await source.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
            await output.WriteAsync(new() { Data = ByteString.CopyFrom(buffer, 0, length) }, ct).ConfigureAwait(false);
    }

    private static async Task ReceiveAsync(Stream destination, IAsyncStreamReader<RemoteSupportV3RdpFrame> input, CancellationToken ct)
    {
        while (await input.MoveNext(ct).ConfigureAwait(false))
        {
            var data = input.Current.Data;
            if (data.Length is 0 or > MaximumChunkBytes)
                throw new RpcException(new(StatusCode.InvalidArgument, "Invalid Windows sign-in stream frame."));
            await destination.WriteAsync(data.Memory, ct).ConfigureAwait(false);
            await destination.FlushAsync(ct).ConfigureAwait(false);
        }
    }
}
