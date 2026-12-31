using System.Buffers.Binary;
using System.Net.WebSockets;
using System.Security.Cryptography;
using Akka.Actor;
using Akka.Streams;
using Akka.Streams.Dsl;
using Akka.Util;
using NetRatel.Application.RemoteSupport;
using NetRatel.Shared.Contracts.RemoteSupport;

namespace NetRatel.API.Services.RemoteSupport;

internal sealed class RemoteSupportV3Relay(ActorSystem system, RemoteSupportV3Runtime runtime, RemoteSupportV3Admission admission,
    TimeProvider clock, ILogger<RemoteSupportV3Relay> logger)
{
    private static readonly TimeSpan HandshakeTimeout = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan MediaAttachmentTimeout = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan FirstFrameTimeout = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan FrameProgressTimeout = TimeSpan.FromSeconds(8);

    public async Task RunAsync(WebSocket socket, RemoteSupportV3LocalView view, RemoteSupportV3Login login, bool qualityRequested,
        CancellationToken stopping, bool displaysRequested = false)
    {
        using var activity = RemoteSupportV3Diagnostics.Activity.StartActivity("remote_support.viewer");
        activity?.SetTag("support.session.id", view.Session.Key.RemoteSupportSessionId);
        using var closed = CancellationTokenSource.CreateLinkedTokenSource(stopping, view.Token);
        RemoteSupportV3ViewerAttachment? attachment = null;
        Task? receiver = null;
        try
        {
            using (var hello = CancellationTokenSource.CreateLinkedTokenSource(closed.Token))
            {
                hello.CancelAfter(HandshakeTimeout);
                var bytes = new byte[RemoteSupportV3Protocol.GrantBytes];
                try
                {
                    await RemoteSupportV3MediaWire.ReadExactlyOneBinaryMessageAsync(socket, bytes, hello.Token).ConfigureAwait(false);
                    attachment = view.AttachViewer(login.Operator, bytes);
                    if (attachment is null) return;
                }
                finally { CryptographicOperations.ZeroMemory(bytes); }
            }

            var flow = attachment.Flow;
            var qualityEnabled = qualityRequested && view.Edge.AdaptiveCapture;
            if (qualityEnabled) flow.EnableQualitySelection();
            receiver = ReceiveAsync(socket, flow, closed);
            if (!await IsAuthorizedAsync(view, login, closed.Token).ConfigureAwait(false))
            {
                await runtime.RevokeViewerAsync(view).ConfigureAwait(false);
                return;
            }
            if (!await runtime.BeginViewerAsync(view, closed.Token).ConfigureAwait(false)) return;
            if (view.ViewerInstance.HasValue)
            {
                using var confirmation = CancellationTokenSource.CreateLinkedTokenSource(closed.Token);
                confirmation.CancelAfter(HandshakeTimeout);
                var message = qualityEnabled ? "NRH3\u0001"u8.ToArray() : "NRH3"u8.ToArray();
                await socket.SendAsync(message.AsMemory(), WebSocketMessageType.Binary, true, confirmation.Token)
                    .ConfigureAwait(false);
            }

            await view.Ready.WaitAsync(closed.Token).ConfigureAwait(false);
            if (!await IsAuthorizedAsync(view, login, closed.Token).ConfigureAwait(false))
            {
                await runtime.RevokeViewerAsync(view).ConfigureAwait(false);
                return;
            }
            var requested = clock.GetTimestamp();
            var acquired = await runtime.AcquireAsync(view, attachment).ConfigureAwait(false);
            if (acquired?.Route is not { } route) return;

            using var lease = CancellationTokenSource.CreateLinkedTokenSource(closed.Token);
            SetLocalDeadline(lease, acquired, requested);
            var renewed = RenewAsync(view, login, route.Epoch, route.ExpiresAtUtc - acquired.UpdatedAtUtc, lease);
            try
            {
                var media = await attachment.Media.Task.WaitAsync(MediaAttachmentTimeout, clock, lease.Token).ConfigureAwait(false);
                await StreamAsync(socket, view, route.Epoch, media, flow, displaysRequested && media.SupportsDisplaySelection,
                    lease.Token).ConfigureAwait(false);
            }
            finally
            {
                await lease.CancelAsync().ConfigureAwait(false);
                await renewed.ConfigureAwait(false);
            }
        }
        catch (Exception exception) when (exception is IOException or WebSocketException or OperationCanceledException or
            Grpc.Core.RpcException or TimeoutException or global::Akka.Remote.RemoteException)
        {
            logger.LogDebug("Remote Support V3 relay ended ({FailureType}).", exception.GetType().Name);
        }
        finally
        {
            await closed.CancelAsync().ConfigureAwait(false);
            if (receiver is not null) await receiver.ConfigureAwait(false);
            if (attachment is not null) await runtime.DisconnectAsync(view, attachment).ConfigureAwait(false);
            if (socket.State is WebSocketState.Open or WebSocketState.CloseReceived)
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(1));
                try
                {
                    await socket.CloseOutputAsync(attachment is not null ? WebSocketCloseStatus.NormalClosure : WebSocketCloseStatus.PolicyViolation,
                        "Remote Support viewer closed.", timeout.Token).ConfigureAwait(false);
                }
                catch (Exception exception) when (exception is WebSocketException or OperationCanceledException)
                {
                    socket.Abort();
                }
            }
        }
    }

    private async Task ReceiveAsync(WebSocket socket, RemoteSupportV3ViewerFlow flow, CancellationTokenSource closed)
    {
        var message = new byte[RemoteSupportV3Protocol.AckBytes];
        try
        {
            while (!closed.IsCancellationRequested)
            {
                var length = await RemoteSupportV3MediaWire.ReadViewerMessageAsync(socket, message, closed.Token).ConfigureAwait(false);
                if (length == 0) return;
                flow.Receive(message.AsMemory(0, length));
            }
        }
        catch (Exception exception) when (exception is IOException or WebSocketException or OperationCanceledException)
        {
            logger.LogDebug("Remote Support V3 viewer receive ended ({FailureType}).", exception.GetType().Name);
        }
        finally { await closed.CancelAsync().ConfigureAwait(false); }
    }

    private async Task<bool> IsAuthorizedAsync(RemoteSupportV3LocalView view, RemoteSupportV3Login login, CancellationToken ct) =>
        !view.Edge.Token.IsCancellationRequested && view.HasCurrentManagedTarget() &&
        await admission.IsSessionAuthorizedAsync(login, view.Edge.Client, view.Session, control: false, ct).ConfigureAwait(false) &&
        RemoteSupportV3Admission.Matches(await admission.GetPresenceAsync(view.Edge.Client, ct).ConfigureAwait(false), view.Edge.Agent);

    private async Task RenewAsync(RemoteSupportV3LocalView view, RemoteSupportV3Login login, long epoch, TimeSpan duration,
        CancellationTokenSource lease)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(Math.Clamp(duration.TotalMilliseconds / 3, 250, 2500)), clock);
        try
        {
            while (await timer.WaitForNextTickAsync(lease.Token).ConfigureAwait(false))
            {
                if (!await IsAuthorizedAsync(view, login, lease.Token).ConfigureAwait(false))
                {
                    await runtime.RevokeViewerAsync(view).ConfigureAwait(false);
                    break;
                }
                var requested = clock.GetTimestamp();
                var result = await runtime.RouteAsync(view, epoch, RemoteSupportV3RelayAction.Renew, lease.Token).ConfigureAwait(false);
                if (result is not { Disposition: RemoteSupportV3Disposition.Applied, Session.Route: { } }) break;
                SetLocalDeadline(lease, result.Session!, requested);
            }
        }
        catch (OperationCanceledException) when (lease.IsCancellationRequested) { return; }
        catch (Exception exception)
        {
            logger.LogWarning("Remote Support V3 owner renewal stopped ({FailureType}).", exception.GetType().Name);
        }
        finally { await lease.CancelAsync().ConfigureAwait(false); }
    }

    private void SetLocalDeadline(CancellationTokenSource lease, RemoteSupportV3Session result, long requested)
    {
        var lifetime = result.Route!.ExpiresAtUtc - result.UpdatedAtUtc - clock.GetElapsedTime(requested);
        lease.CancelAfter(lifetime > TimeSpan.Zero ? lifetime : TimeSpan.Zero);
    }

    private async Task StreamAsync(WebSocket socket, RemoteSupportV3LocalView view, long epoch,
        RemoteSupportV3AgentMediaConnection media, RemoteSupportV3ViewerFlow flow, bool displaysEnabled, CancellationToken ct)
    {
        using var active = CancellationTokenSource.CreateLinkedTokenSource(ct, media.Token);
        using var materializer = ActorMaterializer.Create(system, ActorMaterializerSettings.Create(system).WithInputBuffer(1, 1));
        var rendered = false;
        var notified = 0L;
        var mediaStarted = clock.GetTimestamp();
        var telemetrySent = mediaStarted;
        var renderAckMs = 0u;
        var abandonedFrames = 0u;
        var recordedAbandoned = 0u;
        var adaptiveQuality = new RemoteSupportV3AdaptiveQuality();
        byte[]? lastRenderedJpegDigest = null;
        var lastRenderedAt = 0L;
        var lastRenderedGeneration = -1L;
        var lastRenderedDisplay = 0L;
        var announcedDisplay = 0L;
        // One snapshot at a time. A visibility transition may abandon this
        // credit, but only an exact render acknowledgement commits readiness.
        var (kill, completion) = Source.UnfoldAsync<long, long>(0, async previous =>
            {
                var generation = await flow.WaitForDemandAsync(active.Token).ConfigureAwait(false);
                var sequence = checked(previous + 1);
                using var progress = CancellationTokenSource.CreateLinkedTokenSource(active.Token);
                progress.CancelAfter(rendered ? FrameProgressTimeout : FirstFrameTimeout);
                RemoteSupportV3Diagnostics.RenderCredits.Add(1, new KeyValuePair<string, object?>("stage", "issued"));
                var requested = clock.GetTimestamp();
                var qualitySelection = flow.Quality;
                var quality = qualitySelection == RemoteSupportV3Quality.Automatic
                    ? adaptiveQuality.Current : qualitySelection ?? RemoteSupportV3Quality.Automatic;
                var settings = RemoteSupportV3QualitySettings.For(quality);
                var selection = displaysEnabled ? flow.TakeDisplaySelection(generation) : null;
                var frame = await media.RequestSnapshotAsync(epoch, sequence, quality, selection, progress.Token).ConfigureAwait(false);
                if (frame.DisplayTopology is { } topology) flow.ObserveTopology(frame.DisplayGeneration, topology);
                var captureMs = (uint)clock.GetElapsedTime(requested).TotalMilliseconds;
                var jpegDigest = qualitySelection.HasValue ? SHA256.HashData(frame.Jpeg.Span) : null;
                if (jpegDigest is not null && lastRenderedJpegDigest is not null &&
                    generation == lastRenderedGeneration && frame.DisplayGeneration == lastRenderedDisplay &&
                    clock.GetElapsedTime(lastRenderedAt) < TimeSpan.FromSeconds(1.25) &&
                    jpegDigest.AsSpan().SequenceEqual(lastRenderedJpegDigest))
                {
                    RemoteSupportV3Diagnostics.DuplicateFrames.Add(1);
                    await Task.Delay(Pace(settings, frame.Jpeg.Length, TimeSpan.FromMilliseconds(500)), clock, active.Token)
                        .ConfigureAwait(false);
                    return Option<(long, long)>.Create((sequence, sequence));
                }
                var challenge = BinaryPrimitives.ReadInt64LittleEndian(RandomNumberGenerator.GetBytes(sizeof(long)));
                var acknowledgement = flow.ExpectRender(generation, epoch, sequence, challenge, frame.DisplayGeneration);
                if (acknowledgement is null)
                {
                    abandonedFrames++;
                    return Option<(long, long)>.Create((sequence, sequence));
                }

                var resumed = generation > notified;
                if (resumed)
                {
                    await socket.SendAsync(RemoteSupportV3ViewerFlow.ResumeMessage(generation).AsMemory(),
                        WebSocketMessageType.Binary, true, progress.Token).ConfigureAwait(false);
                    notified = generation;
                }
                if (frame.DisplayTopology is { } displayTopology && (resumed || frame.DisplayGeneration != announcedDisplay))
                {
                    await socket.SendAsync(RemoteSupportV3MediaWire.TopologyMessage(frame.DisplayGeneration, displayTopology).AsMemory(),
                        WebSocketMessageType.Binary, true, progress.Token).ConfigureAwait(false);
                    announcedDisplay = frame.DisplayGeneration;
                }
                if (view.ViewerInstance.HasValue && rendered && clock.GetElapsedTime(telemetrySent) >= TimeSpan.FromSeconds(1))
                {
                    await socket.SendAsync(Telemetry(renderAckMs, captureMs, abandonedFrames).AsMemory(),
                        WebSocketMessageType.Binary, true, progress.Token).ConfigureAwait(false);
                    RemoteSupportV3Diagnostics.CaptureRoundTrip.Record(captureMs);
                    RemoteSupportV3Diagnostics.RenderRoundTrip.Record(renderAckMs);
                    RemoteSupportV3Diagnostics.AbandonedFrames.Add(abandonedFrames - recordedAbandoned);
                    recordedAbandoned = abandonedFrames;
                    telemetrySent = clock.GetTimestamp();
                }
                var sending = clock.GetTimestamp();
                await socket.SendAsync(RemoteSupportV3MediaWire.Header(frame, challenge).AsMemory(), WebSocketMessageType.Binary,
                    false, progress.Token).ConfigureAwait(false);
                await socket.SendAsync(frame.Jpeg.Memory, WebSocketMessageType.Binary, true, progress.Token).ConfigureAwait(false);
                if (await acknowledgement.WaitAsync(progress.Token).ConfigureAwait(false))
                {
                    RemoteSupportV3Diagnostics.RenderCredits.Add(1, new KeyValuePair<string, object?>("stage", "rendered"));
                    renderAckMs = (uint)clock.GetElapsedTime(sending).TotalMilliseconds;
                    lastRenderedJpegDigest = jpegDigest;
                    lastRenderedAt = clock.GetTimestamp();
                    lastRenderedGeneration = generation;
                    lastRenderedDisplay = frame.DisplayGeneration;
                    if (qualitySelection == RemoteSupportV3Quality.Automatic)
                        adaptiveQuality.Observe(captureMs + renderAckMs, frame.Jpeg.Length);
                    if (!rendered)
                    {
                        var render = await runtime.RouteAsync(view, epoch, RemoteSupportV3RelayAction.FirstRender, progress.Token)
                            .ConfigureAwait(false);
                        if (render.Session?.State != RemoteSupportV3State.Viewing)
                            throw new IOException("The first render could not be committed.");
                        RemoteSupportV3Diagnostics.FirstRender.Record(clock.GetElapsedTime(mediaStarted).TotalMilliseconds);
                        rendered = true;
                    }
                }
                else abandonedFrames++;

                var pace = Pace(settings, frame.Jpeg.Length, TimeSpan.Zero);
                await Task.Delay(pace, clock, active.Token).ConfigureAwait(false);
                return Option<(long, long)>.Create((sequence, sequence));
            })
            .ViaMaterialized(KillSwitches.Single<long>(), Keep.Right)
            .ToMaterialized(Sink.Ignore<long>(), Keep.Both)
            .Run(materializer);
        try { await completion.ConfigureAwait(false); }
        finally
        {
            kill.Shutdown();
            RemoteSupportV3Diagnostics.AbandonedFrames.Add(abandonedFrames - recordedAbandoned);
        }
    }

    private static TimeSpan Pace(RemoteSupportV3QualitySettings settings, int bytes, TimeSpan minimum) =>
        TimeSpan.FromSeconds(Math.Max(minimum.TotalSeconds, Math.Max(1.0 / settings.FramesPerSecond,
            (double)bytes / settings.BytesPerSecond)));

    private static byte[] Telemetry(uint renderAckMs, uint captureMs, uint abandonedFrames)
    {
        var packet = new byte[16];
        "NRT3"u8.CopyTo(packet);
        BinaryPrimitives.WriteUInt32LittleEndian(packet.AsSpan(4), renderAckMs);
        BinaryPrimitives.WriteUInt32LittleEndian(packet.AsSpan(8), captureMs);
        BinaryPrimitives.WriteUInt32LittleEndian(packet.AsSpan(12), abandonedFrames);
        return packet;
    }
}
