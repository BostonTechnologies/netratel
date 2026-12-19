using System.Net.WebSockets;
using System.Security.Cryptography;
using Akka.Actor;
using Akka.Streams;
using Akka.Streams.Dsl;
using Akka.Util;
using Google.Protobuf;
using Grpc.Core;
using Microsoft.AspNetCore.WebUtilities;
using NetRatel.AgentGateway.Contracts.V1;
using NetRatel.Application.RemoteSupport;
using NetRatel.Infrastructure.Identity.Authorization;
using NetRatel.Shared.Contracts.RemoteSupport;

namespace NetRatel.API.Services.RemoteSupport;

internal sealed partial class RemoteSupportV3LocalView
{
    private AttachGrant? _voiceGrant;
    private VoiceAttempt? _voice;

    private bool CanInvite => Edge.Voice && !Token.IsCancellationRequested && Session.ManagedDesktopEnrollmentId is null &&
        _voice is null && _attachment is { RouteEpoch: > 0 } current && current.RouteEpoch == RouteEpoch &&
        !current.MediaToken.IsCancellationRequested && current.Flow.HasFreshRender;

    public RemoteSupportV3ViewerTicket? VoiceTicket(RemoteSupportV3Operator actor, Guid instance)
    {
        lock (_gate)
        {
            if (!CanInvite || actor != Session.Operator || instance != ViewerInstance) return null;
            ClearGrant(ref _voiceGrant);
            _voiceGrant = AttachGrant.Create(_clock, RouteEpoch);
            return new(WebEncoders.Base64UrlEncode(_voiceGrant.Bytes));
        }
    }

    public VoiceAttempt? Invite(RemoteSupportV3Operator actor, byte[] ticket)
    {
        lock (_gate)
        {
            if (!CanInvite || actor != Session.Operator || _voiceGrant?.Matches(ticket, _clock, RouteEpoch) != true)
                return null;
            ClearGrant(ref _voiceGrant);
            _voice = new(this, _attachment!, _clock.GetUtcNow());
            return _voice;
        }
    }

    public VoiceAttempt? AttachVoice(RemoteSupportV3VoiceOffer offer, RemoteSupportV3Agent agent, VoicePeer peer)
    {
        lock (_gate)
        {
            if (_voice is not { } call || call.Attachment != _attachment || call.Token.IsCancellationRequested ||
                offer.RouteEpoch != RouteEpoch || agent != Session.Agent || !call.Matches(offer, _clock.GetUtcNow()) ||
                !call.Peer.TrySetResult(peer)) return null;
            return call;
        }
    }

    public void EndVoice(VoiceAttempt attempt)
    {
        lock (_gate)
            if (_voice == attempt) _voice = null;
    }
}

internal sealed class VoiceAttempt : IDisposable
{
    private readonly CancellationTokenSource _stop;
    private readonly byte[] _grant = RandomNumberGenerator.GetBytes(RemoteSupportV3Protocol.GrantBytes);
    internal Guid Generation { get; } = Guid.NewGuid();
    internal RemoteSupportV3ViewerAttachment Attachment { get; }
    internal RemoteSupportV3VoiceOffer Offer { get; }
    internal CancellationToken Token { get; }
    internal TaskCompletionSource<VoicePeer> Peer { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal TaskCompletionSource Done { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    internal VoiceAttempt(RemoteSupportV3LocalView view, RemoteSupportV3ViewerAttachment attachment, DateTimeOffset now)
    {
        Attachment = attachment;
        _stop = CancellationTokenSource.CreateLinkedTokenSource(attachment.MediaToken);
        Token = _stop.Token;
        Offer = new()
        {
            SessionId = view.Session.Key.RemoteSupportSessionId.ToString("D"), RouteEpoch = attachment.RouteEpoch,
            Generation = Generation.ToString("D"), Grant = ByteString.CopyFrom(_grant), Version = (uint)VoiceFormat.Mono.Version,
            SampleRate = VoiceFormat.Mono.Rate, Channels = VoiceFormat.Mono.Channels,
            SampleBits = VoiceFormat.Mono.Bits, FrameMs = VoiceFormat.Mono.Milliseconds,
            ExpiresUnixMs = now.AddSeconds(30).ToUnixTimeMilliseconds()
        };
    }

    internal bool Matches(RemoteSupportV3VoiceOffer offer, DateTimeOffset now) =>
        VoiceFormat.Negotiate(new((int)offer.Version, offer.SampleRate, offer.Channels, offer.SampleBits, offer.FrameMs)) &&
        offer.SessionId == Offer.SessionId && offer.Generation == Offer.Generation &&
        offer.RouteEpoch == Offer.RouteEpoch && offer.ExpiresUnixMs == Offer.ExpiresUnixMs &&
        now.ToUnixTimeMilliseconds() < Offer.ExpiresUnixMs && CryptographicOperations.FixedTimeEquals(_grant, offer.Grant.Span);

    public void Dispose()
    {
        CryptographicOperations.ZeroMemory(_grant);
        Done.TrySetResult();
        _stop.Dispose();
    }
}

internal sealed class VoicePeer(IAsyncStreamReader<RemoteSupportV3VoicePacket> input,
    IServerStreamWriter<RemoteSupportV3VoicePacket> output, CancellationToken disconnected) : IVoiceSource, IVoiceSink
{
    public CancellationToken Disconnected => disconnected;
    public async ValueTask<byte[]?> ReadAsync(CancellationToken ct) =>
        await input.MoveNext(ct) && input.Current.Hello is null ? input.Current.Data.ToByteArray() : null;
    public Task WriteAsync(ReadOnlyMemory<byte> packet, CancellationToken ct) =>
        output.WriteAsync(new() { Data = ByteString.CopyFrom(packet.Span) }, ct);
}

internal sealed class BrowserVoicePeer(WebSocket socket) : IVoiceSource, IVoiceSink
{
    public async ValueTask<byte[]?> ReadAsync(CancellationToken ct)
    {
        var packet = new byte[VoiceFrames.Size];
        var length = await RemoteSupportV3MediaWire.ReadViewerMessageAsync(socket, packet, ct);
        return length switch { 0 => null, VoiceFrames.Size => packet, _ => packet[..length] };
    }

    public Task WriteAsync(ReadOnlyMemory<byte> packet, CancellationToken ct) =>
        socket.SendAsync(packet, WebSocketMessageType.Binary, true, ct).AsTask();
}

internal sealed partial class RemoteSupportV3Runtime
{
    internal async Task<bool> SignalAsync(RemoteSupportV3LocalView view, VoiceAttempt call, VoiceSignal? signal, CancellationToken ct)
    {
        var session = view.Session;
        var change = new RemoteSupportVoiceChange(session.Key, Guid.NewGuid(), _ownerId, call.Offer.RouteEpoch,
            session.Operator, view.Edge.Agent, session.Target, call.Generation, signal);
        return (await authority.ChangeAsync(change, ct)).Disposition == RemoteSupportV3Disposition.Applied;
    }
}

internal sealed class RemoteSupportVoiceRelay(ActorSystem system, RemoteSupportV3Runtime runtime,
    RemoteSupportV3Admission admission, TimeProvider clock, ILogger<RemoteSupportVoiceRelay> log)
{
    internal static async Task<bool> AuthorizedAsync(RemoteSupportV3Admission admission, RemoteSupportV3Login login,
        RemoteSupportV3LocalView view, CancellationToken ct) =>
        view.Session.ManagedDesktopEnrollmentId is null && view.Session.Operator == login.Operator &&
        await admission.ExtensionAsync(login, view.Edge, RemoteSupportV3AccessMode.Attended, NetRatelPermissions.RemoteSupportVoice, ct) &&
        await admission.IsSessionAuthorizedAsync(login, view.Edge.Client, view.Session, false, ct) &&
        RemoteSupportV3Admission.Matches(await admission.GetPresenceAsync(view.Edge.Client, ct), view.Edge.Agent);

    public async Task RunAsync(WebSocket socket, RemoteSupportV3LocalView view, RemoteSupportV3Login login, CancellationToken ct)
    {
        using var ticketTimeout = CancellationTokenSource.CreateLinkedTokenSource(ct, view.Token);
        ticketTimeout.CancelAfter(TimeSpan.FromSeconds(5));
        var ticket = new byte[RemoteSupportV3Protocol.GrantBytes];
        VoiceAttempt? call;
        try
        {
            await RemoteSupportV3MediaWire.ReadExactlyOneBinaryMessageAsync(socket, ticket, ticketTimeout.Token);
            call = view.Invite(login.Operator, ticket);
        }
        catch (Exception e) when (e is OperationCanceledException or IOException or WebSocketException) { return; }
        finally { CryptographicOperations.ZeroMemory(ticket); }
        if (call is null) return;
        using var active = CancellationTokenSource.CreateLinkedTokenSource(call.Token, ct);
        var token = active.Token;
        var browser = new BrowserVoicePeer(socket);
        var reason = "voice_ended";
        var tasks = new List<Task>();
        async Task<bool> Signal(VoiceSignal? signal, CancellationToken cancellation)
        {
            if (!await AuthorizedAsync(admission, login, view, cancellation) ||
                !await runtime.SignalAsync(view, call, signal, cancellation)) return false;
            if (signal != VoiceSignal.Check)
                log.LogInformation("Attended voice session {SessionId} generation {Generation} state {State}.",
                    view.Session.Key.RemoteSupportSessionId, call.Generation, signal?.ToString() ?? "Invited");
            return true;
        }
        async Task Monitor()
        {
            using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1), clock);
            try
            {
                while (await timer.WaitForNextTickAsync(token))
                {
                    using var check = CancellationTokenSource.CreateLinkedTokenSource(token);
                    check.CancelAfter(TimeSpan.FromSeconds(1));
                    if (!await Signal(VoiceSignal.Check, check.Token)) break;
                }
            }
            finally { await active.CancelAsync(); }
        }

        try
        {
            active.CancelAfter(TimeSpan.FromSeconds(30));
            if (!await Signal(null, token) || !view.Edge.TrySendInputSignal(new() { VoiceOffer = call.Offer })) return;
            tasks.Add(Monitor());
            var browserReady = browser.ReadAsync(token).AsTask();
            tasks.Add(browserReady);
            if (await Task.WhenAny(call.Peer.Task, browserReady).WaitAsync(token) == browserReady) return;
            var agent = await call.Peer.Task;
            using var lost = agent.Disconnected.Register(() => active.Cancel());
            var consent = agent.ReadAsync(token).AsTask();
            tasks.Add(consent);
            if (await Task.WhenAny(consent, browserReady).WaitAsync(token) == browserReady) return;
            if (await consent is not [2])
            {
                reason = "voice_declined";
                await browser.WriteAsync(new byte[] { 3 }, token);
                await Signal(VoiceSignal.Decline, token);
                return;
            }
            if (!await Signal(VoiceSignal.Accept, token)) return;
            active.CancelAfter(TimeSpan.FromSeconds(30));
            await browser.WriteAsync(new byte[] { 2 }, token);
            if (await browserReady is not [4] || !await Signal(VoiceSignal.Check, token)) return;
            await agent.WriteAsync(new byte[] { 4 }, token);
            if (await agent.ReadAsync(token) is not [5] || !await Signal(VoiceSignal.Ready, token)) return;
            await browser.WriteAsync(new byte[] { 5 }, token);
            active.CancelAfter(Timeout.InfiniteTimeSpan);
            using var materializer = ActorMaterializer.Create(system, ActorMaterializerSettings.Create(system).WithInputBuffer(1, 1));
            void AuditMute(string side, bool muted) => log.LogInformation(
                "Attended voice session {SessionId} generation {Generation} participant {Participant} muted {Muted}.",
                view.Session.Key.RemoteSupportSessionId, call.Generation, side, muted);
            var outbound = PumpAsync(browser, agent, materializer, clock, token, muted => AuditMute("operator", muted));
            var inbound = PumpAsync(agent, browser, materializer, clock, token, muted => AuditMute("participant", muted));
            tasks.Add(outbound);
            tasks.Add(inbound);
            await await Task.WhenAny(outbound, inbound);
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            reason = token.IsCancellationRequested ? "voice_closed" : "voice_fault";
        }
        finally
        {
            _ = view.Edge.TrySendInputSignal(new() { StopVoice = call.Offer.Generation });
            await active.CancelAsync();
            try { await Task.WhenAll(tasks); }
            catch (Exception e) when (e is not OutOfMemoryException) { log.LogDebug("Voice pumps closed ({Type}).", e.GetType().Name); }
            call.Dispose();
            view.EndVoice(call);
            using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            try
            {
                await runtime.SignalAsync(view, call, VoiceSignal.Stop, cleanup.Token);
                if (socket.State is WebSocketState.Open or WebSocketState.CloseReceived)
                    await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, reason, cleanup.Token);
            }
            catch (Exception e) when (e is not OutOfMemoryException) { socket.Abort(); }
            log.LogInformation("Attended voice session {SessionId} generation {Generation} ended {Reason}.",
                view.Session.Key.RemoteSupportSessionId, call.Generation, reason);
        }
    }

    internal static async Task PumpAsync(IVoiceSource source, IVoiceSink sink, IMaterializer materializer,
        TimeProvider clock, CancellationToken ct, Action<bool>? muteChanged = null)
    {
        var frames = new VoiceFrames(clock);
        var muted = false;
        var (kill, completed) = Source.UnfoldAsync<int, byte[]>(0, async _ =>
            {
                while (true)
                {
                    using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    deadline.CancelAfter(TimeSpan.FromSeconds(3));
                    var packet = await source.ReadAsync(deadline.Token);
                    if (packet is null) return Option<(int, byte[])>.None;
                    if (!frames.Admit(packet)) continue;
                    if (muted != (packet[0] == 1))
                    {
                        muted = packet[0] == 1;
                        muteChanged?.Invoke(muted);
                    }
                    return (0, packet);
                }
            })
            .ViaMaterialized(KillSwitches.Single<byte[]>(), Keep.Right)
            .Buffer(VoiceFrames.QueueDepth, OverflowStrategy.DropHead)
            .SelectAsync(1, async packet =>
            {
                ct.ThrowIfCancellationRequested();
                if (VoiceFrames.Fresh(packet, clock.GetUtcNow()))
                {
                    using var write = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    write.CancelAfter(TimeSpan.FromMilliseconds(500));
                    await sink.WriteAsync(packet, write.Token);
                }
                return 0;
            }).ToMaterialized(Sink.Ignore<int>(), Keep.Both).Run(materializer);
        using var cancel = ct.Register(() => kill.Shutdown());
        await completed;
    }
}
