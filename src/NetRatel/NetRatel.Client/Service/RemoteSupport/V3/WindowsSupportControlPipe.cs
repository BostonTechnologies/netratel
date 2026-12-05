using System;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Runtime.Versioning;
using System.Security.Principal;
using System.Threading;
using System.Threading.Tasks;
using NetRatel.Client.Service.ComputerUse;
using NetRatel.Shared.Contracts.RemoteSupport;

namespace NetRatel.Client.Service.RemoteSupport.V3;

internal enum WindowsSupportControlState { ViewOnly, Paused, Active }

internal sealed class WindowsSupportControlIndicator
{
    private readonly object _gate = new();
    private CancellationTokenSource? _input;
    private bool _active;
    private int _localPriorityReady;

    public bool LocalPriorityReady => Volatile.Read(ref _localPriorityReady) != 0;
    public void MarkLocalPriorityReady() => Volatile.Write(ref _localPriorityReady, 1);

    public bool IsActive => State == WindowsSupportControlState.Active;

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
        lock (_gate) _input = input;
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

    public void Stop()
    {
        lock (_gate)
        {
            if (_input is { } input) _ = input.CancelAsync();
        }
    }
}

[SupportedOSPlatform("windows")]
internal static class WindowsSupportControlPipe
{
    public const byte Applied = 1;
    public const byte Released = 2;
    public const byte Refused = 3;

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
        if (seconds[0] is 0 or > 30 || !indicator.LocalPriorityReady || !WindowsSupportCapture.IsDefaultInputDesktop())
        {
            await pipe.WriteAsync(new[] { (byte)LocalViewReply.TargetUnavailable }, ct).ConfigureAwait(false);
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
                Stopwatch.GetTimestamp(), consent.Token, control: true);
        try
        {
            if (await Task.WhenAny(prompt, read).ConfigureAwait(false) != prompt)
                return;
            var answer = await prompt.ConfigureAwait(false);
            await pipe.WriteAsync(new[] { (byte)answer }, ct).ConfigureAwait(false);
            if (answer is not (LocalViewReply.Allowed or LocalViewReply.ManagedAllowed)) return;

            input.CancelAfter(RemoteSupportV3ControlProtocol.LeaseLifetime);
            indicator.Begin(input);
            var released = false;
            using (var native = new WindowsSupportInput(capture))
            {
                var sequence = new RemoteSupportV3InputSequence();
                while (!input.IsCancellationRequested)
                {
                    // The helper releases its own held input on silence, including when the browser or service disappears.
                    await read.WaitAsync(sequence.ReadTimeout, input.Token).ConfigureAwait(false);
                    if (packet.AsSpan().IndexOfAnyExcept((byte)0) < 0)
                    {
                        released = true;
                        break;
                    }
                    if (!RemoteSupportV3ControlProtocol.TryRead(packet, out var current) ||
                        !sequence.TryAdvance(current) ||
                        (current.Kind != RemoteSupportV3InputKind.Pause && current.DisplayGeneration != 1))
                        throw new IOException("Remote input does not match this display.");

                    using var exchange = CancellationTokenSource.CreateLinkedTokenSource(input.Token);
                    exchange.CancelAfter(RemoteSupportV3ControlProtocol.InputTimeout);
                    input.Token.ThrowIfCancellationRequested();
                    try { native.Apply(current); }
                    catch (Exception error) when (error is IOException or System.ComponentModel.Win32Exception)
                    {
                        await pipe.WriteAsync(new[] { Refused }, exchange.Token).ConfigureAwait(false);
                        return;
                    }
                    if (current.Kind == RemoteSupportV3InputKind.Activate) indicator.SetActive(true);
                    if (current.Kind == RemoteSupportV3InputKind.Pause) indicator.SetActive(false);
                    await pipe.WriteAsync(new[] { Applied }, exchange.Token).ConfigureAwait(false);
                    read = pipe.ReadExactlyAsync(packet, input.Token).AsTask();
                }
            }
            if (released)
            {
                using var reply = CancellationTokenSource.CreateLinkedTokenSource(input.Token);
                reply.CancelAfter(RemoteSupportV3ControlProtocol.InputTimeout);
                await pipe.WriteAsync(new[] { Released }, reply.Token).ConfigureAwait(false);
            }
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
