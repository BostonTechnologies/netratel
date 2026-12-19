using System.Buffers.Binary;
using System.Text;
using NetRatel.API.Services.RemoteSupport;
using NetRatel.Shared.Contracts.RemoteSupport;
using Xunit;

namespace NetRatel.Tests.API;

public sealed class RemoteSupportPasteTests
{
    [Fact]
    public void Text_is_strict_bounded_and_normalized_only_for_windows()
    {
        Assert.Equal("café\t🌐\r\na\r\nb\r\n", RemoteSupportPaste.WindowsText("café\t🌐\ra\nb\r\n"u8));
        Assert.True(RemoteSupportPaste.ValidText(Encoding.UTF8.GetBytes(new string('é', 32768))));
        Assert.False(RemoteSupportPaste.ValidText(Encoding.UTF8.GetBytes(new string('é', 32769))));
        Assert.False(RemoteSupportPaste.ValidText("x\0y"u8));
        Assert.False(RemoteSupportPaste.ValidText([0xED, 0xA0, 0x80]));
        Assert.False(RemoteSupportPaste.ValidText([0xC1, 0x81]));
    }

    [Fact]
    public void Native_request_must_be_complete_fresh_and_in_sequence_on_the_current_active_controller()
    {
        var packet = new byte[46];
        var now = DateTimeOffset.UnixEpoch.AddHours(1);
        packet[0] = 2;
        packet[8] = packet[16] = packet[24] = packet[34] = 1;
        packet[36] = (byte)RemoteSupportV3InputKind.Paste;
        BinaryPrimitives.WriteInt64LittleEndian(packet.AsSpan(37), now.ToUnixTimeMilliseconds());
        packet[45] = 65;
        Assert.False(RemoteSupportPaste.Read(packet.AsSpan(0, 45), now, out _));
        Assert.False(RemoteSupportPaste.Read(packet, now.AddSeconds(4), out _));
        Assert.True(RemoteSupportPaste.Read(packet, now, out var input));
        var sequence = new RemoteSupportV3InputSequence();
        Assert.False(sequence.TryAdvance(input));
        Assert.True(sequence.TryAdvance(new(1, 1, 1, 0, 0, 0, 0, RemoteSupportV3InputKind.Activate)));
        Assert.True(sequence.TryAdvance(input));
        Assert.False(sequence.TryAdvance(input));
        Assert.True(sequence.TryAdvance(new(3, 0, 0, 0, 0, 0, 0, RemoteSupportV3InputKind.Pause)));
        Assert.False(sequence.TryAdvance(input with { Sequence = 4 }));
    }

    internal static byte[] Packet(int id, DateTimeOffset now)
    {
        var packet = new byte[18];
        "NRP1"u8.CopyTo(packet);
        BinaryPrimitives.WriteInt32LittleEndian(packet.AsSpan(4), id);
        BinaryPrimitives.WriteInt64LittleEndian(packet.AsSpan(8), now.ToUnixTimeMilliseconds());
        packet[16] = 1;
        packet[17] = 65;
        return packet;
    }

    [Fact]
    public async Task Revocation_during_a_fragmented_transfer_prevents_publication()
    {
        using var provider = new MemoryStream();
        var streams = new WindowsDesktopStreams(TimeProvider.System, _ => provider.Length == 0
            ? Task.CompletedTask : throw new UnauthorizedAccessException(), _ => { }) { Paste = true };
        streams.Displayed();
        var packet = new byte[17 + RemoteSupportPaste.MaximumBytes];
        Packet(1, DateTimeOffset.UtcNow).CopyTo(packet, 0);
        packet.AsSpan(17).Fill((byte)'A');
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            streams.BinaryAsync(packet, provider, TestContext.Current.CancellationToken));
        var commands = Encoding.ASCII.GetString(provider.ToArray());
        Assert.True(commands.Split("4.blob,").Length > 2);
        Assert.DoesNotContain("3.end,", commands);
        Assert.DoesNotContain("3.key,", commands);
    }

    [Fact]
    public async Task Windows_requires_a_matching_format_response_and_fresh_permission_for_one_chord()
    {
        var ct = TestContext.Current.CancellationToken;
        var revoked = false;
        var streams = new WindowsDesktopStreams(TimeProvider.System, _ => revoked ?
            throw new UnauthorizedAccessException() : Task.CompletedTask, _ => { });
        using var provider = new MemoryStream();
        var packet = Packet(7, DateTimeOffset.UtcNow);
        streams.Displayed();
        await Assert.ThrowsAsync<InvalidDataException>(() => streams.BinaryAsync(packet, provider, ct));
        streams.Paste = true;
        await streams.BinaryAsync(packet, provider, ct);
        Assert.Contains("9.clipboard,1.1", Encoding.ASCII.GetString(provider.ToArray()));
        var length = provider.Length;
        streams.TrackDisplay(["img", "1", "0"]);
        Assert.True(streams.DisplayAck(1));
        Assert.Null(streams.ProviderAck(["ack", "2", "CLIPRDR", "0"]));
        Assert.Null(streams.ProviderAck(["ack", "1", "OK", "0"]));
        await streams.CommitAsync(7, provider, ct);
        Assert.Equal(length, provider.Length);
        Assert.Equal("paste_ready", streams.ProviderAck(["ack", "1", "CLIPRDR", "0"])![1]);
        Assert.Null(streams.ProviderAck(["ack", "1", "CLIPRDR", "0"]));
        revoked = true;
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => streams.CommitAsync(7, provider, ct));
        Assert.Equal(length, provider.Length);
        revoked = false;
        await streams.CommitAsync(7, provider, ct);
        Assert.True(provider.Length > length);
        length = provider.Length;
        await streams.CommitAsync(7, provider, ct);
        Assert.Equal(length, provider.Length);
    }
}
