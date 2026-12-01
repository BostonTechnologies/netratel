using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Principal;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using NetRatel.Client.Service.ComputerUse;
using NetRatel.Shared.Contracts.RemoteSupport;

namespace NetRatel.Client.Service.RemoteSupport.V3;

internal sealed record LocalViewRequest(int SessionId, string TargetLabel, string Operator, string Organization,
    string Reason, int ConsentTimeoutSeconds, int LifetimeSeconds);

internal enum LocalViewReply : byte
{
    Allowed = 1,
    Denied,
    TargetUnavailable
}

internal static class WindowsSupportViewPipe
{
    public const int FrameHeaderBytes = 20;
    public const byte Capture = 1;
    public const string NamePrefix = "NetRatelSupportV3-";
    public const int LocalStopExitCode = 42;
    public const int TargetUnavailableExitCode = 43;

    public static async Task WriteRequestAsync(Stream stream, LocalViewRequest request, CancellationToken ct)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(request);
        if (bytes.Length > RemoteSupportV3Protocol.MaximumControlBytes) throw new IOException("Consent request is too large.");
        var size = new byte[sizeof(int)];
        BinaryPrimitives.WriteInt32LittleEndian(size, bytes.Length);
        await stream.WriteAsync(size, ct).ConfigureAwait(false);
        await stream.WriteAsync(bytes, ct).ConfigureAwait(false);
    }

    public static async Task<LocalViewRequest> ReadRequestAsync(Stream stream, CancellationToken ct)
    {
        var size = new byte[sizeof(int)];
        await stream.ReadExactlyAsync(size, ct).ConfigureAwait(false);
        var length = BinaryPrimitives.ReadInt32LittleEndian(size);
        if (length is <= 0 or > RemoteSupportV3Protocol.MaximumControlBytes) throw new IOException("Invalid consent request length.");
        var data = new byte[length];
        await stream.ReadExactlyAsync(data, ct).ConfigureAwait(false);
        return JsonSerializer.Deserialize<LocalViewRequest>(data) ?? throw new IOException("Invalid consent request.");
    }
}

[SupportedOSPlatform("windows")]
internal static class WindowsSupportViewHelper
{
    public static async Task<int> RunAsync(string name, CancellationToken cancellationToken)
    {
        using var current = Process.GetCurrentProcess();
        if (current.SessionId <= 0 || !name.StartsWith(WindowsSupportViewPipe.NamePrefix, StringComparison.Ordinal) ||
            !Guid.TryParseExact(name.AsSpan(WindowsSupportViewPipe.NamePrefix.Length), "N", out _))
            return WindowsSupportViewPipe.TargetUnavailableExitCode;

        WindowsSupportCapture.EnterPhysicalPixelCoordinates();
        using var session = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        session.CancelAfter(TimeSpan.FromSeconds(10));
        using var pipe = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous,
            TokenImpersonationLevel.Identification);
        var stoppedLocally = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            await pipe.ConnectAsync(session.Token).ConfigureAwait(false);
            if (!ComputerUsePipeSecurity.IsVerifiedSupportService(pipe))
                return WindowsSupportViewPipe.TargetUnavailableExitCode;

            var request = await WindowsSupportViewPipe.ReadRequestAsync(pipe, session.Token).ConfigureAwait(false);
            if (!IsValid(request, current.SessionId) || !WindowsSupportCapture.IsDefaultInputDesktop())
                return await RejectAsync(pipe, LocalViewReply.TargetUnavailable, session.Token).ConfigureAwait(false);
            session.CancelAfter(TimeSpan.FromSeconds(request.ConsentTimeoutSeconds));
            var started = Stopwatch.GetTimestamp();
            var expires = DateTimeOffset.Now.AddSeconds(request.LifetimeSeconds);
            var prompt =
                $"{request.Operator} from {request.Organization} requests to view the primary display in {request.TargetLabel} (Windows session {request.SessionId}).\n\n" +
                $"Reason: {request.Reason}\n\nView only. This request expires in {request.ConsentTimeoutSeconds} seconds. The session ends by {expires:g}.\n\n" +
                "Choose Yes to allow viewing or No to deny.";
            var consent = Task.Run(() => MessageBox(IntPtr.Zero, prompt, "NetRatel Remote Support", Topmost | 0x124));
            if (await consent.WaitAsync(session.Token).ConfigureAwait(false) != 6)
                return await RejectAsync(pipe, LocalViewReply.Denied, session.Token).ConfigureAwait(false);

            var remaining = TimeSpan.FromSeconds(request.LifetimeSeconds) - Stopwatch.GetElapsedTime(started);
            if (remaining <= TimeSpan.Zero || !WindowsSupportCapture.IsDefaultInputDesktop())
                return await RejectAsync(pipe, LocalViewReply.TargetUnavailable, session.Token).ConfigureAwait(false);

            session.CancelAfter(remaining);
            var indicator = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var stopped = Task.Run(() =>
            {
                if (ShowStop(request, expires, indicator))
                {
                    stoppedLocally.TrySetResult();
                    session.Cancel();
                }
            });
            if (await Task.WhenAny(indicator.Task, stopped).WaitAsync(session.Token).ConfigureAwait(false) != indicator.Task)
                return stoppedLocally.Task.IsCompleted
                    ? WindowsSupportViewPipe.LocalStopExitCode
                    : await RejectAsync(pipe, LocalViewReply.TargetUnavailable, session.Token).ConfigureAwait(false);

            var capture = new WindowsSupportCapture();
            await pipe.WriteAsync(new[] { (byte)LocalViewReply.Allowed }, session.Token).ConfigureAwait(false);
            var streaming = RespondToCreditsAsync(pipe, capture, session.Token);
            if (await Task.WhenAny(streaming, stopped).ConfigureAwait(false) == stopped)
            {
                session.Cancel();
                var exitCode = stoppedLocally.Task.IsCompleted
                    ? WindowsSupportViewPipe.LocalStopExitCode : WindowsSupportViewPipe.TargetUnavailableExitCode;
                try { await streaming.ConfigureAwait(false); }
                catch (Exception exception) when (exception is OperationCanceledException or IOException)
                {
                    // Closing the pipe discards any partially written snapshot.
                    return exitCode;
                }
                return exitCode;
            }
            await streaming.ConfigureAwait(false);
            return stoppedLocally.Task.IsCompleted
                ? WindowsSupportViewPipe.LocalStopExitCode : WindowsSupportViewPipe.TargetUnavailableExitCode;
        }
        catch (Exception exception) when (exception is IOException or System.ComponentModel.Win32Exception or
            InvalidOperationException or UnauthorizedAccessException or ExternalException or OperationCanceledException or JsonException)
        {
            return stoppedLocally.Task.IsCompleted
                ? WindowsSupportViewPipe.LocalStopExitCode : WindowsSupportViewPipe.TargetUnavailableExitCode;
        }
    }

    private static bool IsValid(LocalViewRequest request, int sessionId) =>
        request.SessionId == sessionId && request.ConsentTimeoutSeconds is > 0 and <= 1800 &&
        request.LifetimeSeconds is > 0 and <= 1800 &&
        RemoteSupportV3Protocol.ValidText(request.TargetLabel, RemoteSupportV3Protocol.MaximumLabelLength) &&
        RemoteSupportV3Protocol.ValidText(request.Operator, RemoteSupportV3Protocol.MaximumLabelLength) &&
        RemoteSupportV3Protocol.ValidText(request.Organization, RemoteSupportV3Protocol.MaximumLabelLength) &&
        RemoteSupportV3Protocol.ValidText(request.Reason, RemoteSupportV3Protocol.MaximumReasonLength);

    private static async Task<int> RejectAsync(Stream stream, LocalViewReply reply, CancellationToken ct)
    {
        await stream.WriteAsync(new[] { (byte)reply }, ct).ConfigureAwait(false);
        return WindowsSupportViewPipe.TargetUnavailableExitCode;
    }

    private static async Task RespondToCreditsAsync(Stream pipe, ISupportDesktopCapture capture, CancellationToken ct)
    {
        var request = new byte[1];
        var header = new byte[WindowsSupportViewPipe.FrameHeaderBytes];
        var buffer = ArrayPool<byte>.Shared.Rent(RemoteSupportV3Protocol.MaximumFrameBytes);
        try
        {
            using var jpeg = new MemoryStream(buffer, 0, RemoteSupportV3Protocol.MaximumFrameBytes, true);
            while (!ct.IsCancellationRequested)
            {
                await pipe.ReadExactlyAsync(request, ct).ConfigureAwait(false);
                if (request[0] != WindowsSupportViewPipe.Capture) throw new IOException("Invalid capture credit.");

                jpeg.SetLength(0);
                jpeg.Position = 0;
                var timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                capture.Capture(jpeg);
                ct.ThrowIfCancellationRequested();
                BinaryPrimitives.WriteInt32LittleEndian(header, checked((int)jpeg.Length));
                BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(4), capture.Width);
                BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(8), capture.Height);
                BinaryPrimitives.WriteInt64LittleEndian(header.AsSpan(12), timestamp);
                await pipe.WriteAsync(header, ct).ConfigureAwait(false);
                await pipe.WriteAsync(buffer.AsMemory(0, (int)jpeg.Length), ct).ConfigureAwait(false);
            }
        }
        finally { ArrayPool<byte>.Shared.Return(buffer, clearArray: true); }
    }

    private static bool ShowStop(LocalViewRequest request, DateTimeOffset expires, TaskCompletionSource indicator)
    {
        // CBT activation reports that the native indicator exists on this desktop.
        // The foreground consent and the visible Stop dialog use the user's token.
        HookCallback activation = (code, param, data) =>
        {
            if (code == 5) indicator.TrySetResult(); // HCBT_ACTIVATE
            return CallNextHookEx(IntPtr.Zero, code, param, data);
        };
        var hook = SetWindowsHookEx(5, activation, IntPtr.Zero, GetCurrentThreadId()); // WH_CBT
        if (hook == IntPtr.Zero) return false;
        try
        {
            return MessageBox(IntPtr.Zero,
                $"{request.Operator} can view your primary display until {expires:g}.\n\nChoose OK to stop sharing immediately.",
                "NetRatel Remote Support · Your screen is being shared", Topmost | 0x40) == 1;
        }
        finally
        {
            _ = UnhookWindowsHookEx(hook);
            GC.KeepAlive(activation);
        }
    }

    private const uint Topmost = 0x00040000 | 0x00010000; // MB_TOPMOST | MB_SETFOREGROUND
    private delegate IntPtr HookCallback(int code, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll", EntryPoint = "MessageBoxW", CharSet = CharSet.Unicode)]
    private static extern int MessageBox(IntPtr window, string text, string title, uint options);

    [DllImport("user32.dll", EntryPoint = "SetWindowsHookExW", SetLastError = true)]
    private static extern IntPtr SetWindowsHookEx(int hook, HookCallback callback, IntPtr module, uint thread);

    [DllImport("user32.dll")]
    private static extern IntPtr CallNextHookEx(IntPtr hook, int code, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UnhookWindowsHookEx(IntPtr hook);

    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();
}
