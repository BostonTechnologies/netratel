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
        var view = CreateView(clock, login, stopping.Token);

        Assert.Null(view.IssueViewerTicket(login with { LoginSession = "login-b" }));
        var replaced = Assert.IsType<RemoteSupportV3ViewerTicket>(view.IssueViewerTicket(login));
        var ticket = Assert.IsType<RemoteSupportV3ViewerTicket>(view.IssueViewerTicket(login));
        Assert.False(view.AttachViewer(login, WebEncoders.Base64UrlDecode(replaced.Ticket)));
        var proof = WebEncoders.Base64UrlDecode(ticket.Ticket);
        Assert.False(view.AttachViewer(login with { Subject = "other-operator" }, proof));
        Assert.True(view.AttachViewer(login, proof));
        Assert.False(view.AttachViewer(login, proof));
        Assert.Null(view.IssueViewerTicket(login));

        stopping.Cancel();
        Assert.True(view.Token.IsCancellationRequested);
    }

    [Fact]
    public void ViewerTicketExpiresAndAgentMediaRequiresTheExactPresenceAndRoute()
    {
        var clock = new ManualClock();
        var login = new RemoteSupportV3Operator("operator", "login-a");
        using var stopping = new CancellationTokenSource();
        var view = CreateView(clock, login, stopping.Token);
        var expired = Assert.IsType<RemoteSupportV3ViewerTicket>(view.IssueViewerTicket(login));
        clock.Advance(TimeSpan.FromSeconds(16));
        Assert.False(view.AttachViewer(login, WebEncoders.Base64UrlDecode(expired.Ticket)));

        var ticket = Assert.IsType<RemoteSupportV3ViewerTicket>(view.IssueViewerTicket(login));
        Assert.True(view.AttachViewer(login, WebEncoders.Base64UrlDecode(ticket.Ticket)));
        var snapshot = view.Session with { RouteEpoch = 1 };
        view.SetRoute(snapshot);
        var grant = view.IssueAgentGrant(snapshot.RouteEpoch);
        var connection = new RemoteSupportV3AgentMediaConnection(null!, null!, stopping.Token);
        var staleAgent = view.Session.Agent with { ConnectionEpoch = view.Session.Agent.ConnectionEpoch - 1 };
        Assert.False(view.AttachMedia(staleAgent, grant, connection));
        var wrongRoute = grant.Clone();
        wrongRoute.RouteEpoch++;
        Assert.False(view.AttachMedia(view.Session.Agent, wrongRoute, connection));
        Assert.True(view.AttachMedia(view.Session.Agent, grant, connection));
        Assert.False(view.AttachMedia(view.Session.Agent, grant, connection));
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

    private static RemoteSupportV3LocalView CreateView(ManualClock clock, RemoteSupportV3Operator login, CancellationToken ct)
    {
        var key = new RemoteSupportSessionKey(5, Guid.NewGuid(), Guid.NewGuid());
        var owner = new RemoteSupportV3Agent(Guid.NewGuid(), 2);
        var now = clock.GetUtcNow();
        var session = new RemoteSupportV3Session(key, Guid.NewGuid(), login, owner,
            new(1, new string('A', 64), 1), "Synthetic test", RemoteSupportV3State.AwaitingConsent,
            2, now, now, now.AddMinutes(30), now.AddMinutes(1));
        return new(session, new(new ClientKey(key.TenantId, key.AgentId), owner, ct), new(), clock);
    }

    private sealed class ManualClock : TimeProvider
    {
        private long _ticks;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => _ticks;
        public void Advance(TimeSpan duration) => _ticks += duration.Ticks;
    }
}
