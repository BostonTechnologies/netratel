using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Encodings.Web;
using System.Text;
using System.Threading.Channels;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Server.Kestrel.Https;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using NetRatel.AgentGateway.Contracts.V1;
using NetRatel.API.Endpoints;
using NetRatel.API.Gateway;
using NetRatel.API.Security.Authorization;
using NetRatel.Application.Presence;
using NetRatel.Infrastructure.Identity.Authorization;
using NetRatel.Infrastructure.Persistence;
using NetRatel.Shared.Contracts.Access;
using NetRatel.Shared.Contracts.Terminals;
using Xunit;
using Yarp.ReverseProxy.Forwarder;

namespace NetRatel.Tests.API;

public sealed class BrowserTerminalReplicaRoutingTests
{
    private const int PrivatePort = 9444;
    public static bool IsLinux => OperatingSystem.IsLinux();

    [Fact(Skip = "The Linux replica fixture uses its own mutual TLS certificates.", SkipUnless = nameof(IsLinux))]
    public async Task BrowserWebSocketRelaysAcrossTwoRealReplicas()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ct = timeout.Token;
        var target = new ClientKey(42, Guid.NewGuid());
        var session = new GatewayTerminalSession(Guid.NewGuid().ToString("N"), 42, target.AgentId, 7, "bash", 120, 32, "opened", DateTimeOffset.UtcNow, "test");
        var replica = Guid.NewGuid();
        var instance = Guid.NewGuid();
        var lease = new GatewayCapabilityLease(new OwnerKey(target, Guid.NewGuid(), 53), GatewayCapability.Terminal, replica, instance, Guid.NewGuid(), 1);
        var directory = new Directory();
        var route = new GatewayBrowserTerminalRoute(session.SessionId, target, 7, replica, instance, "bash", null, null, null);
        await directory.RegisterAsync(route, ct);
        var registry = new Registry(session);
        using var key = ECDsa.Create();
        var request = new CertificateRequest("CN=localhost", key, HashAlgorithmName.SHA256);
        var names = new SubjectAlternativeNameBuilder();
        names.AddDnsName("localhost");
        request.CertificateExtensions.Add(names.Build());
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(new OidCollection { new("1.3.6.1.5.5.7.3.1"), new("1.3.6.1.5.5.7.3.2") }, true));
        using var issued = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddMinutes(10));
        using var certificate = X509CertificateLoader.LoadPkcs12(issued.Export(X509ContentType.Pkcs12), null, X509KeyStorageFlags.DefaultKeySet);
        using var clientKey = ECDsa.Create();
        var clientRequest = new CertificateRequest("CN=synthetic-browser-terminal-A", clientKey, HashAlgorithmName.SHA256);
        clientRequest.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, true));
        clientRequest.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(new OidCollection { new("1.3.6.1.5.5.7.3.2") }, true));
        using var clientIssued = clientRequest.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddMinutes(10));
        using var clientCertificate = X509CertificateLoader.LoadPkcs12(clientIssued.Export(X509ContentType.Pkcs12), null, X509KeyStorageFlags.DefaultKeySet);
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        using var host = new HostBuilder().ConfigureLogging(logging => logging.AddSimpleConsole().SetMinimumLevel(LogLevel.Debug))
            .ConfigureWebHost(web => web.UseKestrel(options => options.Listen(IPAddress.Loopback, port, listen =>
            listen.UseHttps(https =>
            {
                https.ServerCertificate = certificate;
                https.ClientCertificateMode = ClientCertificateMode.RequireCertificate;
                https.ClientCertificateValidation = (presented, _, _) =>
                    presented.GetCertHashString(HashAlgorithmName.SHA256) == clientCertificate.GetCertHashString(HashAlgorithmName.SHA256);
            })))
            .ConfigureServices(services =>
            {
                services.AddRouting();
                services.AddAuthentication("Test").AddScheme<AuthenticationSchemeOptions, TestAuth>("Test", _ => { });
                services.AddAuthorization(options => options.AddPolicy("TerminalSessionAccess", policy => policy.RequireAuthenticatedUser().AddRequirements(new TerminalSessionAccessRequirement())));
                services.AddScoped<IAuthorizationHandler, TerminalSessionAccessHandler>();
                services.AddSingleton<IEffectiveAccessService, Access>();
                services.AddSingleton<IAgentTerminalSessionRegistry>(registry);
                services.AddSingleton<IGatewayBrowserTerminalDirectory>(directory);
                services.AddSingleton<IGatewayCapabilityEnqueueFence, Fence>();
                services.AddHttpForwarder();
                services.AddSingleton(sp => new GatewayCapabilityRouter(replica, instance, port,
                    new Dictionary<Guid, (Uri, HttpMessageInvoker)>(), (_, _, _) => Task.FromResult<GatewayCapabilityLease?>(lease),
                    sp.GetRequiredService<IHttpForwarder>(), sp.GetRequiredService<ILogger<GatewayCapabilityRouter>>()));
            })
            .Configure(app =>
            {
                app.UseWebSockets();
                app.UseRouting();
                app.UseAuthentication();
                app.UseAuthorization();
                var router = app.ApplicationServices.GetRequiredService<GatewayCapabilityRouter>();
                app.Use((http, next) => GatewayCapabilityRouter.Handles(http) ? router.InvokeAsync(http, next) : next(http));
                app.Use((http, next) => BrowserTerminalRoutingMiddleware.InvokeAsync(http, next));
                app.UseEndpoints(endpoints => endpoints.MapAgentTerminalGatewayEndpoints());
            })).Build();
        await host.StartAsync(ct);
        var ingressListener = new TcpListener(IPAddress.Loopback, 0);
        ingressListener.Start();
        var ingressPort = ((IPEndPoint)ingressListener.LocalEndpoint).Port;
        ingressListener.Stop();
        var ingressId = Guid.NewGuid();
        var ingressInstance = Guid.NewGuid();
        using var transport = new SocketsHttpHandler { UseProxy = false, UseCookies = false, AllowAutoRedirect = false };
        transport.SslOptions.ClientCertificates = new X509CertificateCollection { clientCertificate };
        transport.SslOptions.RemoteCertificateValidationCallback = (_, presented, _, _) =>
            presented?.GetCertHashString(HashAlgorithmName.SHA256) == certificate.GetCertHashString(HashAlgorithmName.SHA256);
        using var ingress = new HostBuilder().ConfigureLogging(logging => logging.AddSimpleConsole().SetMinimumLevel(LogLevel.Debug))
            .ConfigureWebHost(web => web.UseKestrel(options => options.Listen(IPAddress.Loopback, ingressPort))
            .ConfigureServices(services =>
            {
                services.AddRouting();
                services.AddAuthentication("Test").AddScheme<AuthenticationSchemeOptions, TestAuth>("Test", _ => { });
                services.AddAuthorization(options => options.AddPolicy("TerminalSessionAccess", policy => policy.RequireAuthenticatedUser().AddRequirements(new TerminalSessionAccessRequirement())));
                services.AddScoped<IAuthorizationHandler, TerminalSessionAccessHandler>();
                services.AddSingleton<IEffectiveAccessService, Access>();
                services.AddSingleton<IAgentTerminalSessionRegistry>(new Registry(null));
                services.AddSingleton<IGatewayBrowserTerminalDirectory>(directory);
                services.AddHttpForwarder();
                services.AddSingleton(sp => new GatewayCapabilityRouter(ingressId, ingressInstance, port,
                    new Dictionary<Guid, (Uri, HttpMessageInvoker)> { [replica] = (new Uri($"https://localhost:{port}"), new HttpMessageInvoker(transport, false)) },
                    (_, _, _) => Task.FromResult<GatewayCapabilityLease?>(lease),
                    sp.GetRequiredService<IHttpForwarder>(), sp.GetRequiredService<ILogger<GatewayCapabilityRouter>>()));
            })
            .Configure(app =>
            {
                app.UseWebSockets();
                app.UseRouting();
                app.UseAuthentication();
                app.UseAuthorization();
                var router = app.ApplicationServices.GetRequiredService<GatewayCapabilityRouter>();
                app.Use((http, next) => GatewayCapabilityRouter.Handles(http) ? router.InvokeAsync(http, next) : next(http));
                app.Use((http, next) => BrowserTerminalRoutingMiddleware.InvokeAsync(http, next));
                app.UseEndpoints(endpoints => endpoints.MapAgentTerminalGatewayEndpoints());
            })).Build();
        await ingress.StartAsync(ct);
        using var socket = new ClientWebSocket();
        socket.Options.SetRequestHeader("Authorization", "Test allowed");
        await socket.ConnectAsync(new Uri($"ws://localhost:{ingressPort}/api/v2/gateway-terminal/{session.SessionId}/stdin/ws"), ct);
        await socket.SendAsync(Encoding.UTF8.GetBytes("hello"), WebSocketMessageType.Text, true, ct);
        await registry.InputReceived.Task.WaitAsync(ct);
        Assert.Equal("hello", registry.LastInput);
        Assert.Equal(1, registry.InputCalls);
        await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, "done", ct);

        using var events = new HttpClient(new SocketsHttpHandler { UseProxy = false, ResponseDrainTimeout = TimeSpan.Zero });
        events.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Test", "allowed");
        using (var response = await events.GetAsync($"http://localhost:{ingressPort}/api/v2/gateway-terminal/{session.SessionId}/stream",
            HttpCompletionOption.ResponseHeadersRead, ct))
        {
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Equal("text/event-stream", response.Content.Headers.ContentType?.MediaType);
            using var reader = new StreamReader(await response.Content.ReadAsStreamAsync(ct));
            Assert.Equal("event: terminal", await reader.ReadLineAsync(ct));
            Assert.Contains("terminal-stream-connected", await reader.ReadLineAsync(ct));
            Assert.Equal("", await reader.ReadLineAsync(ct));
            Assert.Equal("event: terminal", await reader.ReadLineAsync(ct));
            Assert.Contains("owner terminal output", await reader.ReadLineAsync(ct));
        }
        await registry.OutputDetached.Task.WaitAsync(ct);
        Assert.Equal(1, registry.OutputSubscriptions);
        await ingress.StopAsync(ct);
        await host.StopAsync(ct);
    }

    [Fact]
    public async Task RestoreAndCloseReachTheSessionOwnerOnlyAfterTenantAuthorization()
    {
        var ct = TestContext.Current.CancellationToken;
        var target = new ClientKey(42, Guid.NewGuid());
        var aId = Guid.NewGuid();
        var aInstance = Guid.NewGuid();
        var bId = Guid.NewGuid();
        var bInstance = Guid.NewGuid();
        var lease = new GatewayCapabilityLease(new OwnerKey(target, Guid.NewGuid(), 53),
            GatewayCapability.Terminal, bId, bInstance, Guid.NewGuid(), 1);
        var directory = new Directory();
        var aRegistry = new Registry(null);
        var bRegistry = new Registry(null);
        using var key = ECDsa.Create();
        using var certificate = new CertificateRequest("CN=browser-terminal-test-peer", key, HashAlgorithmName.SHA256)
            .CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddHours(1));
        using var peer = new GatewayCapabilityReadRouterTests.PeerTransport(certificate);
        using var hostA = await StartAsync(aId, aInstance, bId, peer, lease, directory, aRegistry, ct);
        using var hostB = await StartAsync(bId, bInstance, aId, null, lease, directory, bRegistry, ct);
        peer.Connect(hostB.GetTestServer());
        using var client = hostA.GetTestClient();
        using var anonymous = await client.PostAsJsonAsync($"/api/v2/agents/{target.TenantId}/{target.AgentId:D}/terminal/sessions", new OpenTerminalRequest("bash"), ct);
        Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);
        Assert.Equal(0, peer.Sends);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Test", "allowed");
        using var opened = await client.PostAsJsonAsync($"/api/v2/agents/{target.TenantId}/{target.AgentId:D}/terminal/sessions", new OpenTerminalRequest("bash"), ct);
        Assert.Equal(HttpStatusCode.Accepted, opened.StatusCode);
        var openResult = await opened.Content.ReadFromJsonAsync<TerminalOpenResponse>(cancellationToken: ct);
        Assert.NotNull(openResult);
        var session = Assert.IsType<GatewayTerminalSession>(bRegistry.Session);
        Assert.Equal(session.SessionId, openResult.SessionId);
        Assert.Equal(0, aRegistry.OpenCalls);
        Assert.Equal(1, bRegistry.OpenCalls);
        Assert.Equal(lease.RegistrationId, bRegistry.OpenRegistration);
        Assert.Equal(bId, directory.Route!.ReplicaId);
        Assert.Equal(bInstance, directory.Route.InstanceId);
        var path = $"/api/v2/gateway-terminal/{session.SessionId}";
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Test", "denied");
        using var denied = await client.GetAsync(path, ct);
        Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
        Assert.Equal(1, peer.Sends);
        Assert.Empty(bRegistry.CloseRequests);

        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Test", "allowed");
        using var restored = await client.GetAsync(path + $"?restoreTenantId={target.TenantId}&restoreAgentId={target.AgentId:D}&restoreShell=bash", ct);
        Assert.Equal(HttpStatusCode.OK, restored.StatusCode);
        var dto = await restored.Content.ReadFromJsonAsync<TerminalSessionDto>(cancellationToken: ct);
        Assert.NotNull(dto);
        Assert.Equal(session.Generation, dto.Generation);
        Assert.Equal(2, peer.Sends);

        using var close = await client.PostAsJsonAsync(path + "/close", new CloseTerminalRequest("test_close"), ct);
        Assert.Equal(HttpStatusCode.Accepted, close.StatusCode);
        Assert.Equal(3, peer.Sends);
        Assert.Empty(aRegistry.CloseRequests);
        Assert.Equal((session.SessionId, session.Generation, "test_close"), Assert.Single(bRegistry.CloseRequests));
    }

    private static async Task<IHost> StartAsync(Guid id, Guid instance, Guid other,
        GatewayCapabilityReadRouterTests.PeerTransport? peer, GatewayCapabilityLease lease,
        Directory directory, Registry registry, CancellationToken ct)
    {
        var host = new HostBuilder().ConfigureWebHost(web => web.UseTestServer()
            .ConfigureServices(services =>
            {
                services.AddRouting();
                services.AddAuthentication("Test").AddScheme<AuthenticationSchemeOptions, TestAuth>("Test", _ => { });
                services.AddAuthorization(options =>
                {
                    options.AddPolicy("TerminalOperator", policy => policy.RequireAuthenticatedUser());
                    options.AddPolicy("TerminalSessionAccess", policy => policy.RequireAuthenticatedUser().AddRequirements(new TerminalSessionAccessRequirement()));
                });
                services.AddScoped<IAuthorizationHandler, TerminalSessionAccessHandler>();
                services.AddSingleton<IEffectiveAccessService, Access>();
                services.AddSingleton<IAgentTerminalSessionRegistry>(registry);
                services.AddSingleton<IGatewayBrowserTerminalDirectory>(directory);
                services.AddSingleton<IGatewayCapabilityEnqueueFence, Fence>();
                services.AddHttpForwarder();
                services.AddSingleton(sp => new GatewayCapabilityRouter(id, instance, PrivatePort,
                    peer is null ? new Dictionary<Guid, (Uri, HttpMessageInvoker)>() :
                        new Dictionary<Guid, (Uri, HttpMessageInvoker)> { [other] = (new Uri("https://peer.test"), new HttpMessageInvoker(peer, false)) },
                    (client, capability, _) => Task.FromResult<GatewayCapabilityLease?>(client == lease.Owner.Client && capability == GatewayCapability.Terminal ? lease : null),
                    sp.GetRequiredService<IHttpForwarder>(), sp.GetRequiredService<ILogger<GatewayCapabilityRouter>>()));
            })
            .Configure(app =>
            {
                app.UseRouting();
                app.UseAuthentication();
                app.UseAuthorization();
                var router = app.ApplicationServices.GetRequiredService<GatewayCapabilityRouter>();
                app.Use((http, next) => GatewayCapabilityRouter.Handles(http) ? router.InvokeAsync(http, next) : next(http));
                app.Use((http, next) => BrowserTerminalRoutingMiddleware.InvokeAsync(http, next));
                app.UseEndpoints(endpoints => endpoints.MapAgentTerminalGatewayEndpoints());
            })).Build();
        await host.StartAsync(ct);
        return host;
    }

    private sealed class Directory : IGatewayBrowserTerminalDirectory
    {
        public GatewayBrowserTerminalRoute? Route { get; private set; }
        public Task<bool> RegisterAsync(GatewayBrowserTerminalRoute value, CancellationToken ct) { Route = value; return Task.FromResult(true); }
        public Task<GatewayBrowserTerminalRoute?> FindAsync(string sessionId, CancellationToken ct) =>
            Task.FromResult(sessionId == Route?.SessionId ? Route : null);
        public Task ForgetAsync(GatewayBrowserTerminalRoute route, CancellationToken ct) { if (Route == route) Route = null; return Task.CompletedTask; }
    }

    private sealed class Fence : IGatewayCapabilityEnqueueFence
    {
        public async Task<TResult?> EnqueueOnCurrentAsync<TResult>(GatewayCapabilityLease lease, Func<CancellationToken, Task<TResult>> enqueue, CancellationToken ct) where TResult : class => await enqueue(ct);
    }

    private sealed class Access : IEffectiveAccessService
    {
        public Task<bool> AuthorizeAsync(ClaimsPrincipal user, string permission, int? tenantId, CancellationToken cancellationToken = default) =>
            Task.FromResult(user.Identity?.Name == "allowed" && tenantId == 42 && permission == NetRatelPermissions.TerminalAccess);
        public Task<EffectiveAccessSnapshot> GetSnapshotAsync(ClaimsPrincipal user, int? tenantId, CancellationToken cancellationToken = default) =>
            Task.FromResult(new EffectiveAccessSnapshot(user.Identity?.Name, false, false, new HashSet<string>()));
        public Task ReconcileBuiltInRolesAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    private sealed class TestAuth(IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder)
        : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
    {
        protected override Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            if (string.IsNullOrWhiteSpace(Request.Headers.Authorization)) return Task.FromResult(AuthenticateResult.NoResult());
            var name = Request.Headers.Authorization.ToString().EndsWith("allowed", StringComparison.Ordinal) ? "allowed" : "denied";
            return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(
                new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Name, name)], Scheme.Name)), Scheme.Name)));
        }
    }

    private sealed class Registry(GatewayTerminalSession? session) : IAgentTerminalSessionRegistry, IAgentTerminalRegistrationBoundLeaseRegistry, IAgentTerminalRegistrationBoundSessionRegistry
    {
        public GatewayTerminalSession? Session { get; private set; } = session;
        public int OpenCalls { get; private set; }
        public Guid OpenRegistration { get; private set; }
        public int InputCalls { get; private set; }
        public string? LastInput { get; private set; }
        public TaskCompletionSource InputReceived { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int OutputSubscriptions { get; private set; }
        public TaskCompletionSource OutputDetached { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task<GatewayTerminalSession> OpenOnRegistrationAsync(ClientKey client, Guid registrationId, string sessionId, ulong generation, string shellType, string? workingDirectory, int columns, int rows, CancellationToken ct)
        {
            OpenCalls++; OpenRegistration = registrationId;
            Session = new GatewayTerminalSession(sessionId, client.TenantId, client.AgentId, generation, shellType, columns, rows, "opened", DateTimeOffset.UtcNow, "test");
            return Task.FromResult(Session);
        }
        public TResult OnRegistration<TResult>(ClientKey client, Guid registrationId, string sessionId, ulong generation, Func<TResult> run) => run();
        public List<(string, ulong, string)> CloseRequests { get; } = [];
        public AgentTerminalGatewayRegistration Register(ClientKey client, Guid connectionId, ulong connectionEpoch, IReadOnlyList<string> availableShells, IReadOnlyList<string>? capabilities = null) => new(Channel.CreateUnbounded<GatewayTerminalFrame>().Reader, static () => { });
        public GatewayTerminalAvailability? GetAvailability(ClientKey client) => null;
        public GatewayTerminalSession? Get(string sessionId) => Session?.SessionId == sessionId ? Session : null;
        public Task<GatewayTerminalSession> OpenAsync(ClientKey client, string shellType, string? workingDirectory, int columns, int rows, CancellationToken ct) => throw new NotSupportedException();
        public Task SendInputAsync(string sessionId, ulong generation, ReadOnlyMemory<byte> content, CancellationToken ct)
        { InputCalls++; LastInput = Encoding.UTF8.GetString(content.Span); InputReceived.TrySetResult(); return Task.CompletedTask; }
        public Task ResizeAsync(string sessionId, ulong generation, int columns, int rows, CancellationToken ct) => throw new NotSupportedException();
        public Task CloseAsync(string sessionId, ulong generation, string reason, CancellationToken ct) { CloseRequests.Add((sessionId, generation, reason)); return Task.CompletedTask; }
        public GatewayTerminalOutputSubscription Subscribe(string sessionId, ulong generation)
        {
            OutputSubscriptions++;
            var output = Channel.CreateBounded<ReadOnlyMemory<byte>>(1);
            Assert.True(output.Writer.TryWrite("owner terminal output"u8.ToArray()));
            return new(output.Reader, () => OutputDetached.TrySetResult());
        }
        public bool TryReceiveOpened(ClientKey client, TerminalSessionOpened opened) => false;
        public Task<bool> TryReceiveOutputAsync(ClientKey client, TerminalOutput output, CancellationToken ct) => Task.FromResult(false);
        public bool TryReceiveResizeApplied(ClientKey client, TerminalResizeApplied resize) => false;
        public bool TryReceiveClosed(ClientKey client, TerminalSessionClosed closed) => false;
        public bool TryReceiveFailed(ClientKey client, TerminalSessionFailed failed) => false;
    }
}
