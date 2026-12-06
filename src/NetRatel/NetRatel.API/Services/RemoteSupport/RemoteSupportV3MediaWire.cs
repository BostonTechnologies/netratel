using System.Buffers.Binary;
using System.Net.WebSockets;
using Grpc.Core;
using NetRatel.AgentGateway.Contracts.V1;
using NetRatel.Shared.Contracts.RemoteSupport;

namespace NetRatel.API.Services.RemoteSupport;

internal sealed class RemoteSupportV3AgentMediaConnection(
    IAsyncStreamReader<RemoteSupportV3AgentMedia> input, IServerStreamWriter<RemoteSupportV3RenderCredit> output,
    CancellationToken authenticated, bool supportsDisplaySelection)
{
    private long _generation;
    private RemoteSupportV3DisplayTopology? _topology;
    public CancellationToken Token => authenticated;
    public bool SupportsDisplaySelection => supportsDisplaySelection;

    public async Task<RemoteSupportV3Jpeg> RequestSnapshotAsync(long epoch, long sequence, RemoteSupportV3Quality quality,
        RemoteSupportV3DisplaySelection? display, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        await output.WriteAsync(new() { RouteEpoch = epoch, Sequence = sequence, Quality = (uint)quality, Display = display },
            ct).ConfigureAwait(false);
        if (!await input.MoveNext(ct).ConfigureAwait(false) || input.Current.Frame is not { } frame ||
            !RemoteSupportV3MediaWire.Accepts(frame, epoch, sequence, display is not null) ||
            frame.DisplayGeneration < _generation ||
            (frame.DisplayGeneration == _generation && !Equals(frame.DisplayTopology, _topology)))
            throw new IOException("The Client did not return a valid snapshot for its credit.");
        var settings = RemoteSupportV3QualitySettings.For(quality);
        if (frame.Width > settings.Width || frame.Height > settings.Height)
            throw new IOException("The Client exceeded the requested capture dimensions.");
        _generation = frame.DisplayGeneration;
        _topology = frame.DisplayTopology;
        return frame;
    }
}

internal static class RemoteSupportV3MediaWire
{
    public static bool Accepts(RemoteSupportV3Jpeg frame, long epoch, long sequence, bool displaySelection = false) =>
        frame.RouteEpoch == epoch && frame.Sequence == sequence &&
        (displaySelection ? frame.DisplayGeneration > 0 && ValidTopology(frame) :
            frame.DisplayGeneration == 1 && frame.DisplayTopology is null) &&
        frame.CapturedUnixMs > 0 && RemoteSupportV3Protocol.ValidDimensions(frame.Width, frame.Height) &&
        BaselineJpegMatches(frame.Jpeg.Memory, frame.Width, frame.Height);

    private static bool ValidTopology(RemoteSupportV3Jpeg frame)
    {
        if (frame.DisplayTopology is not { } topology || topology.Displays.Count is <= 0 or > RemoteSupportV3Protocol.MaximumDisplays ||
            topology.CalculateSize() > RemoteSupportV3Protocol.MaximumDisplayTopologyBytes) return false;
        uint ids = 0;
        var primary = false;
        var active = false;
        foreach (var display in topology.Displays)
        {
            if (display.Id is <= 0 or > RemoteSupportV3Protocol.MaximumDisplays ||
                display.Width is <= 0 or > RemoteSupportV3Protocol.MaximumPhysicalDisplayDimension ||
                display.Height is <= 0 or > RemoteSupportV3Protocol.MaximumPhysicalDisplayDimension) return false;
            var mask = 1u << (int)display.Id;
            if ((ids & mask) != 0 || primary && display.Primary) return false;
            ids |= mask;
            primary |= display.Primary;
            if (display.Id == topology.ActiveId) active = frame.Width <= display.Width && frame.Height <= display.Height;
        }
        return active;
    }

    public static byte[] TopologyMessage(long generation, RemoteSupportV3DisplayTopology topology)
    {
        const int headerLength = 17;
        const int displayLength = 9;
        var message = new byte[headerLength + displayLength * topology.Displays.Count];
        "NRM3"u8.CopyTo(message);
        BinaryPrimitives.WriteInt64LittleEndian(message.AsSpan(4), generation);
        BinaryPrimitives.WriteUInt32LittleEndian(message.AsSpan(12), topology.ActiveId);
        message[16] = (byte)topology.Displays.Count;
        for (var index = 0; index < topology.Displays.Count; index++)
        {
            var display = topology.Displays[index];
            var record = message.AsSpan(headerLength + index * displayLength, displayLength);
            BinaryPrimitives.WriteUInt32LittleEndian(record, display.Id);
            BinaryPrimitives.WriteUInt16LittleEndian(record[4..], (ushort)display.Width);
            BinaryPrimitives.WriteUInt16LittleEndian(record[6..], (ushort)display.Height);
            record[8] = display.Primary ? (byte)1 : (byte)0;
        }
        return message;
    }

    public static byte[] Header(RemoteSupportV3Jpeg frame, long challenge)
    {
        var header = new byte[RemoteSupportV3Protocol.FrameHeaderBytes];
        "NRS3"u8.CopyTo(header);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(4), frame.Width);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(8), frame.Height);
        BinaryPrimitives.WriteInt64LittleEndian(header.AsSpan(12), frame.Sequence);
        BinaryPrimitives.WriteInt64LittleEndian(header.AsSpan(20), frame.RouteEpoch);
        BinaryPrimitives.WriteInt64LittleEndian(header.AsSpan(28), frame.DisplayGeneration);
        BinaryPrimitives.WriteInt64LittleEndian(header.AsSpan(36), frame.CapturedUnixMs);
        BinaryPrimitives.WriteInt64LittleEndian(header.AsSpan(44), challenge);
        return header;
    }

    public static bool IsRenderAck(ReadOnlyMemory<byte> message, long epoch, long sequence, long challenge) =>
        message.Length == RemoteSupportV3Protocol.AckBytes && message.Span[..4].SequenceEqual("NRA3"u8) &&
        BinaryPrimitives.ReadInt64LittleEndian(message.Span[4..]) == epoch &&
        BinaryPrimitives.ReadInt64LittleEndian(message.Span[12..]) == sequence &&
        BinaryPrimitives.ReadInt64LittleEndian(message.Span[20..]) == challenge;

    public static async Task ReadExactlyOneBinaryMessageAsync(WebSocket socket, Memory<byte> message, CancellationToken ct)
    {
        if (await ReadViewerMessageAsync(socket, message, ct).ConfigureAwait(false) != message.Length)
            throw new IOException("The viewer sent an incorrectly sized control message.");
    }

    internal static async Task<int> ReadViewerMessageAsync(WebSocket socket, Memory<byte> message, CancellationToken ct)
    {
        var offset = 0;
        while (offset < message.Length)
        {
            var result = await socket.ReceiveAsync(message[offset..], ct).ConfigureAwait(false);
            if (result.MessageType == WebSocketMessageType.Close) return 0;
            if (result.MessageType != WebSocketMessageType.Binary || result.Count <= 0)
                throw new IOException("The viewer sent an invalid control message.");
            offset += result.Count;
            if (result.EndOfMessage) return offset;
        }
        throw new IOException("The viewer sent an oversized control message.");
    }

    // The Windows baseline produces one sequential JPEG scan. Validate its
    // coded dimensions before forwarding it to the browser's decoder.
    private static bool BaselineJpegMatches(ReadOnlyMemory<byte> encoded, uint width, uint height)
    {
        var jpeg = encoded.Span;
        if (jpeg.Length is < 16 or > RemoteSupportV3Protocol.MaximumFrameBytes ||
            jpeg[0] != 0xff || jpeg[1] != 0xd8 || jpeg[^2] != 0xff || jpeg[^1] != 0xd9) return false;

        var hasFrame = false;
        var offset = 2;
        while (offset < jpeg.Length - 4)
        {
            if (jpeg[offset++] != 0xff) return false;
            while (offset < jpeg.Length - 3 && jpeg[offset] == 0xff) offset++;
            var marker = jpeg[offset++];
            if (offset + 2 > jpeg.Length) return false;
            var size = BinaryPrimitives.ReadUInt16BigEndian(jpeg[offset..]);
            if (size < 2 || offset + size > jpeg.Length - 2) return false;
            var segment = jpeg.Slice(offset + 2, size - 2);

            switch (marker)
            {
                case 0xc0: // Sequential baseline start of frame
                    if (hasFrame || segment.Length != 15 || segment[0] != 8 || segment[5] != 3 ||
                        BinaryPrimitives.ReadUInt16BigEndian(segment[1..]) != height ||
                        BinaryPrimitives.ReadUInt16BigEndian(segment[3..]) != width) return false;
                    hasFrame = true;
                    break;
                case 0xda: // One interleaved scan, with no subsequent frame or scan metadata
                    return hasFrame && segment.Length == 10 && segment[0] == 3 && HasSingleScan(jpeg[(offset + size)..]);
                case 0xc4 or 0xdb or 0xdd or 0xfe:
                case >= 0xe0 and <= 0xef:
                    break;
                default:
                    return false;
            }
            offset += size;
        }
        return false;
    }

    private static bool HasSingleScan(ReadOnlySpan<byte> data)
    {
        for (var i = 0; i < data.Length - 1; i++)
        {
            if (data[i] != 0xff) continue;
            var marker = data[++i];
            if (marker == 0xd9) return i == data.Length - 1;
            if (marker is not 0 and not (>= 0xd0 and <= 0xd7)) return false;
        }
        return false;
    }
}
