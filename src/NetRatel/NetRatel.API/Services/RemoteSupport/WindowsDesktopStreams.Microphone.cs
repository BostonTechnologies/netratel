using System.Globalization;
using NetRatel.Shared.Contracts.RemoteSupport;

namespace NetRatel.API.Services.RemoteSupport;

// AUDIN owns media delivery. No shared actor or desktop speaker stream receives PCM.
internal sealed partial class WindowsDesktopStreams
{
    private int _audioId;
    private int _audioRequest;
    private int _outstanding;
    private VoiceSession? _audio;
    private VoiceFrames? _frames;
    private long? _verified;
    private long? _lastFrame;
    private long? _readyAt;
    public bool Microphone { get; set; }

    internal bool MicrophoneCurrent()
    {
        lock (_gate)
        {
            return _audioId == 0 || _audio?.Signal(VoiceSignal.Check, clock.GetUtcNow()) == true &&
                (_lastFrame is { } last ? clock.GetElapsedTime(last).TotalSeconds < 4 :
                    _readyAt is not { } ready || clock.GetElapsedTime(ready).TotalSeconds < 30);
        }
    }

    internal async Task MicrophoneAsync(int action, int request, Stream provider, CancellationToken ct)
    {
        if (!Microphone || authorizeMicrophone is null || request <= 0 || action is < 0 or > 2)
            throw new InvalidDataException();
        if (action == 1) await authorizeMicrophone(ct);
        string instruction;
        lock (_gate)
        {
            var now = clock.GetUtcNow();
            if (action == 1)
            {
                if (!_displayed || _audioId != 0 || request <= _audioRequest || _nextId >= 511)
                    throw new InvalidDataException();
                // The enclosing Windows owner lease caps the session. Before
                // the first packet, allow only a short browser permission prompt.
                _audio = new(Guid.NewGuid(), RemoteSupportV3AccessMode.ManagedWindowsSignIn, now, DateTimeOffset.MaxValue);
                if (!_audio.Signal(VoiceSignal.Accept, now)) throw new InvalidDataException();
                _audioId = ++_nextId;
                _audioRequest = request;
                _frames = new VoiceFrames(clock);
                _verified = _lastFrame = _readyAt = null;
                _outstanding = 0;
                var format = VoiceFormat.Mono;
                instruction = GuacamoleSession.Encode("audio", _audioId.ToString(CultureInfo.InvariantCulture),
                    FormattableString.Invariant($"audio/L{format.Bits};rate={format.Rate},channels={format.Channels}"));
                audit("microphone_starting");
            }
            else
            {
                if (_audioId == 0 || request != _audioRequest || _audio is null) return;
                if (action == 2) _audio.Signal(VoiceSignal.Mute, now);
                _audio.Signal(VoiceSignal.Stop, now);
                instruction = GuacamoleSession.Encode("end", _audioId.ToString(CultureInfo.InvariantCulture));
                _audioId = 0;
                audit(action == 2 ? "microphone_muted" : "microphone_stopped");
            }
        }
        await WriteAsync(provider, instruction, ct);
    }

    // Called only by the provider reader under _gate. Acknowledgements from an
    // earlier stream cannot grant credit or permit capture on a new stream.
    private string[]? AudioAck(string message, string status)
    {
        if (_audio is null) return null;
        var request = _audioRequest.ToString(CultureInfo.InvariantCulture);
        var now = clock.GetUtcNow();
        if (status != "0")
        {
            _audio.Signal(VoiceSignal.Fault, now);
            _audioId = 0;
            audit("microphone_unavailable");
            return ["nr-state", "mic_unavailable", request];
        }
        if (message == "OK" && _audio.Signal(VoiceSignal.Ready, now))
        {
            _readyAt = clock.GetTimestamp();
            audit("microphone_redirected");
            return ["nr-state", "mic_ready", request, _audio.Generation.ToString("N")];
        }
        if (message != "PCM" || _outstanding == 0 || !_audio.Allows(VoiceDirection.ToWindows, now)) return null;
        _outstanding--;
        return ["nr-state", "mic_ack", request];
    }

    private async Task FrameAsync(ReadOnlyMemory<byte> packet, Stream provider, CancellationToken ct)
    {
        if (!Microphone || authorizeMicrophone is null || packet.Length != 20 + VoiceFrames.Size)
            throw new InvalidDataException();
        var generation = new Guid(packet.Span.Slice(4, 16), bigEndian: true);
        var frame = packet[20..];
        lock (_gate)
        {
            if (_audioId == 0 || !MicrophoneCurrent() || _audio?.Generation != generation || _frames is null ||
                !_audio.Allows(VoiceDirection.ToWindows, clock.GetUtcNow()) || frame.Span[0] != 0)
                throw new InvalidDataException();
            if (!_frames.Admit(frame.Span)) return;
        }

        // One short-lived authorization per active direction. Check before the
        // first sample and after each lease, including owner and mapping revision.
        if (_verified is not { } verified || clock.GetElapsedTime(verified).TotalMilliseconds >= 500)
        {
            var started = clock.GetTimestamp();
            await authorizeMicrophone(ct);
            _verified = started;
        }

        string id;
        lock (_gate)
        {
            if (_audioId == 0 || _audio?.Generation != generation ||
                !_audio.Allows(VoiceDirection.ToWindows, clock.GetUtcNow()) || _outstanding >= 6)
                throw new InvalidDataException();
            if (!VoiceFrames.Fresh(frame.Span, clock.GetUtcNow())) return;
            if (_lastFrame is null) audit("microphone_streaming");
            _lastFrame = clock.GetTimestamp();
            _outstanding++;
            id = _audioId.ToString(CultureInfo.InvariantCulture);
        }
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromMilliseconds(500));
        await WriteAsync(provider, GuacamoleSession.Encode("blob", id,
            Convert.ToBase64String(frame.Span[VoiceFrames.Header..])), timeout.Token);
    }
}
