using System.Text;
using NetRatel.API.Services.RemoteSupport;
using NetRatel.Shared.Contracts.RemoteSupport;
using Xunit;

namespace NetRatel.Tests.API;

public sealed class WindowsMicrophoneTests
{
    [Theory]
    [InlineData(false, false, false)]
    [InlineData(false, false, true)]
    [InlineData(false, true, true)]
    [InlineData(true, false, true)]
    [InlineData(true, true, true)]
    [InlineData(true, true, false)]
    public async Task Only_authorized_supported_redirections_are_negotiated(bool paste, bool mic, bool compatible)
    {
        var ct = TestContext.Current.CancellationToken;
        string[] keys = ["hostname", "port", "username", "password", "security", "cert-fingerprints", "disable-copy",
            "disable-audio", "disable-download", "disable-upload", "enable-drive", "ignore-cert", "disable-auth"];
        if (compatible) keys = [.. keys, "disable-paste", "enable-audio-input"];
        using var host = new Provider(GuacamoleSession.Encode(["args", "VERSION_1_5_0", .. keys]) +
            GuacamoleSession.Encode("ready", "synthetic"));
        var extensions = new WindowsDesktopStreams(TimeProvider.System, _ => Task.CompletedTask, _ => { })
            { Paste = paste, Microphone = mic };
        var login = new GuacamoleSession.Login { Username = "test", Password = "test" };
        using var session = await GuacamoleSession.ConnectAsync(host, 1, new string('A', 64), login, ct, extensions: extensions);
        Assert.Null(login.Password);
        Assert.Equal(paste && compatible, extensions.Paste);
        Assert.Equal(mic && compatible, extensions.Microphone);
        using var outbound = new StreamReader(new MemoryStream(host.Handshake));
        string[] values;
        do { values = await GuacamoleSession.InstructionAsync(outbound, ct); } while (values[0] != "connect");
        var settings = keys.Zip(values.Skip(2)).ToDictionary(x => x.First, x => x.Second);
        Assert.Equal("nla", settings["security"]);
        Assert.Equal("sha256:" + new string('A', 64), settings["cert-fingerprints"]);
        foreach (var key in new[] { "disable-audio", "disable-copy", "disable-download", "disable-upload" })
            Assert.Equal("true", settings[key]);
        Assert.Equal("false", settings["ignore-cert"]);
        Assert.Equal("false", settings["disable-auth"]);
        Assert.Empty(settings["enable-drive"]);
        if (!compatible) return;
        Assert.Equal(paste ? "false" : "true", settings["disable-paste"]);
        Assert.Equal(mic ? "true" : "false", settings["enable-audio-input"]);
    }

    [Fact]
    public async Task Clipboard_display_and_audio_acks_are_isolated_across_mute_restart_and_revocation()
    {
        var ct = TestContext.Current.CancellationToken;
        var clock = new Clock();
        var revoked = false;
        var streams = new WindowsDesktopStreams(clock, _ => Task.CompletedTask, _ => { },
            _ => revoked ? throw new UnauthorizedAccessException() : Task.CompletedTask);
        using var host = new MemoryStream();
        streams.Displayed();
        await Assert.ThrowsAsync<InvalidDataException>(() => streams.MicrophoneAsync(1, 1, host, ct));
        streams.Microphone = streams.Paste = true;
        await streams.MicrophoneAsync(1, 1, host, ct);
        Assert.Null(streams.ProviderAck(["ack", "1", "PCM", "0"]));
        var answer = streams.ProviderAck(["ack", "1", "OK", "0"])!;
        Assert.Equal("mic_ready", answer[1]);
        var chunk = Chunk(answer[3], 1, clock.GetUtcNow());
        await streams.BinaryAsync(chunk, host, ct);
        await Assert.ThrowsAsync<InvalidDataException>(() => streams.BinaryAsync(chunk, host, ct));
        await Assert.ThrowsAsync<InvalidDataException>(() => streams.BinaryAsync(chunk[..^1], host, ct));
        await streams.BinaryAsync(RemoteSupportPasteTests.Packet(1, clock.GetUtcNow()), host, ct);
        streams.TrackDisplay(["img", "1", "0"]);
        Assert.True(streams.DisplayAck(1));
        streams.TrackDisplay(["end", "1"]);
        Assert.True(streams.DisplayAck(1));
        Assert.Null(streams.ProviderAck(["ack", "1", "CLIPRDR", "0"]));
        Assert.Null(streams.ProviderAck(["ack", "2", "PCM", "0"]));
        Assert.Equal("paste_ready", streams.ProviderAck(["ack", "2", "CLIPRDR", "0"])![1]);
        Assert.Equal("mic_ack", streams.ProviderAck(["ack", "1", "PCM", "0"])![1]);
        Assert.Null(streams.ProviderAck(["ack", "1", "PCM", "0"]));
        await streams.CommitAsync(1, host, ct);
        await streams.MicrophoneAsync(2, 1, host, ct);
        Assert.Contains("3.end,1.1;", Encoding.ASCII.GetString(host.ToArray()));
        await streams.MicrophoneAsync(1, 2, host, ct);
        Assert.Null(streams.ProviderAck(["ack", "1", "OK", "0"]));
        var next = streams.ProviderAck(["ack", "3", "OK", "0"])![3];
        Assert.NotEqual(answer[3], next);
        await Assert.ThrowsAsync<InvalidDataException>(() => streams.BinaryAsync(chunk, host, ct));
        var size = host.Length;
        await streams.BinaryAsync(Chunk(next, 1, clock.GetUtcNow().AddSeconds(-1)), host, ct);
        Assert.Equal(size, host.Length);
        revoked = true;
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => streams.BinaryAsync(Chunk(next, 2, clock.GetUtcNow()), host, ct));
        Assert.Equal(size, host.Length);
        await streams.MicrophoneAsync(0, 2, host, ct);
        size = host.Length;
        await streams.MicrophoneAsync(0, 2, host, ct);
        Assert.Equal(size, host.Length);
    }

    [Fact]
    public async Task Unacknowledged_chunks_and_interrupted_streams_are_bounded()
    {
        var ct = TestContext.Current.CancellationToken;
        var clock = new Clock();
        var streams = new WindowsDesktopStreams(clock, _ => Task.CompletedTask, _ => { }, _ => Task.CompletedTask)
            { Microphone = true };
        using var host = new MemoryStream();
        streams.Displayed();
        await streams.MicrophoneAsync(1, 1, host, ct);
        var generation = streams.ProviderAck(["ack", "1", "OK", "0"])![3];
        for (var i = 1; i <= 6; i++) await streams.BinaryAsync(Chunk(generation, i, clock.GetUtcNow()), host, ct);
        await Assert.ThrowsAsync<InvalidDataException>(() => streams.BinaryAsync(Chunk(generation, 7, clock.GetUtcNow()), host, ct));
        clock.Seconds = 5;
        Assert.False(streams.MicrophoneCurrent());
    }

    private static byte[] Chunk(string generation, int sequence, DateTimeOffset now) =>
        [.. "NRM1"u8, .. Convert.FromHexString(generation), .. RemoteSupportVoiceTests.Frame(sequence, now)];

    private sealed class Clock : TimeProvider
    {
        public int Seconds { get; set; }
        public override DateTimeOffset GetUtcNow() => DateTimeOffset.UnixEpoch.AddDays(1).AddSeconds(Seconds);
        public override long TimestampFrequency => 1;
        public override long GetTimestamp() => Seconds;
    }

    private sealed class Provider(string response) : MemoryStream(Encoding.UTF8.GetBytes(response))
    {
        public byte[] Handshake { get; private set; } = [];
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            Handshake = buffer.ToArray();
            return ValueTask.CompletedTask;
        }
    }
}
