using System;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Runtime.Versioning;
using System.Security.Principal;
using System.Threading;
using System.Threading.Tasks;
using NetRatel.AgentGateway.Contracts.V1;
using NetRatel.Client.Service.ComputerUse;
using NetRatel.Shared.Contracts.RemoteSupport;

namespace NetRatel.Client.Service.RemoteSupport.V3;

internal enum WindowsSupportControlState { ViewOnly, Paused, Active }

internal sealed class WindowsSupportControlIndicator
{
    private readonly object _gate = new();
    private CancellationTokenSource? _input;
    private bool _voicePrompt;

    // A remote mouse click or keystroke must never accept an invitation.
    public void VoicePrompt(bool visible)
    {
        lock (_gate)
        {
            _voicePrompt = visible;
            if (visible) Stop();
        }
    }

    private bool _active;
    private int _localPriorityReady;
    private RemoteSupportV3InputOutcome _stopReason;
    private Func<bool>? _postInput;
    private PendingInput? _pending;

    public nint Window { get; set; }
    public bool LocalPriorityReady => Volatile.Read(ref _localPriorityReady) != 0;
    public void MarkLocalPriorityReady() => Volatile.Write(ref _localPriorityReady, 1);
    public RemoteSupportV3InputOutcome StopReason { get { lock (_gate) return _stopReason; } }

    public WindowsSupportControlState State
    {
        get
        {
            lock (_gate)
                return _input is not { IsCancellationRequested: false } ? WindowsSupportControlState.ViewOnly :
                    _active ? WindowsSupportControlState.Active : WindowsSupportControlState.Paused;
        }
    }

    public void Begin(CancellationTokenSource input)
    {
        lock (_gate)
        {
            _input = input;
            _stopReason = RemoteSupportV3InputOutcome.Unspecified;
            if (_voicePrompt) Stop();
        }
    }

    public void SetActive(bool active)
    {
        lock (_gate) _active = active;
    }

    public void End()
    {
        lock (_gate)
        {
            _active = false;
            _input = null;
        }
    }

    public void Stop(RemoteSupportV3InputOutcome reason = RemoteSupportV3InputOutcome.LocalStop)
    {
        lock (_gate)
        {
            if (_input is not { IsCancellationRequested: false } input ||
                (reason == RemoteSupportV3InputOutcome.LocalPriority && !_active)) return;
            _stopReason = reason;
            _ = input.CancelAsync();
        }
    }

    public void SetDispatcher(Func<bool> postInput) => _postInput = postInput;

    // Input and the low-level hooks share the dialog thread. A local stop on
    // that thread fences queued work without waiting for the pipe or network.
    public async Task<RemoteSupportV3InputOutcome> ApplyAsync(Func<RemoteSupportV3InputOutcome> apply, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var pending = new PendingInput(apply, ct);
        if (Interlocked.CompareExchange(ref _pending, pending, null) is not null)
            throw new InvalidOperationException("Remote input is already queued at the Windows indicator.");
        if (_postInput?.Invoke() != true)
        {
            Interlocked.CompareExchange(ref _pending, null, pending);
            throw new IOException("The Windows sharing indicator is unavailable.");
        }
        using var cancellation = ct.Register(() =>
        {
            if (Interlocked.CompareExchange(ref _pending, null, pending) == pending)
                pending.Completion.TrySetCanceled(ct);
        });
        return await pending.Completion.Task.ConfigureAwait(false);
    }

    public void Dispatch()
    {
        lock (_gate) DispatchWhileAuthorized();
    }

    private void DispatchWhileAuthorized()
    {
        var pending = Interlocked.Exchange(ref _pending, null);
        if (pending is null) return;
        // CancelAsync marks the grant immediately. Its linked exchange token
        // can be updated later by a cancellation callback on another thread.
        if (_voicePrompt || pending.Token.IsCancellationRequested || State == WindowsSupportControlState.ViewOnly)
        {
            pending.Completion.TrySetCanceled(pending.Token);
            return;
        }
        try { pending.Completion.TrySetResult(pending.Apply()); }
        catch (Exception error) { pending.Completion.TrySetException(error); }
    }

    private sealed record PendingInput(Func<RemoteSupportV3InputOutcome> Apply, CancellationToken Token)
    {
        public TaskCompletionSource<RemoteSupportV3InputOutcome> Completion { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
}

[SupportedOSPlatform("windows")]
internal static class WindowsSupportControlPipe
{
    public const byte Released = 255;

    public static string Name(string viewPipe) => viewPipe + "-input";

    public static async Task RunAsync(string viewPipe, LocalViewRequest request, WindowsSupportCapture capture,
        WindowsSupportControlIndicator indicator, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            using var pipe = new NamedPipeClientStream(".", Name(viewPipe), PipeDirection.InOut, PipeOptions.Asynchronous,
                TokenImpersonationLevel.Identification);
            try
            {
                await pipe.ConnectAsync(ct).ConfigureAwait(false);
                if (!ComputerUsePipeSecurity.IsVerifiedSupportService(pipe)) return;
                await ServeAsync(pipe, request, capture, indicator, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
            catch (Exception error) when (error is IOException or OperationCanceledException or UnauthorizedAccessException or
                System.ComponentModel.Win32Exception or InvalidOperationException or TimeoutException)
            {
                // The view continues. Dispose this input pipe before a new, separately approved grant.
                Debug.WriteLine($"Remote Support input pipe ended ({error.GetType().Name}).");
            }
        }
    }

    private static async Task ServeAsync(Stream pipe, LocalViewRequest request, WindowsSupportCapture capture,
        WindowsSupportControlIndicator indicator, CancellationToken ct)
    {
        var seconds = new byte[1];
        await pipe.ReadExactlyAsync(seconds, ct).ConfigureAwait(false);
        var paste = (seconds[0] & 0x80) != 0;
        seconds[0] &= 0x7f;
        if (seconds[0] is 0 or > 30 || !indicator.LocalPriorityReady || !WindowsSupportCapture.IsDefaultInputDesktop())
        {
            var refusal = !indicator.LocalPriorityReady ? LocalViewReply.LocalPriorityUnavailable :
                seconds[0] is 0 or > 30 ? LocalViewReply.TargetUnavailable : LocalViewReply.DesktopUnavailable;
            await pipe.WriteAsync(new[] { (byte)refusal }, ct).ConfigureAwait(false);
            return;
        }

        using var consent = CancellationTokenSource.CreateLinkedTokenSource(ct);
        using var input = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var packet = new byte[RemoteSupportV3ControlProtocol.EventBytes];
        // EOF cancels a consent prompt if the browser closes before local approval.
        var read = pipe.ReadExactlyAsync(packet, input.Token).AsTask();
        var prompt = request.IsManagedDesktop
            ? Task.FromResult(LocalViewReply.ManagedAllowed)
            : WindowsSupportUi.AskAsync(request with { ConsentTimeoutSeconds = seconds[0] },
                Stopwatch.GetTimestamp(), consent.Token, control: true, paste: paste);
        try
        {
            if (await Task.WhenAny(prompt, read).ConfigureAwait(false) != prompt)
                return;
            var answer = await prompt.ConfigureAwait(false);
            if (answer is not (LocalViewReply.Allowed or LocalViewReply.ManagedAllowed))
            {
                await pipe.WriteAsync(new[] { (byte)answer }, ct).ConfigureAwait(false);
                return;
            }
            input.CancelAfter(RemoteSupportV3ControlProtocol.LeaseLifetime);
            indicator.Begin(input);
            await pipe.WriteAsync(new[] { (byte)answer }, ct).ConfigureAwait(false);
            using var native = new WindowsSupportInput(capture);
            var sequence = new RemoteSupportV3InputSequence();
            var reply = new byte[1];
            var outcome = RemoteSupportV3InputOutcome.Unspecified;
            var releaseRequested = false;
            try
            {
                while (true)
                {
                    // The helper releases its own held input on silence, including when the browser or service disappears.
                    await read.WaitAsync(sequence.ReadTimeout, input.Token).ConfigureAwait(false);
                    if (packet.AsSpan().IndexOfAnyExcept((byte)0) < 0)
                    {
                        releaseRequested = true;
                        break;
                    }
                    if (!RemoteSupportV3ControlProtocol.TryRead(packet, out var current) || !sequence.TryAdvance(current))
                    {
                        outcome = RemoteSupportV3InputOutcome.TargetChanged;
                        break;
                    }

                    using var exchange = CancellationTokenSource.CreateLinkedTokenSource(input.Token);
                    exchange.CancelAfter(RemoteSupportV3ControlProtocol.InputTimeout);
                    if (current.Kind == RemoteSupportV3InputKind.Paste)
                    {
                        if (!paste || indicator.State != WindowsSupportControlState.Active)
                            throw new IOException("Clipboard is not approved.");
                        var body = new byte[sizeof(long) + current.X];
                        try
                        {
                            await pipe.ReadExactlyAsync(body, exchange.Token).ConfigureAwait(false);
                            outcome = await native.PasteAsync(current, body, indicator, exchange.Token).ConfigureAwait(false);
                        }
                        finally { Array.Clear(body); }
                    }
                    else
                        outcome = await indicator.ApplyAsync(() =>
                    {
                        var result = native.Apply(current);
                        if (result == RemoteSupportV3InputOutcome.Lifecycle)
                        {
                            if (current.Kind == RemoteSupportV3InputKind.Activate) indicator.SetActive(true);
                            if (current.Kind == RemoteSupportV3InputKind.Pause) indicator.SetActive(false);
                        }
                        return result;
                    }, exchange.Token).ConfigureAwait(false);
                    if (outcome is not (RemoteSupportV3InputOutcome.Injected or RemoteSupportV3InputOutcome.NoOp or RemoteSupportV3InputOutcome.Lifecycle
                        or RemoteSupportV3InputOutcome.ClipboardRefused or RemoteSupportV3InputOutcome.ClipboardWritten
                        or RemoteSupportV3InputOutcome.ChordSent or RemoteSupportV3InputOutcome.ChordUncertain))
                        break;
                    reply[0] = (byte)outcome;
                    await pipe.WriteAsync(reply, exchange.Token).ConfigureAwait(false);
                    read = pipe.ReadExactlyAsync(packet, input.Token).AsTask();
                }
            }
            catch (OperationCanceledException) when (input.IsCancellationRequested && !ct.IsCancellationRequested)
            {
                outcome = indicator.StopReason;
                if (outcome == RemoteSupportV3InputOutcome.Unspecified) outcome = RemoteSupportV3InputOutcome.Expired;
            }
            if (!native.TryReleaseHeld() && outcome is not (RemoteSupportV3InputOutcome.DesktopUnavailable or
                RemoteSupportV3InputOutcome.LocalPriority or RemoteSupportV3InputOutcome.LocalStop))
                outcome = RemoteSupportV3InputOutcome.HeldReleaseFailed;
            using var response = CancellationTokenSource.CreateLinkedTokenSource(ct);
            response.CancelAfter(RemoteSupportV3ControlProtocol.InputTimeout);
            reply[0] = releaseRequested && outcome != RemoteSupportV3InputOutcome.HeldReleaseFailed ? Released : (byte)outcome;
            await pipe.WriteAsync(reply, response.Token).ConfigureAwait(false);
        }
        finally
        {
            indicator.End();
            await consent.CancelAsync().ConfigureAwait(false);
            await input.CancelAsync().ConfigureAwait(false);
            try
            {
                await Task.WhenAll(prompt, read).ConfigureAwait(false);
            }
            catch (Exception error) when (error is IOException or OperationCanceledException or System.ComponentModel.Win32Exception)
            {
                Debug.WriteLine($"Remote Support input shutdown ({error.GetType().Name}).");
            }
            finally { Array.Clear(packet); }
        }
    }
}
