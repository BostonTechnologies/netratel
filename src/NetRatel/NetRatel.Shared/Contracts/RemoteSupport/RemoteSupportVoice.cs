using System.Buffers.Binary;

namespace NetRatel.Shared.Contracts.RemoteSupport;

public enum VoiceState { Invited, Starting, Live, Muted, Declined, Expired, Stopped, Faulted }
public enum VoiceSignal { Accept, Decline, Ready, Mute, Resume, Stop, Fault, Check }
public enum VoiceDirection { ToWindows, ToOperator }

public readonly record struct VoiceFormat(int Version, int Rate, int Channels, int Bits, int Milliseconds)
{
    public static VoiceFormat Mono => new(1, 16000, 1, 16, 20);
    public static bool Negotiate(VoiceFormat offer) => offer == Mono;
}

public interface IVoiceSession
{
    Guid Generation { get; }
    VoiceState State { get; }
    bool Signal(VoiceSignal signal, DateTimeOffset now);
    bool Allows(VoiceDirection direction, DateTimeOffset now);
}

public interface IVoiceSource
{
    ValueTask<byte[]?> ReadAsync(CancellationToken ct);
}

public interface IVoiceSink
{
    Task WriteAsync(ReadOnlyMemory<byte> packet, CancellationToken ct);
}

// Owned by one call (or one RDP stream). No reactivation of a terminal generation.
public sealed class VoiceSession(Guid generation, RemoteSupportV3AccessMode mode, DateTimeOffset now,
    DateTimeOffset expires) : IVoiceSession
{
    private DateTimeOffset _deadline = now.AddSeconds(30);
    public Guid Generation { get; } = generation;
    public VoiceState State { get; private set; } = VoiceState.Invited;
    public bool Terminal => State >= VoiceState.Declined;

    public bool Signal(VoiceSignal signal, DateTimeOffset now)
    {
        if (Terminal) return signal == VoiceSignal.Stop;
        if (now >= expires || now >= _deadline)
        {
            State = VoiceState.Expired;
            return signal == VoiceSignal.Stop;
        }
        switch (signal)
        {
            case VoiceSignal.Accept when State == VoiceState.Invited && Generation != Guid.Empty &&
                mode is RemoteSupportV3AccessMode.Attended or RemoteSupportV3AccessMode.ManagedWindowsSignIn:
                State = VoiceState.Starting;
                _deadline = now.AddSeconds(30);
                break;
            case VoiceSignal.Decline when State == VoiceState.Invited: State = VoiceState.Declined; break;
            case VoiceSignal.Ready when State == VoiceState.Starting:
                State = VoiceState.Live;
                _deadline = expires;
                break;
            case VoiceSignal.Mute when State == VoiceState.Live: State = VoiceState.Muted; break;
            case VoiceSignal.Resume when State == VoiceState.Muted: State = VoiceState.Live; break;
            case VoiceSignal.Stop: State = VoiceState.Stopped; break;
            case VoiceSignal.Fault: State = VoiceState.Faulted; break;
            case VoiceSignal.Check: break;
            default: return false;
        }
        return true;
    }

    public bool Allows(VoiceDirection direction, DateTimeOffset now) =>
        Signal(VoiceSignal.Check, now) && State == VoiceState.Live &&
        (direction == VoiceDirection.ToWindows || direction == VoiceDirection.ToOperator && mode == RemoteSupportV3AccessMode.Attended);
}

// The authenticated, single-use attachment binds the generation. One packet is
// one flags byte, little-endian sequence and UTC milliseconds, then 320 PCM16LE samples.
public sealed class VoiceFrames(TimeProvider clock)
{
    public const int Header = 17;
    public const int Payload = 640;
    public const int Size = Header + Payload;
    public const int QueueDepth = 3;
    private long _sequence;
    private long _window = clock.GetTimestamp();
    private int _count;

    public static bool Fresh(ReadOnlySpan<byte> packet, DateTimeOffset now) => packet.Length == Size &&
        BinaryPrimitives.ReadInt64LittleEndian(packet[9..]) is > 0 and var timestamp &&
        now.ToUnixTimeMilliseconds() - timestamp is >= -250 and <= 250;

    public bool Admit(ReadOnlySpan<byte> packet)
    {
        if (packet.Length != Size || packet[0] > 1) throw new InvalidDataException("Invalid voice format.");
        var sequence = BinaryPrimitives.ReadInt64LittleEndian(packet[1..]);
        if (sequence <= _sequence) throw new InvalidDataException("Invalid voice sequence.");
        _sequence = sequence;
        if (clock.GetElapsedTime(_window) >= TimeSpan.FromSeconds(1))
        {
            _count = 0;
            _window = clock.GetTimestamp();
        }
        if (++_count > 65) throw new InvalidDataException("Voice frame rate exceeded.");
        if (packet[0] == 1 && packet[Header..].IndexOfAnyExcept((byte)0) >= 0)
            throw new InvalidDataException("Muted frame contains audio.");
        return Fresh(packet, clock.GetUtcNow());
    }
}
