using System.Security.Claims;
using System.Net;
using System.Net.Sockets;
using Akka.Actor;
using Grpc.Core;
using Grpc.Net.Client;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NetRatel.AgentGateway.Contracts.V1;
using NetRatel.Application.Presence;
using NetRatel.Application.RemoteSupport;
using NetRatel.Shared.Contracts.RemoteSupport;
using NetRatel.API.Services.RemoteSupport;
using NetRatel.API.Security.Local;
using Xunit;

namespace NetRatel.Tests.API;

public sealed class WindowsProviderTests
{
    [Theory]
    [InlineData(true, false, 30, true)]
    [InlineData(true, false, 360, false)]
    [InlineData(false, false, 30, false)]
    [InlineData(false, true, 30, true)]
    [InlineData(false, true, 360, false)]
    public void Local_freshness_and_oidc_mfa_are_checked_independently(bool local, bool mfa, int age, bool allowed)
    {
        var now = DateTimeOffset.UtcNow;
        var timestamp = now.ToUnixTimeSeconds() - age;
        var identity = new ClaimsIdentity(local ? LocalAuthenticationOptions.Scheme : "Oidc");
        identity.AddClaim(new Claim("auth_time", timestamp.ToString(System.Globalization.CultureInfo.InvariantCulture)));
        if (mfa) identity.AddClaim(new Claim("amr", "mfa"));
        var login = new RemoteSupportV3Login(new("fixture", "session"), new(identity), now.AddHours(1))
            { LocalSignInTime = local ? timestamp : null };
        Assert.Equal(allowed, RemoteSupportV3Admission.HasManagedStepUp(login, TimeProvider.System));
    }

    [Fact]
    public async Task Setup_deadline_stops_a_silent_provider_but_preserves_a_live_desktop()
    {
        var idle = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var setup = new CancellationTokenSource();
        var silent = WindowsDesktopRelay.WaitForStreamEndAsync(idle.Task, idle.Task, idle.Task, idle.Task, setup.Token);
        var drawn = WindowsDesktopRelay.WaitForStreamEndAsync(idle.Task, idle.Task, idle.Task, Task.CompletedTask, setup.Token);
        setup.Cancel();
        Assert.Null(await silent.WaitAsync(TestContext.Current.CancellationToken));
        Assert.False(drawn.IsCompleted);
        idle.SetResult();
        Assert.Same(idle.Task, await drawn);
        Assert.True(GuacamoleSession.IsDesktopUpdate(["copy", "-1", "0", "0", "10", "10", "12", "0", "0", "0"]));
        Assert.False(GuacamoleSession.IsDesktopUpdate(["copy", "0", "0", "0", "10", "10", "12", "-1", "0", "0"]));
    }

    [Fact]
    public void Transport_loss_before_display_never_claims_an_authentication_result()
    {
        var closed = Task.FromResult("transport_interrupted");
        Assert.Equal("handshake_interrupted", WindowsDesktopRelay.SelectOutcome(closed, true, System.Net.WebSockets.WebSocketState.Open, false));
        Assert.Equal("transport_interrupted", WindowsDesktopRelay.SelectOutcome(closed, true, System.Net.WebSockets.WebSocketState.Open, true));
        Assert.False(WindowsAccessFailure.FromCode("handshake_interrupted")!.Retryable);
    }

    [Theory]
    [InlineData("519")]
    [InlineData("520")]
    public void Upstream_loss_after_first_display_is_an_established_interruption(string status)
    {
        var upstream = Task.FromResult(GuacamoleSession.Failure(["error", "unavailable", status]));
        Assert.Equal("rdp_unavailable", WindowsDesktopRelay.SelectOutcome(upstream, true, System.Net.WebSockets.WebSocketState.Open, false));
        var established = WindowsDesktopRelay.SelectOutcome(upstream, true, System.Net.WebSockets.WebSocketState.Open, true);
        Assert.Equal("transport_interrupted", established);
        Assert.False(WindowsAccessFailure.FromCode(established)!.Retryable);
    }

    [Theory]
    [InlineData("769", "authentication_failed")]
    [InlineData("771", "windows_access_denied")]
    [InlineData("561", "provider_failure")]
    public async Task Handshake_and_simultaneous_close_preserve_only_safe_provider_status(string status, string expected)
    {
        var input = GuacamoleSession.Encode("error", "arbitrary private text", status);
        using var scripted = new ScriptedHandshake(input);
        var error = await Assert.ThrowsAsync<GuacamoleSession.ProviderException>(() =>
            GuacamoleSession.SelectAsync(scripted, TestContext.Current.CancellationToken));
        Assert.Equal(expected, error.Code);
        var outcome = WindowsDesktopRelay.SelectOutcome(Task.FromResult(error.Code), true,
            System.Net.WebSockets.WebSocketState.CloseReceived, false);
        Assert.Equal(expected, outcome);
        var details = Assert.IsType<WindowsAccessFailure>(WindowsAccessFailure.FromCode(outcome));
        Assert.False(details.Retryable);
        Assert.DoesNotContain("private", details.Message);
        Assert.Null(WindowsAccessFailure.FromCode("arbitrary private text"));
    }

    private sealed class ScriptedHandshake(string response) : MemoryStream(System.Text.Encoding.UTF8.GetBytes(response))
    {
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
            => ValueTask.CompletedTask;
    }

    [Theory]
    [InlineData("timeout")]
    [InlineData("cancel")]
    [InlineData("revoked")]
    public async Task Only_unclaimed_offers_can_retry_and_only_once_with_a_new_grant(string decision)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        stop.CancelAfter(TimeSpan.FromSeconds(5));
        var agent = new RemoteSupportV3Agent(Guid.NewGuid(), 1);
        var client = new ClientKey(1, Guid.NewGuid());
        using var edge = new RemoteSupportV3ControlEdge(client, agent, stop.Token, browserRdp: true, listenerPin: new string('0', 64));
        var tunnels = new RemoteSupportV3RdpTunnels();
        var attempts = 0;
        var checks = 0;
        var opening = tunnels.OpenForDesktopAsync(edge, Guid.NewGuid(), _ =>
        {
            checks++;
            return decision == "revoked" ? Task.FromException(new UnauthorizedAccessException()) : Task.CompletedTask;
        }, _ =>
        {
            attempts++;
            if (decision == "cancel") stop.Cancel();
            return Task.CompletedTask;
        }, stop.Token, TimeSpan.FromMilliseconds(100));
        var first = (await edge.Commands.ReadAsync(TestContext.Current.CancellationToken)).RdpOffer;
        if (decision == "timeout")
        {
            var second = (await edge.Commands.ReadAsync(stop.Token)).RdpOffer;
            Assert.Equal(first.SessionId, second.SessionId);
            Assert.NotEqual(first.AttachGrant, second.AttachGrant);
            var late = await Assert.ThrowsAsync<RpcException>(() =>
                tunnels.AttachAsync(client, agent, first, null!, null!, stop.Token));
            Assert.Equal(StatusCode.PermissionDenied, late.StatusCode);
            await Assert.ThrowsAsync<RemoteSupportV3RdpTunnels.UnclaimedOfferException>(() => opening);
        }
        else if (decision == "revoked") await Assert.ThrowsAsync<UnauthorizedAccessException>(() => opening);
        else await Assert.ThrowsAnyAsync<OperationCanceledException>(() => opening);
        Assert.Equal(1, attempts);
        Assert.Equal(decision == "cancel" ? 0 : 1, checks);
        Assert.False(edge.Commands.TryRead(out _));
    }

    [Fact]
    public async Task Reaper_failure_does_not_exit_the_shared_daemon_loop_and_shutdown_is_observed()
    {
        await BrowserRdpHost.TryReapAsync(_ => throw new TimeoutException(), NullLogger.Instance, TestContext.Current.CancellationToken);
        using var stop = new CancellationTokenSource();
        stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            BrowserRdpHost.TryReapAsync(Task.FromCanceled, NullLogger.Instance, stop.Token));
    }

    [Theory]
    [InlineData("Security negotiation failed (wrong security type?)", "769", "nla_negotiation_failed")]
    [InlineData("Untrusted provider text", "769", "authentication_failed")]
    [InlineData("Untrusted provider text", "523", "windows_disconnected")]
    [InlineData("Untrusted provider text", "123", "provider_failure")]
    public void Only_known_provider_failures_are_exposed(string message, string status, string outcome) =>
        Assert.Equal(outcome, GuacamoleSession.Failure(["error", message, status]));

}

public sealed partial class RemoteSupportV3GatewayTests
{
    // Disposable loopback guacd + synthetic FreeRDP shadow desktop only.
    [Fact(Explicit = true), Trait("Category", "manual-integration")]
    public async Task Real_provider_rejects_changed_pin_and_password_then_reopens_the_desktop()
    {
        var pin = Environment.GetEnvironmentVariable("NETRATEL_TEST_RDP_PIN") ?? throw new InvalidOperationException("Missing fixture pin.");
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        budget.CancelAfter(TimeSpan.FromMinutes(2));
        var ct = budget.Token;
        var client = new ClientKey(TenantId, Guid.NewGuid());
        var agent = new RemoteSupportV3Agent(Guid.NewGuid(), 1);
        var system = ActorSystem.Create("provider-lab");
        try
        {
            await using var app = await BuildAppAsync(client, agent, system, ct, RemoteSupportAccessMode.AttendedControl);
            using var http = app.GetTestClient();
            using var channel = GrpcChannel.ForAddress(http.BaseAddress!, new GrpcChannelOptions { HttpClient = http });
            var gateway = new AgentRemoteSupportV3RdpGateway.AgentRemoteSupportV3RdpGatewayClient(channel);
            var tunnels = app.Services.GetRequiredService<RemoteSupportV3RdpTunnels>();
            using var edge = new RemoteSupportV3ControlEdge(client, agent, ct, browserRdp: true, listenerPin: pin);
            Assert.Equal("listener_tls_failed", await Connect(new string('0', 64), "synthetic-only"));
            Assert.Equal("invalid_credentials", await Connect(pin, "incorrect"));
            for (var i = 0; i < 20; i++)
                Assert.Equal("desktop", await Connect(pin, "synthetic-only", dropFirst: i < 2));

            async Task<string> Connect(string fingerprint, string password, bool dropFirst = false)
            {
                var retries = 0;
                var submissions = 0;
                using var session = CancellationTokenSource.CreateLinkedTokenSource(ct);
                var opening = tunnels.OpenForDesktopAsync(edge, Guid.NewGuid(), _ => Task.CompletedTask,
                    _ => { retries++; return Task.CompletedTask; }, session.Token, dropFirst ? TimeSpan.FromSeconds(1) : null);
                if (dropFirst) _ = await edge.Commands.ReadAsync(ct);
                var offer = (await edge.Commands.ReadAsync(ct)).RdpOffer;
                using var call = gateway.Connect(cancellationToken: session.Token);
                var hello = new RemoteSupportV3Presence
                {
                    Version = RemoteSupportV3Protocol.Version, ConnectionId = agent.ConnectionId.ToString("D"),
                    ConnectionEpoch = (ulong)agent.ConnectionEpoch
                };
                await call.RequestStream.WriteAsync(new() { Attach = new() { Presence = hello, Offer = offer } }, ct);
                Assert.True(await call.ResponseStream.MoveNext(ct));
                Assert.True(call.ResponseStream.Current.Ready);
                using var host = new TcpClient();
                await host.ConnectAsync(IPAddress.Loopback, 13390, ct);
                await call.RequestStream.WriteAsync(new() { Ready = true }, ct);
                using var ready = await opening;
                Assert.Equal(dropFirst ? 1 : 0, retries);
                Assert.Equal(0, submissions);
                using var daemon = new TcpClient();
                await daemon.ConnectAsync(IPAddress.Loopback, 14822, ct);
                var stream = daemon.GetStream();
                using var listener = new TcpListener(IPAddress.Loopback, 0);
                listener.Start(1);
                var login = new GuacamoleSession.Login { Username = "fixture", Password = password, Width = 1280, Height = 720 };
                using var reader = await GuacamoleSession.ConnectAsync(stream, ((IPEndPoint)listener.LocalEndpoint).Port, fingerprint, login, ct, () => submissions++);
                Assert.Equal(1, submissions);
                Assert.Null(login.Password);
                using var upstream = await listener.AcceptTcpClientAsync(ct);
                var relay = ready.RelayAsync(upstream.GetStream(), upstream.GetStream(), session.Token);
                var tunnel = RemoteSupportV3RdpStream.RelayAsync(host.GetStream(), host.GetStream(),
                    call.ResponseStream, call.RequestStream, session.Token);
                string? result = null;
                try { return result = await ReadDesktop(reader, stream); }
                finally
                {
                    await session.CancelAsync();
                    await Task.WhenAll(ObserveShutdown(tunnel, result), ObserveShutdown(relay, result));
                }
            }
        }
        finally { await system.Terminate(); }

        async Task ObserveShutdown(Task task, string? result)
        {
            try { await task; }
            catch (OperationCanceledException) { ct.ThrowIfCancellationRequested(); }
            // After guacd explicitly rejects the certificate, the relay can see
            // ECONNRESET on read or EPIPE on a Linux write to the closed socket.
            catch (IOException error) when (result == "listener_tls_failed" &&
                error.InnerException is SocketException socket &&
                (socket.SocketErrorCode == SocketError.ConnectionReset ||
                 OperatingSystem.IsLinux() && socket.NativeErrorCode == 32))
            {
                ct.ThrowIfCancellationRequested();
            }
            catch (RpcException error) when (error.StatusCode == StatusCode.Cancelled) { ct.ThrowIfCancellationRequested(); }
        }

        async Task<string> ReadDesktop(StreamReader reader, Stream stream)
        {
            var image = false;
            while (true)
            {
                var fields = await GuacamoleSession.InstructionAsync(reader, ct);
                if (fields[0] == "error") return GuacamoleSession.Failure(fields);
                if (GuacamoleSession.IsDesktopUpdate(fields)) image = true;
                if (fields[0] != "sync") continue;
                await stream.WriteAsync(System.Text.Encoding.ASCII.GetBytes(GuacamoleSession.Encode("sync", fields[1])), ct);
                if (image) return "desktop";
            }
        }
    }
}
