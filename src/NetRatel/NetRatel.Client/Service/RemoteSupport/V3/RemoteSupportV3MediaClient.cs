using System;
using System.Buffers.Binary;
using System.IO;
using System.Runtime.ExceptionServices;
using System.Runtime.Versioning;
using System.Threading;
using System.Threading.Tasks;
using Akka.Actor;
using Akka.Streams;
using Akka.Streams.Dsl;
using Akka.Util;
using Google.Protobuf;
using Grpc.Core;
using Grpc.Net.Client;
using NetRatel.AgentGateway.Contracts.V1;
using NetRatel.Client.Service.Gateway;
using NetRatel.Shared.Contracts.RemoteSupport;

namespace NetRatel.Client.Service.RemoteSupport.V3;

internal static class RemoteSupportV3MediaClient
{
    [SupportedOSPlatform("windows")]
    public static async Task RunAsync(Uri endpoint, GatewayPresenceSession presence, string accessToken,
        RemoteSupportV3MediaGrant grant, Stream capture, Func<bool> targetIsCurrent, bool managedDesktop, CancellationToken ct)
    {
        if (grant.RouteEpoch <= 0 || grant.Grant.Length != RemoteSupportV3Protocol.GrantBytes)
            throw new IOException("Invalid Remote Support route grant.");
        using var channel = GrpcChannel.ForAddress(endpoint, new GrpcChannelOptions
        {
            MaxReceiveMessageSize = 1024,
            MaxSendMessageSize = RemoteSupportV3Protocol.MaximumMediaMessageBytes
        });
        var client = new AgentRemoteSupportV3MediaGateway.AgentRemoteSupportV3MediaGatewayClient(channel);
        using var call = client.Connect(RemoteSupportV3Client.RpcHeaders(presence, accessToken), cancellationToken: ct);
        await call.RequestStream.WriteAsync(new RemoteSupportV3AgentMedia
        {
            Hello = new() { Presence = RemoteSupportV3Client.ToHello(presence, managedDesktop), Route = grant,
                DisplaySelection = !managedDesktop }
        }, ct).ConfigureAwait(false);

        await RunCaptureStreamAsync(grant.RouteEpoch, capture, targetIsCurrent,
            async () => await call.ResponseStream.MoveNext(ct).ConfigureAwait(false) ? call.ResponseStream.Current : null,
            frame => call.RequestStream.WriteAsync(new RemoteSupportV3AgentMedia { Frame = frame }, ct), ct)
            .ConfigureAwait(false);
    }

    internal static async Task RunCaptureStreamAsync(long routeEpoch, Stream capture, Func<bool> targetIsCurrent,
        Func<Task<RemoteSupportV3RenderCredit?>> readCredit, Func<RemoteSupportV3Jpeg, Task> writeFrame,
        CancellationToken ct)
    {
        var system = ActorSystem.Create("NetRatelSupportView");
        try
        {
            using var materializer = ActorMaterializer.Create(system, ActorMaterializerSettings.Create(system).WithInputBuffer(1, 1));
            // The server issues the first credit after consent and one new credit
            // only after the preceding snapshot was rendered. The helper has no queue.
            var (kill, completion) = Source.UnfoldAsync<long, RemoteSupportV3Jpeg>(0, async previous =>
                {
                    if (await readCredit().ConfigureAwait(false) is not { } credit)
                        return Option<(long, RemoteSupportV3Jpeg)>.None;
                    if (credit.RouteEpoch != routeEpoch || credit.Sequence != previous + 1 || !targetIsCurrent())
                        throw new IOException("The capture credit or exact target is no longer valid.");

                    var frame = await CaptureAsync(capture, credit, ct).ConfigureAwait(false);
                    if (!targetIsCurrent()) throw new IOException("The exact target changed during capture.");
                    return (credit.Sequence, frame);
                })
                .ViaMaterialized(KillSwitches.Single<RemoteSupportV3Jpeg>(), Keep.Right)
                .SelectAsync(1, async frame =>
                {
                    await writeFrame(frame).ConfigureAwait(false);
                    return frame.Sequence;
                })
                .ToMaterialized(Sink.Ignore<long>(), Keep.Both)
                .Run(materializer);
            using var cancel = ct.Register(() => kill.Abort(new OperationCanceledException(ct)));
            await completion.ConfigureAwait(false);
        }
        catch (AggregateException error) when (error.Flatten().InnerExceptions is [var failure])
        {
            // UnfoldAsync forwards the task's AggregateException. Keep the original
            // pipe or gRPC exception and its throw site for the owning view.
            ExceptionDispatchInfo.Throw(failure);
        }
        finally { await system.Terminate().ConfigureAwait(false); }
    }

    private static async Task<RemoteSupportV3Jpeg> CaptureAsync(Stream pipe, RemoteSupportV3RenderCredit credit, CancellationToken ct)
    {
        var header = new byte[WindowsSupportViewPipe.FrameHeaderBytes];
        if (credit.Quality > (uint)RemoteSupportV3Quality.HighClarity)
            throw new IOException("Invalid capture quality.");
        await WriteCaptureCreditAsync(pipe, credit, ct).ConfigureAwait(false);
        await pipe.ReadExactlyAsync(header, ct).ConfigureAwait(false);
        var length = BinaryPrimitives.ReadInt32LittleEndian(header);
        var width = BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(4));
        var height = BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(8));
        if (length is <= 0 or > RemoteSupportV3Protocol.MaximumFrameBytes || !RemoteSupportV3Protocol.ValidDimensions(width, height))
            throw new IOException("The snapshot exceeds its negotiated bounds.");

        var (generation, topology) = await ReadDisplayAsync(pipe, credit.Display is not null, ct).ConfigureAwait(false);
        var jpeg = new byte[length];
        await pipe.ReadExactlyAsync(jpeg, ct).ConfigureAwait(false);
        return new()
        {
            RouteEpoch = credit.RouteEpoch,
            Sequence = credit.Sequence,
            Width = width,
            Height = height,
            CapturedUnixMs = BinaryPrimitives.ReadInt64LittleEndian(header.AsSpan(12)),
            DisplayGeneration = generation,
            DisplayTopology = topology,
            Jpeg = UnsafeByteOperations.UnsafeWrap(jpeg)
        };
    }

    private static async Task WriteCaptureCreditAsync(Stream pipe, RemoteSupportV3RenderCredit credit, CancellationToken ct)
    {
        var quality = (byte)(WindowsSupportViewPipe.Capture + credit.Quality);
        if (credit.Display is not { } display)
        {
            await pipe.WriteAsync(new[] { quality }, ct).ConfigureAwait(false);
            return;
        }
        if (display.Generation < 0 || display.Id > RemoteSupportV3Protocol.MaximumDisplays ||
            (display.Generation == 0) != (display.Id == 0))
            throw new IOException("The requested display selection is invalid.");
        var packet = new byte[1 + WindowsSupportViewPipe.DisplayExtensionBytes];
        packet[0] = (byte)(quality | WindowsSupportViewPipe.DisplayCreditFlag);
        BinaryPrimitives.WriteInt64LittleEndian(packet.AsSpan(1), display.Generation);
        BinaryPrimitives.WriteUInt32LittleEndian(packet.AsSpan(9), display.Id);
        await pipe.WriteAsync(packet, ct).ConfigureAwait(false);
    }

    private static async Task<(long Generation, RemoteSupportV3DisplayTopology? Topology)> ReadDisplayAsync(Stream pipe,
        bool negotiated, CancellationToken ct)
    {
        if (!negotiated) return (1, null);
        var extension = new byte[WindowsSupportViewPipe.DisplayExtensionBytes];
        await pipe.ReadExactlyAsync(extension, ct).ConfigureAwait(false);
        var generation = BinaryPrimitives.ReadInt64LittleEndian(extension);
        var length = BinaryPrimitives.ReadInt32LittleEndian(extension.AsSpan(8));
        if (generation <= 0 || length is <= 0 or > RemoteSupportV3Protocol.MaximumDisplayTopologyBytes)
            throw new IOException("The display topology exceeds its negotiated bounds.");
        var metadata = new byte[length];
        await pipe.ReadExactlyAsync(metadata, ct).ConfigureAwait(false);
        return (generation, RemoteSupportV3DisplayTopology.Parser.ParseFrom(metadata));
    }
}
