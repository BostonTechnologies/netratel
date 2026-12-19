using System.Buffers.Binary;
using Akka.Actor;
using Akka.Streams;
using NetRatel.Akka.RemoteSupport;
using NetRatel.API.Services.RemoteSupport;
using NetRatel.Application.RemoteSupport;
using NetRatel.Shared.Contracts.RemoteSupport;
using Xunit;

namespace NetRatel.Tests.API;

public sealed class RemoteSupportVoiceTests
{
    internal static byte[] Frame(long sequence, DateTimeOffset now)
    {
        var data = new byte[VoiceFrames.Size];
        BinaryPrimitives.WriteInt64LittleEndian(data.AsSpan(1), sequence);
        BinaryPrimitives.WriteInt64LittleEndian(data.AsSpan(9), now.ToUnixTimeMilliseconds());
        data[^1] = 42;
        return data;
    }

    [Fact]
    public void Voice_direction_and_consent_are_independent_of_control_and_do_not_survive_teardown()
    {
        var now = DateTimeOffset.UtcNow;
        Assert.False(VoiceFormat.Negotiate(VoiceFormat.Mono with { Version = 2 }));
        Assert.False(VoiceFormat.Negotiate(VoiceFormat.Mono with { Channels = 2 }));
        Assert.False(VoiceFormat.Negotiate(VoiceFormat.Mono with { Rate = 48000 }));
        foreach (var mode in Enum.GetValues<RemoteSupportV3AccessMode>())
        {
            var call = new VoiceSession(Guid.NewGuid(), mode, now, now.AddMinutes(5));
            Assert.False(call.Signal(VoiceSignal.Ready, now));
            Assert.False(call.Allows(VoiceDirection.ToWindows, now));
            Assert.Equal(mode != RemoteSupportV3AccessMode.ManagedDesktop, call.Signal(VoiceSignal.Accept, now));
            if (mode == RemoteSupportV3AccessMode.ManagedDesktop) continue;
            Assert.False(call.Signal(VoiceSignal.Accept, now));
            Assert.True(call.Signal(VoiceSignal.Ready, now));
            Assert.True(call.Allows(VoiceDirection.ToWindows, now));
            Assert.Equal(mode == RemoteSupportV3AccessMode.Attended, call.Allows(VoiceDirection.ToOperator, now));
            Assert.True(call.Signal(VoiceSignal.Mute, now));
            Assert.False(call.Allows(VoiceDirection.ToWindows, now));
            Assert.True(call.Signal(VoiceSignal.Resume, now));
            Assert.True(call.Signal(VoiceSignal.Fault, now));
            Assert.True(call.Signal(VoiceSignal.Stop, now));
            Assert.True(call.Signal(VoiceSignal.Stop, now));
            Assert.False(call.Signal(VoiceSignal.Ready, now));
        }
        var late = new VoiceSession(Guid.NewGuid(), RemoteSupportV3AccessMode.Attended, now, now.AddMinutes(5));
        Assert.False(late.Signal(VoiceSignal.Accept, now.AddSeconds(30)));
        Assert.Equal(VoiceState.Expired, late.State);
    }

    [Fact]
    public void An_owner_and_logon_bound_generation_cannot_migrate_or_be_replayed()
    {
        var now = DateTimeOffset.UtcNow;
        var owner = Guid.NewGuid();
        var session = new RemoteSupportV3Session(new(2, Guid.NewGuid(), Guid.NewGuid()), Guid.NewGuid(),
            new("test", "browser"), new(Guid.NewGuid(), 4), new(2, new string('A', 64), 1), "Test",
            RemoteSupportV3State.Viewing, 3, now, now, now.AddMinutes(5), now.AddSeconds(30),
            7, new(owner, 7, now.AddSeconds(10)));
        var shard = new RemoteSupportVoiceAuthority();
        var invite = new RemoteSupportVoiceChange(session.Key, Guid.NewGuid(), owner, 7, session.Operator,
            session.Agent, session.Target, Guid.NewGuid(), null);
        Assert.True(shard.Apply(session, invite, now));
        Assert.False(shard.Apply(session, invite, now));
        var answer = invite with { Signal = VoiceSignal.Accept };
        Assert.False(shard.Apply(session, answer with { Epoch = 6 }, now));
        Assert.False(shard.Apply(session, answer with { Generation = Guid.NewGuid() }, now));
        Assert.False(shard.Apply(session, answer with { Operator = new("other", "browser") }, now));
        Assert.False(shard.Apply(session, answer with { Target = answer.Target with { WindowsSessionId = 3 } }, now));
        Assert.False(new RemoteSupportVoiceAuthority().Apply(session, answer, now));
        Assert.True(shard.Apply(session, answer, now));
        Assert.False(shard.Apply(session, answer with { Signal = VoiceSignal.Ready }, now.AddSeconds(5)));
        Assert.Null(session.Controller);
    }

    [Fact]
    public void Frame_window_rejects_replays_malformed_mute_and_bursts_and_drops_old_packets()
    {
        var clock = new Clock();
        var gate = new VoiceFrames(clock);
        var now = clock.GetUtcNow();
        Assert.Throws<InvalidDataException>(() => gate.Admit(new byte[VoiceFrames.Size + 1]));
        Assert.True(gate.Admit(Frame(1, now)));
        Assert.Throws<InvalidDataException>(() => gate.Admit(Frame(1, now)));
        var bad = Frame(2, now);
        bad[0] = 1;
        Assert.Throws<InvalidDataException>(() => gate.Admit(bad));
        Assert.False(gate.Admit(Frame(3, now.AddSeconds(-1))));
        for (var i = 4; i <= 65; i++) Assert.True(gate.Admit(Frame(i, now)));
        Assert.Throws<InvalidDataException>(() => gate.Admit(Frame(66, now)));
        clock.Advance();
        Assert.True(gate.Admit(Frame(67, clock.GetUtcNow())));
    }

    [Fact]
    public async Task A_blocked_voice_sink_discards_old_frames_while_the_other_direction_progresses()
    {
        var ct = TestContext.Current.CancellationToken;
        using var system = ActorSystem.Create("voice-test");
        using var materializer = ActorMaterializer.Create(system, ActorMaterializerSettings.Create(system).WithInputBuffer(1, 1));
        var clock = new Clock();
        var slow = new Endpoint(clock, 50);
        var fast = new Endpoint(clock, 1);
        var pending = RemoteSupportVoiceRelay.PumpAsync(slow, slow, materializer, clock, ct);
        await slow.ReadAll.Task.WaitAsync(ct);
        fast.Release.SetResult();
        await RemoteSupportVoiceRelay.PumpAsync(fast, fast, materializer, clock, ct);
        slow.Release.SetResult();
        await pending;
        Assert.Equal([1L], fast.Delivered);
        Assert.InRange(slow.Delivered.Count, 1, VoiceFrames.QueueDepth + 1);
        Assert.Equal(50, slow.Delivered[^1]);
    }

    private sealed class Clock : TimeProvider
    {
        private long _ticks;
        public override DateTimeOffset GetUtcNow() => DateTimeOffset.UnixEpoch.AddDays(1).AddTicks(_ticks);
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => _ticks;
        public void Advance() => _ticks += TimeSpan.TicksPerSecond;
    }

    private sealed class Endpoint(TimeProvider clock, int count) : IVoiceSource, IVoiceSink
    {
        private int _sequence;
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ReadAll { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public List<long> Delivered { get; } = [];
        public ValueTask<byte[]?> ReadAsync(CancellationToken ct)
        {
            if (_sequence == count) ReadAll.SetResult();
            return ValueTask.FromResult<byte[]?>(_sequence == count ? null : Frame(++_sequence, clock.GetUtcNow()));
        }
        public async Task WriteAsync(ReadOnlyMemory<byte> packet, CancellationToken ct)
        {
            await Release.Task.WaitAsync(ct);
            Delivered.Add(BinaryPrimitives.ReadInt64LittleEndian(packet.Span[1..]));
        }
    }
}
