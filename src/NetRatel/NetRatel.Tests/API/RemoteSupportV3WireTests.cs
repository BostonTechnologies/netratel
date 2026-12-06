using System.Buffers.Binary;
using Google.Protobuf;
using Microsoft.AspNetCore.WebUtilities;
using NetRatel.AgentGateway.Contracts.V1;
using NetRatel.API.Services.RemoteSupport;
using NetRatel.Application.Presence;
using NetRatel.Application.RemoteSupport;
using NetRatel.Shared.Contracts.RemoteSupport;
using Xunit;

namespace NetRatel.Tests.API;

public sealed class RemoteSupportV3WireTests
{
    [Fact]
    public void ViewerTicketBelongsToExactLoginAndCanBeUsedOnlyOnce()
    {
        var clock = new ManualClock();
        var login = new RemoteSupportV3Operator("operator", "login-a");
        using var stopping = new CancellationTokenSource();
        using var view = CreateView(clock, login, stopping.Token);
        using var edge = view.Edge;

        Assert.Null(view.IssueViewerTicket(login with { LoginSession = "login-b" }, view.ViewerInstance));
        Assert.Null(view.IssueViewerTicket(login, Guid.NewGuid()));
        var replaced = Assert.IsType<RemoteSupportV3ViewerTicket>(view.IssueViewerTicket(login, view.ViewerInstance));
        var ticket = Assert.IsType<RemoteSupportV3ViewerTicket>(view.IssueViewerTicket(login, view.ViewerInstance));
        Assert.Null(view.AttachViewer(login, WebEncoders.Base64UrlDecode(replaced.Ticket)));
        var proof = WebEncoders.Base64UrlDecode(ticket.Ticket);
        Assert.Null(view.AttachViewer(login with { Subject = "other-operator" }, proof));
        using var attached = Assert.IsType<RemoteSupportV3ViewerAttachment>(view.AttachViewer(login, proof));
        Assert.Null(view.AttachViewer(login, proof));
        Assert.Null(view.IssueViewerTicket(login, view.ViewerInstance));

        stopping.Cancel();
        Assert.True(view.Token.IsCancellationRequested);
    }

    [Fact]
    public void ViewerTicketExpiresAndAgentMediaRequiresTheExactPresenceAndRoute()
    {
        var clock = new ManualClock();
        var login = new RemoteSupportV3Operator("operator", "login-a");
        using var stopping = new CancellationTokenSource();
        using var view = CreateView(clock, login, stopping.Token);
        using var edge = view.Edge;
        var expired = Assert.IsType<RemoteSupportV3ViewerTicket>(view.IssueViewerTicket(login, view.ViewerInstance));
        clock.Advance(TimeSpan.FromSeconds(16));
        Assert.Null(view.AttachViewer(login, WebEncoders.Base64UrlDecode(expired.Ticket)));

        var ticket = Assert.IsType<RemoteSupportV3ViewerTicket>(view.IssueViewerTicket(login, view.ViewerInstance));
        using var attached = Assert.IsType<RemoteSupportV3ViewerAttachment>(view.AttachViewer(login, WebEncoders.Base64UrlDecode(ticket.Ticket)));
        var snapshot = view.Session with { RouteEpoch = 1 };
        view.UpdateDeadline(snapshot);
        var grant = Assert.IsType<RemoteSupportV3MediaGrant>(view.IssueAgentGrant(attached, snapshot.RouteEpoch));
        var staleAgent = view.Session.Agent with { ConnectionEpoch = view.Session.Agent.ConnectionEpoch - 1 };
        Assert.Null(view.AttachMedia(staleAgent, grant));
        var wrongRoute = grant.Clone();
        wrongRoute.RouteEpoch++;
        Assert.Null(view.AttachMedia(view.Session.Agent, wrongRoute));
        Assert.Same(attached, view.AttachMedia(view.Session.Agent, grant));
        Assert.Null(view.AttachMedia(view.Session.Agent, grant));
        stopping.Cancel();
    }

    [Fact]
    public void SnapshotAdmissionChecksTheJpegDimensionsAndTheFencedCredit()
    {
        // Minimal sequential JPEG markers with three 8-bit components.
        // Browser decoding is exercised separately with a real JPEG.
        byte[] jpeg =
        [
            0xff, 0xd8,
            0xff, 0xc0, 0x00, 0x11, 0x08, 0x00, 0x10, 0x00, 0x20, 0x03,
            0x01, 0x11, 0x00, 0x02, 0x11, 0x01, 0x03, 0x11, 0x01,
            0xff, 0xda, 0x00, 0x0c, 0x03, 0x01, 0x00, 0x02, 0x11, 0x03, 0x11, 0x00, 0x3f, 0x00,
            0x16, 0xff, 0x00, 0xff, 0xd9
        ];
        var valid = new RemoteSupportV3Jpeg
        {
            RouteEpoch = 7, Sequence = 3, DisplayGeneration = 1, CapturedUnixMs = 1, Width = 32, Height = 16,
            Jpeg = ByteString.CopyFrom(jpeg)
        };
        Assert.True(RemoteSupportV3MediaWire.Accepts(valid, 7, 3));
        Assert.False(RemoteSupportV3MediaWire.Accepts(valid, 6, 3));
        Assert.False(RemoteSupportV3MediaWire.Accepts(valid, 7, 2));

        var oversized = valid.Clone();
        oversized.Width = 1921;
        Assert.False(RemoteSupportV3MediaWire.Accepts(oversized, 7, 3));
        var forged = valid.Clone();
        jpeg[9] = 0x30;
        forged.Jpeg = ByteString.CopyFrom(jpeg);
        Assert.False(RemoteSupportV3MediaWire.Accepts(forged, 7, 3));

        valid.DisplayGeneration = 2;
        valid.DisplayTopology = Topology(active: 2);
        Assert.False(RemoteSupportV3MediaWire.Accepts(valid, 7, 3));
        Assert.True(RemoteSupportV3MediaWire.Accepts(valid, 7, 3, displaySelection: true));
        valid.DisplayTopology.Displays[1].Id = 1;
        Assert.False(RemoteSupportV3MediaWire.Accepts(valid, 7, 3, displaySelection: true));
    }

    [Fact]
    public void RenderAcknowledgementRequiresTheDeliveredFrameChallenge()
    {
        var message = new byte[RemoteSupportV3Protocol.AckBytes];
        "NRA3"u8.CopyTo(message);
        BinaryPrimitives.WriteInt64LittleEndian(message.AsSpan(4), 7);
        BinaryPrimitives.WriteInt64LittleEndian(message.AsSpan(12), 3);
        BinaryPrimitives.WriteInt64LittleEndian(message.AsSpan(20), 20);
        Assert.True(RemoteSupportV3MediaWire.IsRenderAck(message, 7, 3, 20));
        Assert.False(RemoteSupportV3MediaWire.IsRenderAck(message, 7, 3, 21));
        Assert.False(RemoteSupportV3MediaWire.IsRenderAck(message, 7, 4, 20));
        Assert.False(RemoteSupportV3MediaWire.IsRenderAck(message[..20], 7, 3, 20));
    }

    [Fact]
    public void InputSequenceRequiresActivationAfterPauseAndRejectsReplayedPackets()
    {
        var gate = new RemoteSupportV3InputSequence();
        var activate = new RemoteSupportV3Input(1, 4, 1, 0, 0, 0, 0, RemoteSupportV3InputKind.Activate);
        var key = new RemoteSupportV3Input(2, 4, 1, 0, 0, 0, 0x1e, RemoteSupportV3InputKind.KeyDown);
        Assert.False(gate.TryAdvance(key with { Sequence = 1 }));
        Assert.True(gate.TryAdvance(activate));
        Assert.Equal(RemoteSupportV3ControlProtocol.InputTimeout, gate.ReadTimeout);
        Assert.True(gate.TryAdvance(key));
        Assert.False(gate.TryAdvance(key));
        Assert.True(gate.TryAdvance(new(3, 0, 0, 0, 0, 0, 0, RemoteSupportV3InputKind.Pause)));
        Assert.False(gate.TryAdvance(key with { Sequence = 4 }));
        Assert.True(gate.TryAdvance(activate with { Sequence = 4, RenderedSequence = 5 }));
        Assert.True(gate.TryAdvance(key with { Sequence = 5, RenderedSequence = 5 }));
    }

    [Fact]
    public void QualitySelectionRequiresNegotiationAndRejectsUnknownProfiles()
    {
        var flow = new RemoteSupportV3ViewerFlow();
        var request = "NRQ3\u0001"u8.ToArray();
        Assert.Null(flow.Quality);
        Assert.Throws<IOException>(() => flow.Receive(request));
        flow.EnableQualitySelection();
        Assert.Equal(RemoteSupportV3Quality.Automatic, flow.Quality);
        flow.Receive(request);
        Assert.Equal(RemoteSupportV3Quality.LowBandwidth, flow.Quality);
        request[4] = 4;
        Assert.Throws<IOException>(() => flow.Receive(request));
        Assert.Equal(RemoteSupportV3Quality.LowBandwidth, flow.Quality);
    }

    [Fact]
    public void AutomaticQualityLowersQuicklyAndRequiresSustainedHeadroomToRecover()
    {
        var quality = new RemoteSupportV3AdaptiveQuality();
        quality.Observe(400, 200_000);
        Assert.Equal(RemoteSupportV3Quality.Balanced, quality.Current);
        quality.Observe(400, 200_000);
        Assert.Equal(RemoteSupportV3Quality.LowBandwidth, quality.Current);
        for (var frame = 0; frame < 5; frame++) quality.Observe(100, 20_000);
        Assert.Equal(RemoteSupportV3Quality.LowBandwidth, quality.Current);
        quality.Observe(100, 20_000);
        Assert.Equal(RemoteSupportV3Quality.Balanced, quality.Current);
    }

    [Fact]
    public async Task PauseAbandonsThePendingFrameUntilASeparateResumeGeneration()
    {
        var ct = TestContext.Current.CancellationToken;
        var flow = new RemoteSupportV3ViewerFlow();
        Assert.Equal(0L, await flow.WaitForDemandAsync(ct));
        var abandoned = flow.ExpectRender(0, 7, 1, 20)!;
        var pause = RemoteSupportV3ViewerFlow.ResumeMessage(1);
        "NRP3"u8.CopyTo(pause);
        flow.Receive(pause);
        Assert.False(await abandoned);
        var hidden = flow.WaitForDemandAsync(ct);
        Assert.False(hidden.IsCompleted);
        Assert.Null(flow.ExpectRender(0, 7, 2, 21));

        flow.Receive(RemoteSupportV3ViewerFlow.ResumeMessage(2));
        Assert.Equal(2L, await hidden);
        Assert.Null(flow.ExpectRender(0, 7, 2, 21));
        var pending = flow.ExpectRender(2, 7, 2, 21)!;
        var ack = new byte[RemoteSupportV3Protocol.AckBytes];
        "NRA3"u8.CopyTo(ack);
        BinaryPrimitives.WriteInt64LittleEndian(ack.AsSpan(4), 7);
        BinaryPrimitives.WriteInt64LittleEndian(ack.AsSpan(12), 1);
        BinaryPrimitives.WriteInt64LittleEndian(ack.AsSpan(20), 20);
        Assert.Throws<IOException>(() => flow.Receive(ack));
        Assert.False(pending.IsCompleted);
        BinaryPrimitives.WriteInt64LittleEndian(ack.AsSpan(12), 2);
        BinaryPrimitives.WriteInt64LittleEndian(ack.AsSpan(20), 21);
        flow.Receive(ack);
        Assert.True(await pending);
    }

    [Fact]
    public async Task DisplayChangeRequiresFreshRenderAndRejectsPriorDisplayInput()
    {
        var flow = new RemoteSupportV3ViewerFlow();
        flow.ObserveTopology(1, Topology(active: 1));
        var first = flow.ExpectRender(0, 7, 1, 21, 1)!;
        var ack = new byte[RemoteSupportV3Protocol.AckBytes];
        "NRA3"u8.CopyTo(ack);
        BinaryPrimitives.WriteInt64LittleEndian(ack.AsSpan(4), 7);
        BinaryPrimitives.WriteInt64LittleEndian(ack.AsSpan(12), 1);
        BinaryPrimitives.WriteInt64LittleEndian(ack.AsSpan(20), 21);
        flow.Receive(ack);
        Assert.True(await first);
        var input = new RemoteSupportV3Input(1, 1, 1, 0, 0, 0, 0, RemoteSupportV3InputKind.Move);
        Assert.True(flow.AllowsInput(input));
        var pending = flow.ExpectRender(0, 7, 2, 22, 1)!;
        var selection = new byte[24];
        "NRL3"u8.CopyTo(selection);
        BinaryPrimitives.WriteInt64LittleEndian(selection.AsSpan(4), 1);
        BinaryPrimitives.WriteInt64LittleEndian(selection.AsSpan(12), 1);
        BinaryPrimitives.WriteUInt32LittleEndian(selection.AsSpan(20), 2);
        flow.Receive(selection);
        Assert.False(await pending);
        Assert.False(flow.AllowsInput(input));
        Assert.Equal(new RemoteSupportV3DisplaySelection { Generation = 1, Id = 2 }, flow.TakeDisplaySelection(1));
        Assert.Equal(0u, flow.TakeDisplaySelection(1).Id);

        flow.ObserveTopology(2, Topology(active: 2));
        var switched = flow.ExpectRender(1, 7, 3, 23, 2)!;
        var updated = input with { RenderedSequence = 3, DisplayGeneration = 2 };
        Assert.False(flow.AllowsInput(updated));
        Assert.Throws<IOException>(() => flow.Receive(ack));
        BinaryPrimitives.WriteInt64LittleEndian(ack.AsSpan(12), 3);
        BinaryPrimitives.WriteInt64LittleEndian(ack.AsSpan(20), 23);
        flow.Receive(ack);
        Assert.True(await switched);
        Assert.True(flow.AllowsInput(updated));
        Assert.False(flow.AllowsInput(input));
    }

    private static RemoteSupportV3DisplayTopology Topology(uint active) => new()
    {
        ActiveId = active,
        Displays =
        {
            new RemoteSupportV3Display { Id = 1, Primary = true, Width = 1920, Height = 1080 },
            new RemoteSupportV3Display { Id = 2, Width = 1440, Height = 2560 }
        }
    };

    private static RemoteSupportV3LocalView CreateView(ManualClock clock, RemoteSupportV3Operator login, CancellationToken ct)
    {
        var key = new RemoteSupportSessionKey(5, Guid.NewGuid(), Guid.NewGuid());
        var owner = new RemoteSupportV3Agent(Guid.NewGuid(), 2);
        var now = clock.GetUtcNow();
        var session = new RemoteSupportV3Session(key, Guid.NewGuid(), login, owner,
            new(1, new string('A', 64), 1), "Synthetic test", RemoteSupportV3State.AwaitingConsent,
            2, now, now, now.AddMinutes(30), now.AddMinutes(1));
        return new(session, new(new ClientKey(key.TenantId, key.AgentId), owner, ct), new(), Guid.NewGuid(), clock);
    }

    private sealed class ManualClock : TimeProvider
    {
        private long _ticks;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => _ticks;
        public void Advance(TimeSpan duration) => _ticks += duration.Ticks;
    }
}
