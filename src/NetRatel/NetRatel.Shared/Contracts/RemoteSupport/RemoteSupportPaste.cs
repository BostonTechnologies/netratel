using System.Buffers.Binary;
using System.Text;

namespace NetRatel.Shared.Contracts.RemoteSupport;

// A single message on the sequential, one-in-flight control stream. Never
// deserialize paste data into a DTO which may end up in diagnostic output.
public static class RemoteSupportPaste
{
    public const int MaximumBytes = 64 * 1024;
    public const int HeaderBytes = RemoteSupportV3ControlProtocol.EventBytes + sizeof(long);
    public const int MaximumPacketBytes = HeaderBytes + MaximumBytes;
    private static readonly UTF8Encoding Strict = new(false, true);

    public static bool ValidText(ReadOnlySpan<byte> text)
    {
        if (text.Length is 0 or > MaximumBytes || text.Contains((byte)0)) return false;
        try { return Strict.GetCharCount(text) > 0; }
        catch (DecoderFallbackException) { return false; }
    }

    public static string WindowsText(ReadOnlySpan<byte> text)
    {
        if (!ValidText(text)) throw new InvalidDataException("Invalid clipboard text.");
        return Strict.GetString(text).Replace("\r\n", "\n").Replace('\r', '\n').Replace("\n", "\r\n");
    }

    public static bool Read(ReadOnlySpan<byte> packet, DateTimeOffset now, out RemoteSupportV3Input input)
    {
        input = default;
        const int size = RemoteSupportV3ControlProtocol.EventBytes;
        if (packet.Length < size || !RemoteSupportV3ControlProtocol.TryRead(packet[..size], out input)) return false;
        if (input.Kind != RemoteSupportV3InputKind.Paste) return packet.Length == size;
        return packet.Length == HeaderBytes + input.X &&
            IsFresh(BinaryPrimitives.ReadInt64LittleEndian(packet[size..]), now) && ValidText(packet[HeaderBytes..]);
    }

    public static bool IsFresh(long issued, DateTimeOffset now) =>
        issued > 0 && now.ToUnixTimeMilliseconds() - issued is >= -1000 and <= 3000;
}
