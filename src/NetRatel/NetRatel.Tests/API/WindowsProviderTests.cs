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
                Assert.Equal("desktop", await Connect(pin, "synthetic-only"));

            async Task<string> Connect(string fingerprint, string password)
            {
                using var daemon = new TcpClient();
                await daemon.ConnectAsync(IPAddress.Loopback, 14822, ct);
                var stream = daemon.GetStream();
                using var listener = new TcpListener(IPAddress.Loopback, 0);
                listener.Start(1);
                var login = new GuacamoleSession.Login { Username = "fixture", Password = password, Width = 1280, Height = 720 };
                using var reader = await GuacamoleSession.ConnectAsync(stream, ((IPEndPoint)listener.LocalEndpoint).Port, fingerprint, login, ct);
                Assert.Null(login.Password);
                using var upstream = await listener.AcceptTcpClientAsync(ct);
                using var session = CancellationTokenSource.CreateLinkedTokenSource(ct);
                var relay = tunnels.RelayAsync(edge, Guid.NewGuid(), upstream.GetStream(), upstream.GetStream(), session.Token);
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
