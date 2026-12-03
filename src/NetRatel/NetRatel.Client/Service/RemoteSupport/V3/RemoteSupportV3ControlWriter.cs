using System;
using System.Threading;
using System.Threading.Tasks;
using Grpc.Core;
using NetRatel.AgentGateway.Contracts.V1;

namespace NetRatel.Client.Service.RemoteSupport.V3;

internal sealed class RemoteSupportV3ControlWriter(
    IClientStreamWriter<RemoteSupportV3AgentControl> transport, CancellationToken connectionToken) : IDisposable
{
    private readonly SemaphoreSlim _writer = new(1);

    public async Task SendAsync(RemoteSupportV3AgentControl frame, CancellationToken operationToken)
    {
        await _writer.WaitAsync(operationToken).ConfigureAwait(false);
        try
        {
            operationToken.ThrowIfCancellationRequested();
            // A cancellation during WriteAsync cancels the whole gRPC call.
            // Only the admitted control connection owns an in-progress write.
            await transport.WriteAsync(frame, connectionToken).ConfigureAwait(false);
        }
        finally { _writer.Release(); }
    }

    public void Dispose() => _writer.Dispose();
}
