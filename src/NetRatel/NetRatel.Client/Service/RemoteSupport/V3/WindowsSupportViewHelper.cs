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
using Google.Protobuf;
using NetRatel.AgentGateway.Contracts.V1;
using NetRatel.Client.Service.ComputerUse;
using NetRatel.Client.Service.Gateway;
using NetRatel.Shared.Contracts.RemoteSupport;

namespace NetRatel.Client.Service.RemoteSupport.V3;

internal sealed record LocalViewRequest(int SessionId, string TargetLabel, string Operator, string Organization,
    string Reason, int ConsentTimeoutSeconds, int LifetimeSeconds, bool InputAvailable = false,
    string ManagedDesktopEnrollmentId = "", bool ManagedDesktopAllDisplays = false)
{
    public bool IsManagedDesktop => ManagedDesktopEnrollmentId.Length != 0;
}

internal enum LocalViewReply : byte
{
    Allowed = 1,
    Denied,
    TargetUnavailable,
    DesktopUnavailable,
    ManagedAllowed,
    LocalPriorityUnavailable
}

internal static class WindowsSupportViewPipe
{
    public const int FrameHeaderBytes = 20;
    public const int DisplayExtensionBytes = 12;
    public const byte DisplayCreditFlag = 0x80;
    public const byte Capture = 1;
    public const string NamePrefix = "NetRatelSupportV3-";
    public const int LocalStopExitCode = 42;
    public const int TargetUnavailableExitCode = 43;
    public const int DesktopUnavailableExitCode = 44;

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

        using var session = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        session.CancelAfter(TimeSpan.FromSeconds(10));
        using var pipe = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous,
            TokenImpersonationLevel.Identification);
        var stoppedLocally = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            WindowsSupportCapture.EnterPhysicalPixelCoordinates();
            await pipe.ConnectAsync(session.Token).ConfigureAwait(false);
            if (!ComputerUsePipeSecurity.IsVerifiedSupportService(pipe))
                return WindowsSupportViewPipe.TargetUnavailableExitCode;

            var request = await WindowsSupportViewPipe.ReadRequestAsync(pipe, session.Token).ConfigureAwait(false);
            if (!IsValid(request, current.SessionId))
                return await RejectAsync(pipe, LocalViewReply.TargetUnavailable, session.Token).ConfigureAwait(false);
            if (!WindowsSupportCapture.IsDefaultInputDesktop())
                return await RejectAsync(pipe, LocalViewReply.DesktopUnavailable, session.Token).ConfigureAwait(false);
            session.CancelAfter(TimeSpan.FromSeconds(request.ConsentTimeoutSeconds));
            var capture = new WindowsSupportCapture(allowMultiple: !request.IsManagedDesktop || request.ManagedDesktopAllDisplays);
            var started = Stopwatch.GetTimestamp();
            var decision = request.IsManagedDesktop ? LocalViewReply.ManagedAllowed
                : await WindowsSupportUi.AskAsync(request, started, session.Token, displays: capture.ApprovedDisplayCount).ConfigureAwait(false);
            if (decision is not (LocalViewReply.Allowed or LocalViewReply.ManagedAllowed))
                return await RejectAsync(pipe, decision, session.Token).ConfigureAwait(false);

            var remaining = TimeSpan.FromSeconds(request.LifetimeSeconds) - Stopwatch.GetElapsedTime(started);
            if (remaining <= TimeSpan.Zero)
                return await RejectAsync(pipe, LocalViewReply.TargetUnavailable, session.Token).ConfigureAwait(false);
            if (!WindowsSupportCapture.IsDefaultInputDesktop())
                return await RejectAsync(pipe, LocalViewReply.DesktopUnavailable, session.Token).ConfigureAwait(false);

            session.CancelAfter(remaining);
            var indicator = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var control = request.InputAvailable ? new WindowsSupportControlIndicator() : null;
            var stopped = RunIndicatorAsync(request, started, indicator, stoppedLocally, session, control);
            var input = Task.CompletedTask;
            var voice = Task.CompletedTask;
            var streaming = Task.CompletedTask;
            try
            {
                if (await Task.WhenAny(indicator.Task, stopped).WaitAsync(session.Token).ConfigureAwait(false) != indicator.Task)
                {
                    await stopped.ConfigureAwait(false);
                    return stoppedLocally.Task.IsCompleted
                        ? WindowsSupportViewPipe.LocalStopExitCode
                        : await RejectAsync(pipe, LocalViewReply.TargetUnavailable, session.Token).ConfigureAwait(false);
                }

                // The persistent indicator must be visible before either mode can capture.
                await pipe.WriteAsync(new[] { (byte)decision }, session.Token).ConfigureAwait(false);
                if (control is not null)
                    input = WindowsSupportControlPipe.RunAsync(name, request, capture, control, session.Token);
                if (!request.IsManagedDesktop)
                    voice = WindowsSupportVoice.RunAsync(name, request, control, session.Token);
                streaming = RespondToCreditsAsync(pipe, capture, session.Token);
                if (await Task.WhenAny(streaming, stopped).ConfigureAwait(false) == stopped)
                {
                    await stopped.ConfigureAwait(false);
                    await session.CancelAsync().ConfigureAwait(false);
                }
                await streaming.ConfigureAwait(false);
                return stoppedLocally.Task.IsCompleted
                    ? WindowsSupportViewPipe.LocalStopExitCode : WindowsSupportViewPipe.TargetUnavailableExitCode;
            }
            finally
            {
                var shutdown = Task.WhenAll(session.CancelAsync(), stopped, input, voice, streaming);
                await ObserveShutdownAsync(shutdown, session.Token).ConfigureAwait(false);
            }
        }
        catch (WindowsSupportDesktopUnavailableException)
        {
            return stoppedLocally.Task.IsCompleted
                ? WindowsSupportViewPipe.LocalStopExitCode : WindowsSupportViewPipe.DesktopUnavailableExitCode;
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
        (request.ManagedDesktopEnrollmentId == string.Empty ||
         Guid.TryParseExact(request.ManagedDesktopEnrollmentId, "D", out var enrollment) && enrollment != Guid.Empty) &&
        request.LifetimeSeconds is > 0 and <= 1800 &&
        RemoteSupportV3Protocol.ValidText(request.TargetLabel, RemoteSupportV3Protocol.MaximumLabelLength) &&
        RemoteSupportV3Protocol.ValidText(request.Operator, RemoteSupportV3Protocol.MaximumLabelLength) &&
        RemoteSupportV3Protocol.ValidText(request.Organization, RemoteSupportV3Protocol.MaximumLabelLength) &&
        RemoteSupportV3Protocol.ValidText(request.Reason, RemoteSupportV3Protocol.MaximumReasonLength);

    private static async Task<int> RejectAsync(Stream stream, LocalViewReply reply, CancellationToken ct)
    {
        await stream.WriteAsync(new[] { (byte)reply }, ct).ConfigureAwait(false);
        return reply == LocalViewReply.DesktopUnavailable
            ? WindowsSupportViewPipe.DesktopUnavailableExitCode : WindowsSupportViewPipe.TargetUnavailableExitCode;
    }

    private static async Task ObserveShutdownAsync(Task shutdown, CancellationToken owner)
    {
        try { await shutdown.WaitAsync(TimeSpan.FromMilliseconds(750)).ConfigureAwait(false); }
        catch (Exception error)
        {
            if (!GatewayFailure.IsOwnerCancellation(error, owner))
                Debug.WriteLine($"Remote Support V3 helper cleanup failed. failure={GatewayFailure.Describe(shutdown.Exception ?? error)}.");
        }
    }

    private static async Task RespondToCreditsAsync(Stream pipe, WindowsSupportCapture capture, CancellationToken ct)
    {
        var request = new byte[1];
        var header = new byte[WindowsSupportViewPipe.FrameHeaderBytes];
        var extension = new byte[WindowsSupportViewPipe.DisplayExtensionBytes];
        var buffer = ArrayPool<byte>.Shared.Rent(RemoteSupportV3Protocol.MaximumFrameBytes);
        try
        {
            using var jpeg = new MemoryStream(buffer, 0, RemoteSupportV3Protocol.MaximumFrameBytes, true);
            while (!ct.IsCancellationRequested)
            {
                await pipe.ReadExactlyAsync(request, ct).ConfigureAwait(false);
                var quality = (request[0] & ~WindowsSupportViewPipe.DisplayCreditFlag) - WindowsSupportViewPipe.Capture;
                if (quality is < 0 or > (int)RemoteSupportV3Quality.HighClarity)
                    throw new IOException("Invalid capture credit.");
                RemoteSupportV3DisplaySelection? display = null;
                if ((request[0] & WindowsSupportViewPipe.DisplayCreditFlag) != 0)
                {
                    await pipe.ReadExactlyAsync(extension, ct).ConfigureAwait(false);
                    display = new() { Generation = BinaryPrimitives.ReadInt64LittleEndian(extension),
                        Id = BinaryPrimitives.ReadUInt32LittleEndian(extension.AsSpan(8)) };
                }

                jpeg.SetLength(0);
                jpeg.Position = 0;
                var timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                var dimensions = capture.Capture(jpeg, (RemoteSupportV3Quality)quality, display);
                ct.ThrowIfCancellationRequested();
                BinaryPrimitives.WriteInt32LittleEndian(header, checked((int)jpeg.Length));
                BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(4), dimensions.Width);
                BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(8), dimensions.Height);
                BinaryPrimitives.WriteInt64LittleEndian(header.AsSpan(12), timestamp);
                await pipe.WriteAsync(header, ct).ConfigureAwait(false);
                if (dimensions.Display.Topology is { } topology)
                {
                    var metadata = topology.ToByteArray();
                    if (metadata.Length > RemoteSupportV3Protocol.MaximumDisplayTopologyBytes)
                        throw new IOException("The approved monitor topology exceeds its negotiated bounds.");
                    BinaryPrimitives.WriteInt64LittleEndian(extension, dimensions.Display.Generation);
                    BinaryPrimitives.WriteInt32LittleEndian(extension.AsSpan(8), metadata.Length);
                    await pipe.WriteAsync(extension, ct).ConfigureAwait(false);
                    await pipe.WriteAsync(metadata, ct).ConfigureAwait(false);
                }
                await pipe.WriteAsync(buffer.AsMemory(0, (int)jpeg.Length), ct).ConfigureAwait(false);
            }
        }
        finally { ArrayPool<byte>.Shared.Return(buffer, clearArray: true); }
    }

    private static async Task RunIndicatorAsync(LocalViewRequest request, long started,
        TaskCompletionSource shown, TaskCompletionSource stoppedLocally, CancellationTokenSource session,
        WindowsSupportControlIndicator? control)
    {
        if (!await WindowsSupportUi.ShowSharingAsync(request, started, shown, session.Token, control).ConfigureAwait(false)) return;
        stoppedLocally.TrySetResult();
        await session.CancelAsync().ConfigureAwait(false);
    }
}
