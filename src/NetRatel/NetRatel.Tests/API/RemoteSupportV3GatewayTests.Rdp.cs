using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Akka.Actor;
using Google.Protobuf;
using Grpc.Core;
using Grpc.Net.Client;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using NetRatel.AgentGateway.Contracts.V1;
using NetRatel.API.Gateway;
using NetRatel.Application.Presence;
using NetRatel.Application.RemoteSupport;
using NetRatel.Infrastructure.Persistence;
using NetRatel.Shared.Contracts.RemoteSupport;
using Xunit;

namespace NetRatel.Tests.API;

public sealed partial class RemoteSupportV3GatewayTests
{
    [Fact]
    public async Task Windows_sign_in_relays_over_the_current_Client_connection_with_a_single_use_offer()
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        budget.CancelAfter(TimeSpan.FromSeconds(20));
        var ct = budget.Token;
        var client = new ClientKey(TenantId, Guid.NewGuid());
        var agent = new RemoteSupportV3Agent(Guid.NewGuid(), 3);
        var system = ActorSystem.Create("windows-sign-in-client-transport");
        try
        {
            using var certificate = CreateTestCertificate();
            var pin = certificate.GetCertHashString(HashAlgorithmName.SHA256);
            await using var app = await BuildAppAsync(client, agent, system, ct, RemoteSupportAccessMode.AttendedControl, signInCertificatePin: pin);
            using var http = app.GetTestClient();
            using var channel = GrpcChannel.ForAddress(http.BaseAddress!, new GrpcChannelOptions { HttpClient = http });
            var controls = new AgentRemoteSupportV3ControlGateway.AgentRemoteSupportV3ControlGatewayClient(channel);
            using var control = controls.Connect(cancellationToken: ct);
            var hello = new RemoteSupportV3Presence
            {
                Version = RemoteSupportV3Protocol.Version,
                ConnectionId = agent.ConnectionId.ToString("D"),
                ConnectionEpoch = (ulong)agent.ConnectionEpoch
            };
            await control.RequestStream.WriteAsync(new() { Hello = hello }, ct);
            await control.RequestStream.WriteAsync(new() { Inventory = new() { Generation = 1 } }, ct);
            Assert.True(await control.ResponseStream.MoveNext(ct));
            Assert.True(control.ResponseStream.Current.Accepted);

            using var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start(1);
            using var native = new TcpClient(AddressFamily.InterNetwork);
            await native.ConnectAsync(IPAddress.Loopback, ((IPEndPoint)listener.LocalEndpoint).Port, ct);
            using var gateway = await listener.AcceptTcpClientAsync(ct);
            using var gatewayStream = gateway.GetStream();
            using var nativeStream = native.GetStream();
            var session = Guid.NewGuid();
            var providerConnection = Guid.NewGuid();
            await using (var scope = app.Services.CreateAsyncScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<OrchestratorDbContext>();
                var now = DateTimeOffset.UtcNow;
                db.RemoteSupportSessions.Add(new()
                {
                    Id = session, TenantId = client.TenantId, AgentId = client.AgentId, OpenRequestId = Guid.NewGuid(),
                    ContractVersion = RemoteSupportV3Session.ContractVersion, TargetKind = RemoteSupportV3RdpTransportEndpoint.TargetKind,
                    InitiatingOperatorId = "fixture-operator", CreatedAtUtc = now, UpdatedAtUtc = now, ExpiresAtUtc = now.AddMinutes(1),
                    V3AgentConnectionId = agent.ConnectionId, V3AgentConnectionEpoch = agent.ConnectionEpoch,
                    V3RouteOwner = providerConnection, V3RouteEpoch = RemoteSupportV3RdpTransportEndpoint.ClaimedRoute,
                    V3RouteExpiresAtUtc = now.AddSeconds(19)
                });
                await db.SaveChangesAsync(ct);
            }

            var denied = await ConnectProviderAsync(null);
            Assert.Equal(404, denied.Response.StatusCode);
            var provider = ConnectProviderAsync(certificate);
            Assert.True(await control.ResponseStream.MoveNext(ct));
            var offer = Assert.IsType<RemoteSupportV3RdpOffer>(control.ResponseStream.Current.RdpOffer);
            var rdp = new AgentRemoteSupportV3RdpGateway.AgentRemoteSupportV3RdpGatewayClient(channel);

            var wrongOffer = offer.Clone();
            wrongOffer.AttachGrant = ByteString.CopyFrom(new byte[RemoteSupportV3Protocol.GrantBytes]);
            await AssertRefusedAsync(wrongOffer);
            using var connection = rdp.Connect(cancellationToken: ct);
            await connection.RequestStream.WriteAsync(new() { Attach = new() { Presence = hello, Offer = offer } }, ct);
            Assert.True(await connection.ResponseStream.MoveNext(ct));
            Assert.True(connection.ResponseStream.Current.Ready);
            await connection.RequestStream.WriteAsync(new() { Ready = true }, ct);
            await AssertRefusedAsync(offer);
            var forwarded = await provider;
            Assert.Equal(200, forwarded.Response.StatusCode);
            var replay = await ConnectProviderAsync(certificate);
            Assert.Equal(403, replay.Response.StatusCode);

            await nativeStream.WriteAsync("client bytes"u8.ToArray(), ct);
            Assert.True(await connection.ResponseStream.MoveNext(ct));
            Assert.Equal("client bytes", connection.ResponseStream.Current.Data.ToStringUtf8());
            await connection.RequestStream.WriteAsync(new() { Data = ByteString.CopyFromUtf8("host bytes") }, ct);
            var received = new byte["host bytes"u8.Length];
            await forwarded.Response.Body.ReadExactlyAsync(received, ct);
            Assert.Equal("host bytes"u8.ToArray(), received);

            await connection.RequestStream.CompleteAsync();
            await AssertRefusedAsync(offer);

            Task<HttpContext> ConnectProviderAsync(X509Certificate2? gatewayCertificate) =>
                app.GetTestServer().SendAsync(context =>
                {
                    context.Request.Path = RemoteSupportV3RdpTransportEndpoint.Path;
                    context.Request.Method = "POST";
                    context.Request.Protocol = "HTTP/2";
                    context.Request.Scheme = "https";
                    context.Request.ContentType = "application/octet-stream";
                    context.Request.Body = gatewayStream;
                    context.Request.Headers["X-NetRatel-Sign-In-Session"] = session.ToString("D");
                    context.Request.Headers["X-NetRatel-Sign-In-Connection"] = providerConnection.ToString("D");
                    context.Connection.LocalPort = 9443;
                    context.Connection.ClientCertificate = gatewayCertificate;
                }, ct);

            async Task AssertRefusedAsync(RemoteSupportV3RdpOffer supplied)
            {
                using var refused = rdp.Connect(cancellationToken: ct);
                await refused.RequestStream.WriteAsync(new() { Attach = new() { Presence = hello, Offer = supplied } }, ct);
                var error = await Assert.ThrowsAsync<RpcException>(() => refused.ResponseStream.MoveNext(ct));
                Assert.Equal(StatusCode.PermissionDenied, error.StatusCode);
            }
        }
        finally { await system.Terminate(); }
    }

    private static X509Certificate2 CreateTestCertificate()
    {
        using var key = RSA.Create(2048);
        var request = new CertificateRequest("CN=synthetic-sign-in-gateway", key, HashAlgorithmName.SHA256,
            RSASignaturePadding.Pkcs1);
        var now = DateTimeOffset.UtcNow;
        return request.CreateSelfSigned(now.AddMinutes(-1), now.AddMinutes(1));
    }
}
