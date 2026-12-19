using System;
using System.Buffers.Binary;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Runtime.Versioning;
using System.Security.Principal;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using NAudio.CoreAudioApi;
using NAudio.Wave;
using NetRatel.Client.Service.ComputerUse;
using NetRatel.Shared.Contracts.RemoteSupport;

namespace NetRatel.Client.Service.RemoteSupport.V3;

[SupportedOSPlatform("windows")]
internal static class WindowsSupportVoice
{
    internal sealed class Call
    {
        public volatile bool Muted;
        public volatile bool Live;
    }

    public static string Name(string viewPipe) => viewPipe + "-voice";

    public static async Task RunAsync(string name, LocalViewRequest request, WindowsSupportControlIndicator? control,
        CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            using var pipe = new NamedPipeClientStream(".", Name(name), PipeDirection.InOut, PipeOptions.Asynchronous,
                TokenImpersonationLevel.Identification);
            using var call = CancellationTokenSource.CreateLinkedTokenSource(ct);
            try
            {
                await pipe.ConnectAsync(ct).ConfigureAwait(false);
                if (!ComputerUsePipeSecurity.IsVerifiedSupportService(pipe)) return;
                await ServeAsync(pipe, request, control, call).ConfigureAwait(false);
            }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                Debug.WriteLine($"Remote Support voice closed ({error.GetType().Name}).");
            }
            finally { await call.CancelAsync().ConfigureAwait(false); }
        }
    }

    private static async Task ServeAsync(Stream pipe, LocalViewRequest request, WindowsSupportControlIndicator? control,
        CancellationTokenSource scope)
    {
        var ct = scope.Token;
        var invitation = new byte[8];
        await pipe.ReadExactlyAsync(invitation, ct).ConfigureAwait(false);
        var expires = DateTimeOffset.FromUnixTimeMilliseconds(BinaryPrimitives.ReadInt64LittleEndian(invitation));
        var remaining = expires - DateTimeOffset.UtcNow;
        if (remaining <= TimeSpan.Zero || remaining.TotalSeconds > 31 || !WindowsSupportCapture.IsDefaultInputDesktop()) return;
        scope.CancelAfter(remaining);
        var reply = new byte[1];
        var grant = pipe.ReadExactlyAsync(reply, ct).AsTask();
        WindowsSupportUi.Devices? selection;
        control?.VoicePrompt(true);
        try
        {
            var answer = WindowsSupportUi.AskVoiceAsync(request, expires, ct);
            if (await Task.WhenAny(answer, grant).ConfigureAwait(false) != answer)
            {
                await scope.CancelAsync().ConfigureAwait(false);
                await answer.ConfigureAwait(false);
                return;
            }
            selection = await answer.ConfigureAwait(false);
        }
        finally { control?.VoicePrompt(false); }
        await pipe.WriteAsync(new byte[] { selection is null ? (byte)3 : (byte)2 }, ct).ConfigureAwait(false);
        if (selection is null) return;
        scope.CancelAfter(TimeSpan.FromSeconds(30));
        var call = new Call();
        var shown = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var indicator = WindowsSupportUi.ShowCallAsync(request, call, shown, control, ct);
        var audio = StartAsync();
        await Task.WhenAny(indicator, audio).ConfigureAwait(false);
        await scope.CancelAsync().ConfigureAwait(false);
        await Task.WhenAll(indicator, audio).ConfigureAwait(false);

        async Task StartAsync()
        {
            await shown.Task.WaitAsync(ct).ConfigureAwait(false);
            await grant.ConfigureAwait(false);
            if (reply[0] != 4 || !WindowsSupportCapture.IsDefaultInputDesktop()) return;
            var playback = Buffer();
            var capture = Buffer();
            var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var devices = Task.Run(() => RunDevices(selection, call, ready, playback.Reader, capture.Writer, ct), ct);
            var exchange = ExchangeAsync();
            await Task.WhenAny(devices, exchange).ConfigureAwait(false);
            await scope.CancelAsync().ConfigureAwait(false);
            await Task.WhenAll(devices, exchange).ConfigureAwait(false);

            async Task ExchangeAsync()
            {
                await ready.Task.WaitAsync(ct).ConfigureAwait(false);
                await pipe.WriteAsync(new byte[] { 5 }, ct).ConfigureAwait(false);
                scope.CancelAfter(Timeout.InfiniteTimeSpan);
                var output = WriteAsync();
                var input = ReadAsync();
                await Task.WhenAny(output, input).ConfigureAwait(false);
                await scope.CancelAsync().ConfigureAwait(false);
                await Task.WhenAll(output, input).ConfigureAwait(false);
            }

            async Task WriteAsync()
            {
                await foreach (var packet in capture.Reader.ReadAllAsync(ct).ConfigureAwait(false))
                {
                    if (!VoiceFrames.Fresh(packet, DateTimeOffset.UtcNow)) continue;
                    if (call.Muted)
                    {
                        packet[0] = 1;
                        packet.AsSpan(VoiceFrames.Header).Clear();
                    }
                    await pipe.WriteAsync(packet, ct).ConfigureAwait(false);
                }
            }

            async Task ReadAsync()
            {
                while (true)
                {
                    var packet = new byte[VoiceFrames.Size];
                    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    timeout.CancelAfter(TimeSpan.FromSeconds(3));
                    await pipe.ReadExactlyAsync(packet, timeout.Token).ConfigureAwait(false);
                    if (VoiceFrames.Fresh(packet, DateTimeOffset.UtcNow)) playback.Writer.TryWrite(packet);
                }
            }
        }
    }

    private static Channel<byte[]> Buffer() => Channel.CreateBounded<byte[]>(new BoundedChannelOptions(VoiceFrames.QueueDepth)
    {
        FullMode = BoundedChannelFullMode.DropOldest, SingleReader = true, SingleWriter = true
    });

    // Keep WASAPI creation, buffer leases and release on a single MTA thread.
    private static void RunDevices(WindowsSupportUi.Devices selection, Call call, TaskCompletionSource ready,
        ChannelReader<byte[]> playback, ChannelWriter<byte[]> capture, CancellationToken ct)
    {
        using var devices = new MMDeviceEnumerator();
        using var mic = devices.GetDevice(selection.Input);
        using var speakers = devices.GetDevice(selection.Output);
        using var input = mic.CreateAudioClient();
        using var output = speakers.CreateAudioClient();
        Initialize(input);
        Initialize(output);
        using var echo = input.TryGetAcousticEchoCancellationControl();
        echo?.SetReferenceEndpoint(speakers);
        var source = input.AudioCaptureClient;
        var sink = output.AudioRenderClient;
        var partial = new byte[VoiceFrames.Size];
        var offset = VoiceFrames.Header;
        long sequence = 0;
        ct.ThrowIfCancellationRequested();
        output.Start();
        input.Start();
        call.Live = true;
        ready.TrySetResult();
        var lastPacket = Stopwatch.GetTimestamp();
        while (!ct.WaitHandle.WaitOne(5))
        {
            if (Stopwatch.GetElapsedTime(lastPacket).TotalSeconds > 1 || !WindowsSupportCapture.IsDefaultInputDesktop()) return;
            while (source.GetNextPacketSize() > 0 && !ct.IsCancellationRequested)
            {
                using var lease = source.GetBufferLease(2);
                var remaining = lease.FrameCount * 2;
                var cursor = 0;
                while (remaining > 0)
                {
                    var bytes = Math.Min(remaining, partial.Length - offset);
                    if (!call.Muted && !lease.Flags.HasFlag(AudioClientBufferFlags.Silent))
                        lease.Buffer.Slice(cursor, bytes).CopyTo(partial.AsSpan(offset));
                    offset += bytes;
                    cursor += bytes;
                    remaining -= bytes;
                    if (offset != partial.Length) continue;
                    if (call.Muted)
                    {
                        partial[0] = 1;
                        partial.AsSpan(VoiceFrames.Header).Clear();
                    }
                    BinaryPrimitives.WriteInt64LittleEndian(partial.AsSpan(1), ++sequence);
                    BinaryPrimitives.WriteInt64LittleEndian(partial.AsSpan(9), DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
                    lastPacket = Stopwatch.GetTimestamp();
                    capture.TryWrite(partial);
                    partial = new byte[VoiceFrames.Size];
                    offset = VoiceFrames.Header;
                }
            }
            if (output.BufferSize - output.CurrentPadding >= 320 && playback.TryRead(out var packet) &&
                VoiceFrames.Fresh(packet, DateTimeOffset.UtcNow))
            {
                using var lease = sink.GetBufferLease(320, 2);
                packet.AsSpan(VoiceFrames.Header).CopyTo(lease.Buffer);
            }
        }

        static void Initialize(AudioClient device)
        {
            if (device.SupportsAudioClient2) device.SetClientProperties(AudioStreamCategory.Communications);
            device.Initialize(AudioClientShareMode.Shared, AudioClientStreamFlags.AutoConvertPcm |
                AudioClientStreamFlags.SrcDefaultQuality | AudioClientStreamFlags.NoPersist,
                600000, 0, new WaveFormat(VoiceFormat.Mono.Rate, VoiceFormat.Mono.Bits, VoiceFormat.Mono.Channels), Guid.Empty);
        }
    }
}
