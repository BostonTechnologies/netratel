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
    public async Task RunAsync(WebSocket socket, RemoteSupportV3LocalView view, RemoteSupportV3Login login, CancellationToken stopping)
    {
        using var closed = CancellationTokenSource.CreateLinkedTokenSource(stopping, view.Token);
        var attached = false;
        Task? firstAck = null;
        try
        {
            using (var hello = CancellationTokenSource.CreateLinkedTokenSource(closed.Token))
            {
                hello.CancelAfter(TimeSpan.FromSeconds(5));
                var bytes = new byte[RemoteSupportV3Protocol.GrantBytes];
                await RemoteSupportV3MediaWire.ReadExactlyOneBinaryMessageAsync(socket, bytes, hello.Token).ConfigureAwait(false);
                attached = view.AttachViewer(login.Operator, bytes);
                if (!attached) return;
            }

            if (!view.RequestConsent()) return;

            // A browser can leave during the consent prompt. Keep exactly one
            // receive outstanding, and reject an acknowledgement before a frame.
            var ack = new byte[RemoteSupportV3Protocol.AckBytes];
            firstAck = RemoteSupportV3MediaWire.ReadExactlyOneBinaryMessageAsync(socket, ack, closed.Token);
            var ready = await WaitForClientAsync(view.Ready, firstAck, closed.Token).ConfigureAwait(false);
            if (!await IsAuthorizedAsync(view, login, closed.Token).ConfigureAwait(false)) return;
            var requested = clock.GetTimestamp();
            var acquired = await runtime.AcquireAsync(view, ready, closed.Token).ConfigureAwait(false);
            if (acquired?.Route is not { } route) return;

            using var lease = CancellationTokenSource.CreateLinkedTokenSource(closed.Token);
            SetLocalDeadline(lease, acquired, requested);
            var renewed = RenewAsync(view, login, route.Epoch, route.ExpiresAtUtc - acquired.UpdatedAtUtc, lease);
            try
            {
                var media = await WaitForClientAsync(view.Media, firstAck, lease.Token).ConfigureAwait(false);
                await StreamAsync(socket, view, route.Epoch, media, ack, firstAck, lease.Token).ConfigureAwait(false);
            }
            finally
            {
                await lease.CancelAsync().ConfigureAwait(false);
                await renewed.ConfigureAwait(false);
            }
        }
        catch (Exception exception) when (exception is IOException or WebSocketException or OperationCanceledException or Grpc.Core.RpcException)
        {
            logger.LogDebug("Remote Support V3 relay ended ({FailureType}).", exception.GetType().Name);
        }
        finally
        {
            if (attached) await runtime.DisconnectAsync(view).ConfigureAwait(false);
            await closed.CancelAsync().ConfigureAwait(false);
            if (firstAck is not null)
            {
                try { await firstAck.ConfigureAwait(false); }
                catch (Exception exception) when (exception is IOException or WebSocketException or OperationCanceledException)
                {
                    logger.LogDebug("Remote Support V3 viewer receive completed with {FailureType}.", exception.GetType().Name);
                }
            }
            if (socket.State is WebSocketState.Open or WebSocketState.CloseReceived)
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(1));
                try
                {
                    await socket.CloseOutputAsync(attached ? WebSocketCloseStatus.NormalClosure : WebSocketCloseStatus.PolicyViolation,
                        "Remote Support viewer closed.", timeout.Token).ConfigureAwait(false);
                }
                catch (Exception exception) when (exception is WebSocketException or OperationCanceledException)
                {
                    socket.Abort();
                }
            }
        }
    }

    private static async Task<T> WaitForClientAsync<T>(Task<T> ready, Task firstAck, CancellationToken ct)
    {
        if (await Task.WhenAny(ready, firstAck).WaitAsync(ct).ConfigureAwait(false) == firstAck)
        {
            await firstAck.ConfigureAwait(false);
            throw new IOException("The viewer sent an acknowledgement before receiving a snapshot.");
        }
        return await ready.ConfigureAwait(false);
    }

    private async Task<bool> IsAuthorizedAsync(RemoteSupportV3LocalView view, RemoteSupportV3Login login, CancellationToken ct) =>
        admission.Allows(view.Edge.Client.TenantId) && !view.Edge.Token.IsCancellationRequested &&
        await admission.GetAuthorizedOrganizationAsync(login, view.Edge.Client, ct).ConfigureAwait(false) is not null &&
        RemoteSupportV3Admission.Matches(await admission.GetPresenceAsync(view.Edge.Client, ct).ConfigureAwait(false), view.Edge.Agent);

    private async Task RenewAsync(RemoteSupportV3LocalView view, RemoteSupportV3Login login, long epoch, TimeSpan duration,
        CancellationTokenSource lease)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(Math.Clamp(duration.TotalMilliseconds / 3, 250, 2500)), clock);
        try
        {
            while (await timer.WaitForNextTickAsync(lease.Token).ConfigureAwait(false))
            {
                if (!await IsAuthorizedAsync(view, login, lease.Token).ConfigureAwait(false)) break;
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
        RemoteSupportV3AgentMediaConnection media, byte[] ack, Task firstAck, CancellationToken ct)
    {
        using var active = CancellationTokenSource.CreateLinkedTokenSource(ct, media.Token);
        using var materializer = ActorMaterializer.Create(system, ActorMaterializerSettings.Create(system).WithInputBuffer(1, 1));
        // Pull a snapshot, forward it and await its render acknowledgement in
        // one stage. Downstream demand cannot create a second in-flight frame.
        var (kill, completion) = Source.UnfoldAsync<long, long>(0, async previous =>
            {
                var sequence = checked(previous + 1);
                using var progress = CancellationTokenSource.CreateLinkedTokenSource(active.Token);
                progress.CancelAfter(TimeSpan.FromSeconds(8));
                var frame = await media.RequestSnapshotAsync(epoch, sequence, progress.Token).ConfigureAwait(false);
                progress.Token.ThrowIfCancellationRequested();
                if (sequence == 1 && firstAck.IsCompleted) throw new IOException("The viewer left before the first frame.");
                var challenge = BinaryPrimitives.ReadInt64LittleEndian(RandomNumberGenerator.GetBytes(sizeof(long)));
                await socket.SendAsync(RemoteSupportV3MediaWire.Header(frame, challenge).AsMemory(), WebSocketMessageType.Binary,
                    false, progress.Token).ConfigureAwait(false);
                await socket.SendAsync(frame.Jpeg.Memory, WebSocketMessageType.Binary, true, progress.Token).ConfigureAwait(false);
                if (sequence == 1)
                    await firstAck.WaitAsync(progress.Token).ConfigureAwait(false);
                else
                    await RemoteSupportV3MediaWire.ReadExactlyOneBinaryMessageAsync(socket, ack, progress.Token).ConfigureAwait(false);
                if (!RemoteSupportV3MediaWire.IsRenderAck(ack, epoch, sequence, challenge))
                    throw new IOException("The viewer did not acknowledge the current frame.");

                if (sequence == 1)
                {
                    var render = await runtime.RouteAsync(view, epoch, RemoteSupportV3RelayAction.FirstRender, progress.Token)
                        .ConfigureAwait(false);
                    if (render.Session?.State != RemoteSupportV3State.Viewing)
                        throw new IOException("The first render could not be committed.");
                }

                var pace = TimeSpan.FromSeconds(Math.Max(0.2, frame.Jpeg.Length / 1_000_000d));
                await Task.Delay(pace, clock, active.Token).ConfigureAwait(false);
                return Option<(long, long)>.Create((sequence, sequence));
            })
            .ViaMaterialized(KillSwitches.Single<long>(), Keep.Right)
            .ToMaterialized(Sink.Ignore<long>(), Keep.Both)
            .Run(materializer);
        try { await completion.ConfigureAwait(false); }
        finally { kill.Shutdown(); }
    }
}
