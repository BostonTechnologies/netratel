using System.Buffers.Binary;

namespace NetRatel.Shared.Contracts.RemoteSupport;

public static class RemoteSupportV3ControlProtocol
{
    public const int EventBytes = 37;
    public const int NormalizedMaximum = ushort.MaxValue;
    public static readonly TimeSpan ConsentTimeout = TimeSpan.FromSeconds(30);
    public static readonly TimeSpan LeaseLifetime = TimeSpan.FromMinutes(5);
    public static readonly TimeSpan FreshFrame = TimeSpan.FromSeconds(3);
    public static readonly TimeSpan InputTimeout = TimeSpan.FromSeconds(3);

    public static bool TryRead(ReadOnlySpan<byte> bytes, out RemoteSupportV3Input input)
    {
        input = default;
        if (bytes.Length != EventBytes) return false;
        input = new(
            BinaryPrimitives.ReadInt64LittleEndian(bytes),
            BinaryPrimitives.ReadInt64LittleEndian(bytes[8..]),
            BinaryPrimitives.ReadInt64LittleEndian(bytes[16..]),
            BinaryPrimitives.ReadInt32LittleEndian(bytes[24..]),
            BinaryPrimitives.ReadInt32LittleEndian(bytes[28..]),
            BinaryPrimitives.ReadInt16LittleEndian(bytes[32..]),
            BinaryPrimitives.ReadUInt16LittleEndian(bytes[34..]),
            (RemoteSupportV3InputKind)bytes[36]);
        return input.Sequence > 0 && IsValid(input);
    }

    private static bool IsValid(RemoteSupportV3Input input)
    {
        var point = input.X is >= 0 and <= NormalizedMaximum && input.Y is >= 0 and <= NormalizedMaximum;
        var unused = input.X == 0 && input.Y == 0 && input.Delta == 0;
        var scan = input.Code is > 0 and <= 0x58 or 0x70 or 0x73 or 0x79 or 0x7b or 0x7d or 0x7e or
            0x11c or 0x11d or 0x135 or 0x138 or 0x147 or 0x148 or 0x149 or 0x14b or 0x14d or
            0x14f or 0x150 or 0x151 or 0x152 or 0x153 or 0x15b or 0x15c or 0x15d;
        if (input.Kind == RemoteSupportV3InputKind.Pause)
            return unused && input.Code == 0 && input.RenderedSequence == 0 && input.DisplayGeneration == 0;
        if (input.RenderedSequence <= 0 || input.DisplayGeneration <= 0)
            return false;
        return input.Kind switch
        {
            RemoteSupportV3InputKind.Paste => input.X is > 0 and <= RemoteSupportPaste.MaximumBytes &&
                input.Y == 0 && input.Delta == 0 && input.Code <= 1,
            RemoteSupportV3InputKind.Move => point && input.Code == 0 && input.Delta == 0,
            RemoteSupportV3InputKind.ButtonDown or RemoteSupportV3InputKind.ButtonUp =>
                point && input.Code <= 4 && input.Delta == 0,
            RemoteSupportV3InputKind.Wheel or RemoteSupportV3InputKind.HorizontalWheel =>
                point && input.Code == 0 && input.Delta is >= -1200 and <= 1200 and not 0,
            RemoteSupportV3InputKind.KeyDown or RemoteSupportV3InputKind.KeyUp => unused && scan,
            RemoteSupportV3InputKind.Heartbeat or RemoteSupportV3InputKind.Activate => unused && input.Code == 0,
            _ => false
        };
    }
}

public enum RemoteSupportV3InputKind : byte
{
    Move = 1,
    ButtonDown,
    ButtonUp,
    Wheel,
    HorizontalWheel,
    KeyDown,
    KeyUp,
    Heartbeat,
    Pause,
    Activate,
    Paste
}

/// <summary>Orders foreground transitions and input on one authenticated attachment.</summary>
public struct RemoteSupportV3InputSequence
{
    private long _sequence;
    private bool _active;

    public TimeSpan ReadTimeout => _active ? RemoteSupportV3ControlProtocol.InputTimeout : RemoteSupportV3ControlProtocol.LeaseLifetime;

    public bool TryAdvance(RemoteSupportV3Input input)
    {
        if (input.Sequence != _sequence + 1) return false;
        switch (input.Kind)
        {
            case RemoteSupportV3InputKind.Pause:
                _active = false;
                break;
            case RemoteSupportV3InputKind.Activate when !_active:
                _active = true;
                break;
            case RemoteSupportV3InputKind.Activate:
                return false;
            default:
                if (!_active) return false;
                break;
        }
        _sequence = input.Sequence;
        return true;
    }
}

public readonly record struct RemoteSupportV3Input(long Sequence, long RenderedSequence, long DisplayGeneration,
    int X, int Y, short Delta, ushort Code, RemoteSupportV3InputKind Kind)
{
    public override string ToString() => nameof(RemoteSupportV3Input);
}
