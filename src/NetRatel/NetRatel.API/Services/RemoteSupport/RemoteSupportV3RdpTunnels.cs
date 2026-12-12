using System.Collections.Concurrent;
using System.Security.Cryptography;
using Google.Protobuf;
using Grpc.Core;
using NetRatel.AgentGateway.Contracts.V1;
using NetRatel.Application.Presence;
using NetRatel.Application.RemoteSupport;
using NetRatel.Shared.Contracts.RemoteSupport;

namespace NetRatel.API.Services.RemoteSupport;

internal sealed class RemoteSupportV3RdpTunnels
{
    private readonly ConcurrentDictionary<RemoteSupportSessionKey, PendingTunnel> _pending = new();

    public async Task RelayAsync(RemoteSupportV3ControlEdge edge, Guid sessionId, Stream clientToWindows,
        Stream windowsToClient, CancellationToken lease, Func<CancellationToken, Task>? ready = null)
    {
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(edge.Token, lease);
        using var startup = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        startup.CancelAfter(TimeSpan.FromSeconds(8));
        var key = new RemoteSupportSessionKey(edge.Client.TenantId, edge.Client.AgentId, sessionId);
        var grant = ByteString.CopyFrom(RandomNumberGenerator.GetBytes(RemoteSupportV3Protocol.GrantBytes));
        var tunnel = new PendingTunnel(edge.Agent, grant);
        if (sessionId == Guid.Empty || !_pending.TryAdd(key, tunnel))
            throw new InvalidOperationException("The Windows sign-in connection already exists or is invalid.");

        try
        {
            lifetime.Token.ThrowIfCancellationRequested();
            if (!edge.TrySend(new() { RdpOffer = new() { SessionId = sessionId.ToString("D"), AttachGrant = grant } }))
                throw new IOException("The Client's Remote Support connection is unavailable.");

            var peer = await tunnel.Attached.Task.WaitAsync(startup.Token).ConfigureAwait(false);
            using var handshake = CancellationTokenSource.CreateLinkedTokenSource(startup.Token, peer.Token);
            await peer.Output.WriteAsync(new() { Ready = true }, handshake.Token).ConfigureAwait(false);
            if (!await peer.Input.MoveNext(handshake.Token).ConfigureAwait(false) || !peer.Input.Current.Ready)
                throw new IOException("The Client's local Remote Desktop listener is unavailable.");
            if (ready is not null) await ready(handshake.Token).ConfigureAwait(false);

            using var relay = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token, peer.Token);
            await RemoteSupportV3RdpStream.RelayAsync(clientToWindows, windowsToClient, peer.Input, peer.Output, relay.Token)
                .ConfigureAwait(false);
        }
        finally
        {
            _pending.TryRemove(key, out _);
            tunnel.Completed.TrySetResult();
        }
    }

    public async Task AttachAsync(ClientKey client, RemoteSupportV3Agent agent, RemoteSupportV3RdpOffer offer,
        IAsyncStreamReader<RemoteSupportV3RdpFrame> input, IServerStreamWriter<RemoteSupportV3RdpFrame> output, CancellationToken ct)
    {
        if (!Guid.TryParseExact(offer.SessionId, "D", out var id) || offer.AttachGrant.Length != RemoteSupportV3Protocol.GrantBytes ||
            !_pending.TryGetValue(new(client.TenantId, client.AgentId, id), out var tunnel) || tunnel.Agent != agent ||
            !CryptographicOperations.FixedTimeEquals(offer.AttachGrant.Span, tunnel.Grant.Span) ||
            !tunnel.Attached.TrySetResult(new(input, output, ct)))
            throw new RpcException(new(StatusCode.PermissionDenied, "Windows sign-in attachment refused."));

        await tunnel.Completed.Task.WaitAsync(ct).ConfigureAwait(false);
    }

    private sealed class PendingTunnel(RemoteSupportV3Agent agent, ByteString grant)
    {
        public RemoteSupportV3Agent Agent { get; } = agent;
        public ByteString Grant { get; } = grant;
        public TaskCompletionSource<Peer> Attached { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Completed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private sealed record Peer(IAsyncStreamReader<RemoteSupportV3RdpFrame> Input,
        IServerStreamWriter<RemoteSupportV3RdpFrame> Output, CancellationToken Token);
}
