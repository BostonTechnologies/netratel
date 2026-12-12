using System;
using System.Threading;
using System.Threading.Tasks;
using Grpc.Core;
using NetRatel.AgentGateway.Contracts.V1;
using NetRatel.Client.Service.Gateway;

namespace NetRatel.Client.Service.RemoteSupport.V3;

internal sealed class RemoteSupportV3ControlWriter(
    IClientStreamWriter<RemoteSupportV3AgentControl> transport, CancellationToken connectionToken) : IDisposable
{
    private readonly SemaphoreSlim _writer = new(1);

    // Older servers return Unknown for an unhandled admission timeout. Reconnect only
    // this control stream, never replay an operation, a credential or an approval.
    internal static bool CanReconnect(Exception error) => GatewayFailure.AllLeaves(error, leaf =>
        GatewayReconnectPolicy.IsRecoverable(leaf) || leaf is RpcException { StatusCode: StatusCode.Unknown } or
            RpcException { StatusCode: StatusCode.PermissionDenied, Status.Detail:
                "tenant_disabled" or "invalid_viewer_origin" or "unsupported_topology" });

    internal static async Task<bool> WaitForRdpSlotAsync(Task previous, CancellationToken ct)
    {
        try
        {
            await previous.WaitAsync(TimeSpan.FromSeconds(2), ct).ConfigureAwait(false);
            return true;
        }
        catch (TimeoutException) when (!previous.IsCompleted) { return false; }
    }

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
