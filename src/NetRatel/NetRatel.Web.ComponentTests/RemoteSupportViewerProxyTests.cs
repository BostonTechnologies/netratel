using System.Net;
using System.Net.Security;
using System.Net.WebSockets;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using NetRatel.Web.Configuration;
using NetRatel.Web.Services.Authentication;
using Xunit;

namespace NetRatel.Web.ComponentTests;

public sealed class RemoteSupportViewerProxyTests
{
    private const int TenantId = 41;
    private static readonly Guid AgentId = Guid.Parse("10000000-0000-0000-0000-000000000001");
    private static readonly Guid SessionId = Guid.Parse("10000000-0000-0000-0000-000000000002");
    private const string Origin = "https://remote-support.example";
    private const string Cookie = "NetRatel.Local=operator-session";

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ViewerUpgradesThroughWebWhenTheIngressReservesApiPathsForHttp(bool http2)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(12));
        var ct = timeout.Token;
        var apiPath = $"/api/v2/agents/{TenantId}/{AgentId:D}/remote-support/v3/sessions/{SessionId:D}/viewer";
        await using var api = LoopbackBuilder().Build();
        api.UseWebSockets();
        api.MapGet(apiPath, async (HttpContext http) =>
        {
            Assert.True(http.WebSockets.IsWebSocketRequest);
            Assert.Equal(Origin, http.Request.Headers.Origin.ToString());
            Assert.Equal(Cookie, http.Request.Headers.Cookie.ToString());
            Assert.Empty(http.Request.Headers.Authorization.ToString());
            Assert.Equal("1", http.Request.Headers["X-NetRatel-Account-Request"].ToString());
            using var socket = await http.WebSockets.AcceptWebSocketAsync();
            var message = new byte[3];
            var received = await socket.ReceiveAsync(message.AsMemory(), http.RequestAborted);
            Assert.Equal(WebSocketMessageType.Binary, received.MessageType);
            Assert.True(received.EndOfMessage);
            Assert.Equal(message.Length, received.Count);
            await socket.SendAsync(message.AsMemory(), WebSocketMessageType.Binary, true, http.RequestAborted);
            await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, null, http.RequestAborted);
        });
        await api.StartAsync(ct);

        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest("CN=localhost", key, HashAlgorithmName.SHA256);
        var now = DateTimeOffset.UtcNow;
        using var certificate = request.CreateSelfSigned(now.AddMinutes(-1), now.AddMinutes(10));
        var builder = LoopbackBuilder(certificate);
        builder.Configuration["ApiBaseUrl"] = Address(api).AbsoluteUri;
        builder.Services.AddHttpContextAccessor();
        builder.Services.AddScoped<OperatorApiCredentialProvider>();
        builder.Services.AddScoped<OperatorApiCredentialState>();
        builder.Services.AddScoped<ITokenService, LocalOnlyTokenService>();
        var options = WebGatewayOptions.Resolve(builder.Configuration);
        using var routes = WebGatewayConfiguration.Create(builder.Configuration, options);
        builder.Services.AddReverseProxy().LoadFromConfig(routes.GetSection("ReverseProxy"));
        await using var web = builder.Build();
        web.UseRouting();
        web.UseWebSockets();
        web.Use(async (http, next) =>
        {
            if (http.Request.Path.StartsWithSegments("/api") && http.WebSockets.IsWebSocketRequest)
            {
                http.Response.StatusCode = StatusCodes.Status426UpgradeRequired;
                return;
            }
            if (http.Request.Cookies["NetRatel.Local"] == "operator-session")
                http.User = new ClaimsPrincipal(new ClaimsIdentity(
                    [new(ClaimTypes.NameIdentifier, "synthetic-operator"), new("auth_mode", "local")], "test"));
            await next();
        });
        web.UseRemoteSupportViewerProxy(new Uri(Origin));
        web.UseApiRouteGuard();
        web.MapReverseProxy();
        await web.StartAsync(ct);

        var address = new UriBuilder(Address(web)) { Scheme = "wss" }.Uri;
        var version = http2 ? HttpVersion.Version20 : HttpVersion.Version11;
        using var invoker = new HttpMessageInvoker(new SocketsHttpHandler
        {
            SslOptions = new SslClientAuthenticationOptions
            {
                RemoteCertificateValidationCallback = (_, peer, _, _) => peer?.GetCertHashString() == certificate.Thumbprint
            }
        });
        using var oldViewer = BrowserSocket(version, Origin, Cookie);
        await Assert.ThrowsAsync<WebSocketException>(() => oldViewer.ConnectAsync(new Uri(address, apiPath), invoker, ct));
        Assert.Equal(HttpStatusCode.UpgradeRequired, oldViewer.HttpStatusCode);

        var viewerUri = new Uri(address, RemoteSupportViewerProxy.BrowserPath(TenantId, AgentId, SessionId));
        using var foreignViewer = BrowserSocket(version, "https://other.example", Cookie);
        await Assert.ThrowsAsync<WebSocketException>(() => foreignViewer.ConnectAsync(viewerUri, invoker, ct));
        Assert.Equal(HttpStatusCode.Forbidden, foreignViewer.HttpStatusCode);
        using var anonymousViewer = BrowserSocket(version, Origin);
        await Assert.ThrowsAsync<WebSocketException>(() => anonymousViewer.ConnectAsync(viewerUri, invoker, ct));
        Assert.Equal(HttpStatusCode.Unauthorized, anonymousViewer.HttpStatusCode);

        using var viewer = BrowserSocket(version, Origin, Cookie + "; another-cookie=do-not-forward");
        await viewer.ConnectAsync(viewerUri, invoker, ct);
        Assert.Equal(http2 ? HttpStatusCode.OK : HttpStatusCode.SwitchingProtocols, viewer.HttpStatusCode);
        var sent = new byte[] { 1, 2, 3 };
        await viewer.SendAsync(sent.AsMemory(), WebSocketMessageType.Binary, true, ct);
        var reply = new byte[sent.Length];
        var received = await viewer.ReceiveAsync(reply.AsMemory(), ct);
        Assert.Equal(WebSocketMessageType.Binary, received.MessageType);
        Assert.True(received.EndOfMessage);
        Assert.Equal(sent.Length, received.Count);
        Assert.Equal(sent, reply);
    }

    private static WebApplicationBuilder LoopbackBuilder(X509Certificate2? certificate = null)
    {
        var builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(kestrel => kestrel.Listen(IPAddress.Loopback, 0, listener =>
        {
            listener.Protocols = certificate is null ? HttpProtocols.Http1 : HttpProtocols.Http1AndHttp2;
            if (certificate is not null) listener.UseHttps(certificate);
        }));
        return builder;
    }

    private static Uri Address(WebApplication app) => new(app.Services.GetRequiredService<IServer>()
        .Features.Get<IServerAddressesFeature>()!.Addresses.Single());

    private static ClientWebSocket BrowserSocket(Version version, string origin, string? cookie = null)
    {
        var socket = new ClientWebSocket();
        socket.Options.HttpVersion = version;
        socket.Options.HttpVersionPolicy = HttpVersionPolicy.RequestVersionExact;
        socket.Options.CollectHttpResponseDetails = true;
        socket.Options.SetRequestHeader("Origin", origin);
        socket.Options.SetRequestHeader("Authorization", "Bearer frontend-only");
        if (cookie is not null) socket.Options.SetRequestHeader("Cookie", cookie);
        return socket;
    }

    private sealed class LocalOnlyTokenService : ITokenService
    {
        public Task<string> GetValidAccessTokenAsync() => throw new InvalidOperationException("The local session cookie is used.");
    }
}
