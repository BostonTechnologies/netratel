using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text.Encodings.Web;
using System.Threading.Channels;
using AwesomeAssertions;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Tokens;
using NetRatel.API.Endpoints;
using NetRatel.API.Endpoints.Client;
using NetRatel.API.Gateway;
using NetRatel.Infrastructure.Persistence;
using System.Security.Cryptography.X509Certificates;
using Yarp.ReverseProxy.Forwarder;
using NetRatel.API.Middleware;
using NetRatel.API.Security.Authorization;
using NetRatel.API.Services.RemoteSupport;
using NetRatel.Akka.Observability;
using NetRatel.Akka.Configuration;
using NetRatel.Application.Presence;
using NetRatel.Application.Agents;
using NetRatel.Infrastructure.Identity.Authorization;
using NetRatel.ServiceDefaults;
using NetRatel.Shared.Contracts.FileSystem;
using Xunit;

namespace NetRatel.Tests.API;

public sealed class GatewayCapabilityEndpointTests
{
    private const string TestOidcIssuer = "https://issuer.example.invalid/";
    private const string TestOidcAudience = "file-gateway-tests";
    private static readonly SymmetricSecurityKey TestOidcKey = new(RandomNumberGenerator.GetBytes(32));

    [Fact]
    public async Task OversizedConditionalUploadIsRefusedBeforeNativeDispatch()
    {
        using var app = await BuildAppAsync();
        var client = app.GetTestClient();
        client.DefaultRequestHeaders.Authorization = new("Test");
        using var request = new HttpRequestMessage(HttpMethod.Put,
            $"/api/v2/agents/3/{Guid.NewGuid():D}/filesystem/content?path=%2Fdata%2Foversize.bin&replace=false")
        { Content = new ByteArrayContent([]) };
        request.Content.Headers.ContentLength = 16L * 1024 * 1024 * 1024 + 1;
        using var response = await client.SendAsync(request);
        response.StatusCode.Should().Be(HttpStatusCode.RequestEntityTooLarge);
    }

    [Theory]
    [InlineData("bytes=4-7", 206, "4567", 4L)]
    [InlineData("bytes=-3", 206, "def", 13L)]
    [InlineData("bytes=14-", 206, "ef", 14L)]
    [InlineData("bytes=16-", 416, "", -1L)]
    public async Task AuthenticatedContentMapsSingleRangesToNativeOffsets(string range, int status, string content, long offset)
    {
        using var app = await BuildAppAsync();
        var client = app.GetTestClient();
        client.DefaultRequestHeaders.Authorization = new("TestLocal");
        using var request = new HttpRequestMessage(HttpMethod.Get,
            $"/api/v2/agents/3/{Guid.NewGuid():D}/filesystem/content?path=%2Fdata%2Fmovie.mp4&expectedVersion=v1:test");
        request.Headers.TryAddWithoutValidation("Range", range);
        using var response = await client.SendAsync(request);
        ((int)response.StatusCode).Should().Be(status);
        (await response.Content.ReadAsStringAsync()).Should().Be(content);
        var registry = app.Services.GetRequiredService<FileRegistry>();
        registry.RangeOffset.Should().Be(offset < 0 ? null : offset);
        registry.StatPolicy!.UseNativeRoots.Should().BeTrue();
        (registry.RangePolicy?.UseNativeRoots).Should().Be(offset < 0 ? null : true);
        if (status == 206) response.Content.Headers.ContentLength.Should().Be(content.Length);
        if (status == 416) response.Content.Headers.ContentRange!.ToString().Should().Be("bytes */16");
    }

    [Fact]
    public async Task ContentHeadIgnoresRangeAndChangedVersionFailsBeforeNativeRead()
    {
        using var app = await BuildAppAsync();
        var client = app.GetTestClient();
        client.DefaultRequestHeaders.Authorization = new("Test");
        var route = $"/api/v2/agents/3/{Guid.NewGuid():D}/filesystem/content?path=%2Fdata%2Fmovie.mp4&expectedVersion=";
        using var head = new HttpRequestMessage(HttpMethod.Head, route + "v1:test");
        head.Headers.TryAddWithoutValidation("Range", "bytes=99-");
        using var response = await client.SendAsync(head);
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        response.Content.Headers.ContentLength.Should().Be(16);
        (await client.GetAsync(route + "stale")).StatusCode.Should().Be(HttpStatusCode.PreconditionFailed);
        app.Services.GetRequiredService<FileRegistry>().RangeOffset.Should().BeNull();
    }

    [Fact]
    public async Task MoveRequiresWriteAndDeleteAndReportsPerItemPartialResults()
    {
        using var app = await BuildAppAsync();
        var client = app.GetTestClient();
        client.DefaultRequestHeaders.Authorization = new("TestLocal");
        client.DefaultRequestHeaders.Add("X-NetRatel-Account-Request", "1");
        var route = $"/api/v2/agents/3/{Guid.NewGuid():D}/filesystem/entries";
        var request = new GatewayFileSystemMutationRequest("move", [new("/data/a", "/target/a"), new("/data/bad", "/target/bad")]);
        var access = app.Services.GetRequiredService<FileAccess>();
        access.Permissions.Remove(NetRatelPermissions.FileDelete);
        (await client.PostAsJsonAsync(route, request)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        app.Services.GetRequiredService<FileRegistry>().MutatedPaths.Should().BeEmpty();
        access.Permissions.Add(NetRatelPermissions.FileDelete);
        using var response = await client.PostAsJsonAsync(route, request);
        var outcomes = await response.Content.ReadFromJsonAsync<GatewayFileSystemMutationResponse>();
        outcomes!.Items.Select(item => item.Outcome).Should().Equal("completed", "failed");
        var registry = app.Services.GetRequiredService<FileRegistry>();
        registry.MutatedPaths.Should().Equal("/data/a", "/data/bad");
        registry.LastPolicy!.UseNativeRoots.Should().BeTrue();
        registry.MovePolicy!.SourceAllowedRoots.Should().Equal("/data");
        registry.MovePolicy.DestinationAllowedRoots.Should().Equal("/target");
        (await client.PostAsJsonAsync(route.Replace("/agents/3/", "/agents/4/"), request)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task FileReaderCannotMutateAndFileWriterCanCreateWithoutDeleteAccess()
    {
        using var app = await BuildAppAsync();
        var client = app.GetTestClient();
        client.DefaultRequestHeaders.Authorization = new("TestLocal");
        client.DefaultRequestHeaders.Add("X-NetRatel-Account-Request", "1");
        var route = $"/api/v2/agents/3/{Guid.NewGuid():D}/filesystem";
        var access = app.Services.GetRequiredService<FileAccess>();
        access.Permissions.Remove(NetRatelPermissions.FileWrite);
        access.Permissions.Remove(NetRatelPermissions.FileDelete);

        var create = new GatewayFileSystemMutationRequest("create_file", [new("/data/new.txt")]);
        (await client.GetAsync(route + "?path=%2Fdata")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await client.PostAsJsonAsync(route + "/entries", create)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await client.PutAsync(route + "/content?path=%2Fdata%2Fnew.txt&replace=false", new StringContent("file")))
            .StatusCode.Should().Be(HttpStatusCode.Forbidden);

        access.Permissions.Add(NetRatelPermissions.FileWrite);
        (await client.PostAsJsonAsync(route + "/entries", create)).StatusCode.Should().Be(HttpStatusCode.OK);
        (await client.PutAsync(route + "/content?path=%2Fdata%2Fnew.txt&replace=false", new StringContent("file")))
            .StatusCode.Should().Be(HttpStatusCode.OK);
        (await client.PutAsync(route + "/content?path=%2Fdata%2Fnew.txt&replace=true&expectedVersion=v1:test", new StringContent("file")))
            .StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await client.PostAsJsonAsync(route + "/entries", new GatewayFileSystemMutationRequest("delete", [new("/data/new.txt")])))
            .StatusCode.Should().Be(HttpStatusCode.Forbidden);

        var registry = app.Services.GetRequiredService<FileRegistry>();
        registry.MutatedPaths.Should().Equal("/data/new.txt");
        registry.UploadPolicy!.UseNativeRoots.Should().BeTrue();
    }

    [Fact]
    public async Task OverlappingSelectionAndDescendantMoveAreRejectedBeforeAnyNativeMutation()
    {
        using var app = await BuildAppAsync();
        var client = app.GetTestClient();
        client.DefaultRequestHeaders.Authorization = new("Test");
        var route = $"/api/v2/agents/3/{Guid.NewGuid():D}/filesystem/entries";
        (await client.PostAsJsonAsync(route, new GatewayFileSystemMutationRequest("delete", [new("/data/a"), new("/data/a/b")], true)))
            .StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await client.PostAsJsonAsync(route, new GatewayFileSystemMutationRequest("move", [new("/data/a", "/data/a/b")])))
            .StatusCode.Should().Be(HttpStatusCode.BadRequest);
        app.Services.GetRequiredService<FileRegistry>().MutatedPaths.Should().BeEmpty();
    }

    [Fact]
    public async Task FolderMutationsUseSeparatePermissionsAndTheSelectedParentBoundary()
    {
        var agentId = Guid.NewGuid();
        using var app = await BuildAppAsync();
        var client = app.GetTestClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Test");
        var path = $"/api/v2/agents/3/{agentId:D}/filesystem/directory";
        var registry = app.Services.GetRequiredService<FileRegistry>();
        var access = app.Services.GetRequiredService<FileAccess>();
        var created = await client.PostAsJsonAsync(path, new GatewayFileSystemCreateDirectoryRequest("/data", "new folder"));
        created.StatusCode.Should().Be(HttpStatusCode.OK);
        registry.CreatedPaths.Should().Equal("/data/new folder");
        registry.LastPolicy!.AllowedRoots.Should().Equal("/data");
        access.Permissions.Remove(NetRatelPermissions.FileWrite);
        (await client.PostAsJsonAsync(path, new GatewayFileSystemCreateDirectoryRequest("/data", "denied"))).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        registry.CreatedPaths.Should().ContainSingle();
        (await client.DeleteAsync(path + "?path=%2Fdata%2Fempty")).StatusCode.Should().Be(HttpStatusCode.OK);
        registry.DeletedPaths.Should().Equal("/data/empty");
        access.Permissions.Remove(NetRatelPermissions.FileDelete);
        (await client.DeleteAsync(path + "?path=%2Fdata%2Fdenied")).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        registry.DeletedPaths.Should().ContainSingle();
    }

    [Fact]
    public async Task FolderActionsRejectOtherTenantsDeletedAgentsAndRootDeletionBeforeDispatch()
    {
        var agentId = Guid.NewGuid();
        using var app = await BuildAppAsync();
        var client = app.GetTestClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Test");
        var registry = app.Services.GetRequiredService<FileRegistry>();
        var directory = app.Services.GetRequiredService<FileAgentDirectory>();
        var path = $"/api/v2/agents/3/{agentId:D}/filesystem/directory";
        (await client.PostAsJsonAsync(path.Replace("/agents/3/", "/agents/4/", StringComparison.Ordinal),
            new GatewayFileSystemCreateDirectoryRequest("/data", "denied"))).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        directory.Deleted = true;
        (await client.PostAsJsonAsync(path, new GatewayFileSystemCreateDirectoryRequest("/data", "denied"))).StatusCode.Should().Be(HttpStatusCode.NotFound);
        directory.Deleted = false;
        (await client.DeleteAsync(path + "?path=%2F")).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        registry.CreatedPaths.Should().BeEmpty();
        registry.DeletedPaths.Should().BeEmpty();
    }

    [Fact]
    public async Task NonemptyFolderFailureRemainsAConflictWithAnActionableMessage()
    {
        using var app = await BuildAppAsync();
        var client = app.GetTestClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Test");
        app.Services.GetRequiredService<FileRegistry>().FailureCode = "directory_not_empty";
        var response = await client.DeleteAsync($"/api/v2/agents/3/{Guid.NewGuid():D}/filesystem/directory?path=%2Fdata%2Ffolder");
        response.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await response.Content.ReadAsStringAsync()).Should().Contain("Only empty folders can be deleted");
    }

    [Fact]
    public async Task FolderMutationsPreserveExactUnixNamesAndTheirParentBoundary()
    {
        using var app = await BuildAppAsync();
        var client = app.GetTestClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Test");
        var registry = app.Services.GetRequiredService<FileRegistry>();
        var route = $"/api/v2/agents/3/{Guid.NewGuid():D}/filesystem/directory";
        (await client.PostAsJsonAsync(route, new GatewayFileSystemCreateDirectoryRequest("/data ", "reports ")))
            .StatusCode.Should().Be(HttpStatusCode.OK);
        registry.CreatedPaths.Should().Equal("/data /reports ");
        registry.LastPolicy!.AllowedRoots.Should().Equal("/data ");
        (await client.DeleteAsync(route + "?path=" + Uri.EscapeDataString("/data/ "))).StatusCode.Should().Be(HttpStatusCode.OK);
        registry.DeletedPaths.Should().Equal("/data/ ");
        registry.LastPolicy!.AllowedRoots.Should().Equal("/data");
    }

    [Fact]
    public async Task FileList_UsesTheAgentIdGatewayRegistry()
    {
        var agentId = Guid.NewGuid();
        using var app = await BuildAppAsync();
        var client = app.GetTestClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Test");

        var response = await client.GetAsync($"/api/v2/agents/3/{agentId:D}/filesystem?path=%2Ftmp");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var payload = await response.Content.ReadFromJsonAsync<GatewayFileSystemListResponse>();
        payload!.TenantId.Should().Be(3);
        payload.AgentId.Should().Be(agentId);
        payload.Authority.Should().Be("akka");
        payload.Entries.Should().ContainSingle(entry => entry.Name == "gateway.txt");
    }

    [Theory]
    [InlineData("TestOidc", true)]
    [InlineData("TestOidcApi", false)]
    [InlineData("TestLocal", true)]
    [InlineData("TestIntegration", false)]
    [InlineData("TestService", false)]
    public async Task FileList_SelectsNativeRootsOnlyForInteractiveAccountsWithTargetPermission(string auth, bool nativeRoots)
    {
        using var app = await BuildAppAsync();
        var client = app.GetTestClient();
        client.DefaultRequestHeaders.Authorization = auth switch
        {
            "TestOidc" => new("Bearer", app.Services.GetRequiredService<FileBrowserOidcCredential>().Wrap(CreateTestOidcToken())),
            "TestOidcApi" => new("Bearer", CreateTestOidcToken()),
            _ => new(auth)
        };
        var registry = app.Services.GetRequiredService<FileRegistry>();
        var access = app.Services.GetRequiredService<FileAccess>();
        var route = $"/api/v2/agents/3/{Guid.NewGuid():D}/filesystem?path=%2Fdata";
        (await client.GetAsync(route)).StatusCode.Should().Be(HttpStatusCode.OK);
        (registry.LastPolicy?.UseNativeRoots ?? false).Should().Be(nativeRoots);
        registry.ListCount.Should().Be(1);
        (await client.GetAsync(route.Replace("/agents/3/", "/agents/4/", StringComparison.Ordinal))).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        access.Permissions.Remove(NetRatelPermissions.FileRead);
        (await client.GetAsync(route)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        registry.ListCount.Should().Be(1);
    }

    [Fact]
    public async Task DelegatedMcpAdmissionCannotUseOrdinaryFileEndpoints()
    {
        using var app = await BuildAppAsync(delegated: true);
        var client = app.GetTestClient();
        client.DefaultRequestHeaders.Authorization = new("TestLocal");
        var route = $"/api/v2/agents/3/{Guid.NewGuid():D}/filesystem?path=%2Fdata";
        (await client.GetAsync(route)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        app.Services.GetRequiredService<FileRegistry>().ListCount.Should().Be(0);
    }

    [Fact]
    public async Task FileList_EmitsBoundedAkkaAuthorityMetrics()
    {
        var measurements = new ConcurrentQueue<(string Name, Dictionary<string, object?> Tags)>();
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, meterListener) =>
        {
            if (instrument.Meter.Name == NetRatelAkkaTelemetry.MeterName &&
                (instrument.Name == "akka_authority_requests_total" ||
                 instrument.Name == "akka_filebrowser_authority_events_total"))
            {
                meterListener.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<long>((instrument, _, tags, _) =>
        {
            var captured = new Dictionary<string, object?>(StringComparer.Ordinal);
            foreach (var tag in tags)
            {
                captured[tag.Key] = tag.Value;
            }

            measurements.Enqueue((instrument.Name, captured));
        });
        listener.Start();

        var agentId = Guid.NewGuid();
        using var app = await BuildAppAsync();
        var client = app.GetTestClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Test");

        var response = await client.GetAsync($"/api/v2/agents/3/{agentId:D}/filesystem?path=%2Ftmp");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var capturedMeasurements = measurements.ToArray();
        foreach (var measurement in capturedMeasurements.Where(item =>
                     item.Tags.TryGetValue("feature", out var feature) && Equals(feature, "file-browser")))
        {
            measurement.Tags.Should().Contain(new Dictionary<string, object?>
            {
                ["authority"] = "akka",
                ["feature"] = "file-browser",
                ["environment"] = "dev"
            });
        }

        capturedMeasurements.Should().Contain(item => item.Name == "akka_authority_requests_total" &&
            Equals(item.Tags["feature"], "file-browser"));
        capturedMeasurements.Should().Contain(item => item.Name == "akka_filebrowser_authority_events_total" &&
            Equals(item.Tags["feature"], "file-browser"));
    }

    [Theory]
    [InlineData("directory_not_found", HttpStatusCode.NotFound)]
    [InlineData("access_denied", HttpStatusCode.Forbidden)]
    [InlineData("io_failure", HttpStatusCode.Conflict)]
    public async Task FileList_MapsExpectedRemoteFailuresToStructuredProblemDetails(string failureCode, HttpStatusCode expectedStatus)
    {
        var agentId = Guid.NewGuid();
        using var app = await BuildAppAsync();
        app.Services.GetRequiredService<FileRegistry>().FailureCode = failureCode;
        var client = app.GetTestClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Test");

        var response = await client.GetAsync($"/api/v2/agents/3/{agentId:D}/filesystem?path=%2Ftmp");

        response.StatusCode.Should().Be(expectedStatus);
        var body = await response.Content.ReadAsStringAsync();
        body.Should().Contain($"\"code\":\"{failureCode}\"");
    }

    [Theory]
    [InlineData("GET", "/capabilities")]
    [InlineData("GET", "/lifecycle/sessions/7119c607-9607-4c96-8a91-0a36afaab9d5/ice-configuration")]
    [InlineData("POST", "/lifecycle/sessions")]
    public async Task RetiredRemoteSupportRequiresOperatorAuthorizationAndReturnsUpgradeRequired(string method, string path)
    {
        using var app = await BuildAppAsync();
        using var client = app.GetTestClient();
        var url = $"/api/v2/agents/3/{Guid.NewGuid():D}/remote-support/v2{path}";
        using var unauthenticated = await client.SendAsync(new(new HttpMethod(method), url));
        unauthenticated.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Test");

        using var retired = await client.SendAsync(new(new HttpMethod(method), url));
        retired.StatusCode.Should().Be(HttpStatusCode.Gone);
        (await retired.Content.ReadAsStringAsync()).Should().Contain("remote_support_upgrade_required");
        retired.Headers.CacheControl!.NoStore.Should().BeTrue();
    }

    [Fact]
    public async Task RoutedFileContentPreservesRangeHeadAndReceivingAuthorization()
    {
        var ct = TestContext.Current.CancellationToken;
        using var key = ECDsa.Create();
        using var certificate = new CertificateRequest("CN=synthetic-file-peer", key, HashAlgorithmName.SHA256)
            .CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddHours(1));
        using var peer = new GatewayCapabilityReadRouterTests.PeerTransport(certificate);
        var clientKey = new ClientKey(3, Guid.NewGuid());
        var agentConnection = new OwnerKey(clientKey, Guid.NewGuid(), 53);
        var lease = new GatewayCapabilityLease(agentConnection, GatewayCapability.File, Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), 3);
        var ingressReplica = Guid.NewGuid();
        var ingressInstance = Guid.NewGuid();
        var ingressPeers = new Dictionary<Guid, (Uri, HttpMessageInvoker)>
        {
            [lease.ReplicaId] = (new Uri("https://owner.test"), new HttpMessageInvoker(peer, disposeHandler: false))
        };
        var ownerPeers = new Dictionary<Guid, (Uri, HttpMessageInvoker)>();
        Task<GatewayCapabilityLease?> Lookup(ClientKey target, GatewayCapability capability, CancellationToken _) =>
            Task.FromResult(target == clientKey && capability == GatewayCapability.File ? lease : null);
        GatewayCapabilityRouter Router(IServiceProvider services, Guid replica, Guid instance,
            IReadOnlyDictionary<Guid, (Uri Address, HttpMessageInvoker Transport)> peers) =>
            new(replica, instance, GatewayCapabilityReadRouterTests.PrivatePort, peers, Lookup,
                services.GetRequiredService<IHttpForwarder>(), services.GetRequiredService<ILogger<GatewayCapabilityRouter>>());

        using var ingress = await BuildAppAsync(routerFactory: services => Router(services, ingressReplica, ingressInstance, ingressPeers));
        using var owner = await BuildAppAsync(routerFactory: services => Router(services, lease.ReplicaId, lease.InstanceId, ownerPeers));
        peer.Connect(owner.GetTestServer());
        var ownerFiles = owner.Services.GetRequiredService<FileRegistry>();
        ownerFiles.RegistrationId = lease.RegistrationId;
        var ingressFiles = ingress.Services.GetRequiredService<FileRegistry>();
        using var api = ingress.GetTestClient();
        api.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("TestLocal");

        var directory = $"/api/v2/agents/{clientKey.TenantId}/{clientKey.AgentId:D}/filesystem";
        var url = directory + "/content?path=%2Ftmp%2Fgateway.txt&expectedVersion=v1%3Atest";

        using var list = await api.GetAsync(directory + "?path=%2Ftmp", ct);
        list.StatusCode.Should().Be(HttpStatusCode.OK);
        (await list.Content.ReadAsStringAsync(ct)).Should().Contain("gateway.txt");
        ownerFiles.ListCount.Should().Be(1);
        ingressFiles.ListCount.Should().Be(0);
        ownerFiles.LastPolicy!.UseNativeRoots.Should().BeTrue();

        using var stat = await api.GetAsync(directory + "/stat?path=%2Ftmp%2Fgateway.txt", ct);
        stat.StatusCode.Should().Be(HttpStatusCode.OK);
        (await stat.Content.ReadAsStringAsync(ct)).Should().Contain("v1:test");

        using var wholeFile = await api.GetAsync(directory + "/file?path=%2Ftmp%2Fgateway.txt", ct);
        wholeFile.StatusCode.Should().Be(HttpStatusCode.OK);
        (await wholeFile.Content.ReadAsStringAsync(ct)).Should().Be("0123456789abcdef");
        ownerFiles.FullReadCount.Should().Be(1);
        ingressFiles.FullReadCount.Should().Be(0);

        using var getRange = new HttpRequestMessage(HttpMethod.Get, url);
        getRange.Headers.Range = new RangeHeaderValue(4, 7);
        using var ranged = await api.SendAsync(getRange, ct);
        ranged.StatusCode.Should().Be(HttpStatusCode.PartialContent);
        ranged.Content.Headers.ContentRange!.ToString().Should().Be("bytes 4-7/16");
        ranged.Content.Headers.ContentLength.Should().Be(4);
        (await ranged.Content.ReadAsStringAsync(ct)).Should().Be("4567");
        ownerFiles.RangeOffset.Should().Be(4);
        ownerFiles.RangePolicy!.UseNativeRoots.Should().BeTrue();

        using var head = new HttpRequestMessage(HttpMethod.Head, url);
        head.Headers.Range = new RangeHeaderValue(99, null);
        using var metadata = await api.SendAsync(head, ct);
        metadata.StatusCode.Should().Be(HttpStatusCode.OK);
        metadata.Content.Headers.ContentLength.Should().Be(16);
        (await metadata.Content.ReadAsStringAsync(ct)).Should().BeEmpty();

        using var outside = new HttpRequestMessage(HttpMethod.Get, url);
        outside.Headers.Range = new RangeHeaderValue(16, null);
        using var unsatisfiable = await api.SendAsync(outside, ct);
        unsatisfiable.StatusCode.Should().Be(HttpStatusCode.RequestedRangeNotSatisfiable);
        unsatisfiable.Content.Headers.ContentRange!.ToString().Should().Be("bytes */16");
        ownerFiles.RangeReadCount.Should().Be(1);

        using var rangedWithValidator = new HttpRequestMessage(HttpMethod.Get, url);
        rangedWithValidator.Headers.Range = new RangeHeaderValue(4, 7);
        rangedWithValidator.Headers.TryAddWithoutValidation("If-Range", ranged.Headers.ETag!.ToString());
        using var full = await api.SendAsync(rangedWithValidator, ct);
        full.StatusCode.Should().Be(HttpStatusCode.OK);
        full.Content.Headers.ContentLength.Should().Be(16);
        (await full.Content.ReadAsStringAsync(ct)).Should().Be("0123456789abcdef");
        ownerFiles.RangeOffset.Should().Be(0);
        ownerFiles.RangeReadCount.Should().Be(2);

        owner.Services.GetRequiredService<FileAccess>().Permissions.Remove(NetRatelPermissions.FileRead);
        using var denied = await api.GetAsync(url, ct);
        denied.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        ownerFiles.RangeReadCount.Should().Be(2);
        ingressFiles.RangeReadCount.Should().Be(0);
        peer.Sends.Should().Be(8);
    }

    [Fact]
    public async Task RoutedFileMutationsPreserveStreamAndStopBatchAtOwnerChange()
    {
        var ct = TestContext.Current.CancellationToken;
        using var key = ECDsa.Create();
        using var certificate = new CertificateRequest("CN=synthetic-file-mutation-peer", key, HashAlgorithmName.SHA256)
            .CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddHours(1));
        using var peer = new GatewayCapabilityReadRouterTests.PeerTransport(certificate);
        var target = new ClientKey(3, Guid.NewGuid());
        var a = Guid.NewGuid();
        var aInstance = Guid.NewGuid();
        var b = Guid.NewGuid();
        var bInstance = Guid.NewGuid();
        var lease = new GatewayCapabilityLease(new OwnerKey(target, Guid.NewGuid(), 53), GatewayCapability.File, b, bInstance, Guid.NewGuid(), 10);
        var current = lease;
        var fence = new FileMutationTestFence(() => current);
        using var relay = new FileResponseLossTransport(peer);
        GatewayCapabilityRouter Router(IServiceProvider services, Guid id, Guid instance, bool ingress) => new(
            id, instance, GatewayCapabilityReadRouterTests.PrivatePort,
            ingress ? new Dictionary<Guid, (Uri, HttpMessageInvoker)> { [b] = (new Uri("https://owner.test"), new HttpMessageInvoker(relay, false)) }
                : new Dictionary<Guid, (Uri, HttpMessageInvoker)>(),
            (client, capability, _) => Task.FromResult<GatewayCapabilityLease?>(client == target && capability == GatewayCapability.File ? current : null),
            services.GetRequiredService<IHttpForwarder>(), services.GetRequiredService<ILogger<GatewayCapabilityRouter>>());
        using var ingress = await BuildAppAsync(routerFactory: s => Router(s, a, aInstance, true), enqueueFence: fence);
        using var owner = await BuildAppAsync(routerFactory: s => Router(s, b, bInstance, false), enqueueFence: fence);
        peer.Connect(owner.GetTestServer());
        var local = ingress.Services.GetRequiredService<FileRegistry>();
        var remote = owner.Services.GetRequiredService<FileRegistry>();
        remote.RegistrationId = lease.RegistrationId;
        remote.AvailabilityOverride = new GatewayFileGatewayAvailability(lease.Owner.ConnectionId, (ulong)lease.Owner.Epoch,
            ["file-policy-roots-v1", "file-write-conditional-v1"], DateTimeOffset.UtcNow) { RegistrationId = lease.RegistrationId };
        using var api = ingress.GetTestClient();
        api.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("TestLocal");
        var root = $"/api/v2/agents/3/{target.AgentId:D}/filesystem";
        var upload = root + "/content?path=%2Fdata%2Ffile.txt&replace=true&expectedVersion=v1%3Atest";
        using var noCookie = await api.PutAsync(upload, new StringContent("denied"), ct);
        noCookie.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        remote.MutationRegistrations.Should().BeEmpty();
        api.DefaultRequestHeaders.Add("X-NetRatel-Account-Request", "1");
        ingress.Services.GetRequiredService<FileAccess>().Permissions.Remove(NetRatelPermissions.FileWrite);
        using var denied = await api.PutAsync(upload, new StringContent("denied"), ct);
        denied.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        remote.MutationRegistrations.Should().BeEmpty();
        ingress.Services.GetRequiredService<FileAccess>().Permissions.Add(NetRatelPermissions.FileWrite);
        owner.Services.GetRequiredService<FileAccess>().Permissions.Remove(NetRatelPermissions.FileDelete);
        using var ownerDenied = await api.PutAsync(upload, new StringContent("denied at owner"), ct);
        ownerDenied.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        remote.MutationRegistrations.Should().BeEmpty();
        owner.Services.GetRequiredService<FileAccess>().Permissions.Add(NetRatelPermissions.FileDelete);
        using var streamed = new StreamContent(new NonSeekableFileStream("streamed file contents"u8.ToArray()));
        using var uploaded = await api.PutAsync(upload, streamed, ct);
        uploaded.StatusCode.Should().Be(HttpStatusCode.OK, await uploaded.Content.ReadAsStringAsync(ct));
        remote.UploadedVersion.Should().Be("v1:test");
        remote.UploadedBytes.Should().Equal("streamed file contents"u8.ToArray());
        remote.MutationRegistrations.Should().ContainSingle().Which.Should().Be(lease.RegistrationId);
        local.MutationRegistrations.Should().BeEmpty();
        using var stale = await api.PutAsync(upload.Replace("v1%3Atest", "old"), new StringContent("changed"), ct);
        stale.StatusCode.Should().Be(HttpStatusCode.PreconditionFailed);
        remote.UploadedBytes.Should().Equal("streamed file contents"u8.ToArray());

        using var oversized = new HttpRequestMessage(HttpMethod.Put, upload) { Content = new ByteArrayContent([]) };
        oversized.Content.Headers.ContentLength = 16L * 1024 * 1024 * 1024 + 1;
        using var rejected = await api.SendAsync(oversized, ct);
        rejected.StatusCode.Should().Be(HttpStatusCode.RequestEntityTooLarge);
        remote.MutationRegistrations.Should().HaveCount(2);

        remote.OnMutation = () => current = lease with { ReplicaId = a, InstanceId = aInstance, RegistrationId = Guid.NewGuid(), Generation = 11 };
        var batch = new GatewayFileSystemMutationRequest("move", [new("/data/a", "/target/a"), new("/data/b", "/target/b")]);
        using var response = await api.PostAsJsonAsync(root + "/entries", batch, ct);
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var result = await response.Content.ReadFromJsonAsync<GatewayFileSystemMutationResponse>(cancellationToken: ct);
        result!.Items.Select(item => item.Outcome).Should().Equal("completed", "cancelled");
        result.Items.Last().Code.Should().Be("not_dispatched");
        remote.MutatedPaths.Should().Equal("/data/a");
        local.MutatedPaths.Should().BeEmpty();

        current = lease with { RegistrationId = Guid.NewGuid(), Generation = 12 };
        remote.RegistrationId = current.RegistrationId;
        remote.AvailabilityOverride = new GatewayFileGatewayAvailability(current.Owner.ConnectionId, (ulong)current.Owner.Epoch,
            ["file-policy-roots-v1", "file-write-conditional-v1"], DateTimeOffset.UtcNow) { RegistrationId = current.RegistrationId };
        remote.OnMutation = null;
        var priorSends = peer.Sends;
        relay.LoseNextResponse = true;
        using var lost = await api.PutAsync(upload, new StringContent("not retried"), ct);
        lost.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await lost.Content.ReadAsStringAsync(ct)).Should().Contain("outcome_unknown");
        peer.Sends.Should().Be(priorSends + 1);
        remote.MutationRegistrations.Should().HaveCount(4);
        remote.UploadedBytes.Should().Equal("not retried"u8.ToArray());
        local.MutationRegistrations.Should().BeEmpty();
    }

    private sealed class FileMutationTestFence(Func<GatewayCapabilityLease> current) : IGatewayCapabilityEnqueueFence
    {
        public async Task<TResult?> EnqueueOnCurrentAsync<TResult>(GatewayCapabilityLease lease, Func<CancellationToken, Task<TResult>> enqueue, CancellationToken ct) where TResult : class =>
            lease == current() ? await enqueue(ct) : null;
    }

    private sealed class FileResponseLossTransport(HttpMessageHandler peer) : HttpMessageHandler
    {
        private readonly HttpMessageInvoker _peer = new(peer, disposeHandler: false);
        public bool LoseNextResponse { get; set; }
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var response = await _peer.SendAsync(request, ct);
            if (!LoseNextResponse) return response;
            LoseNextResponse = false;
            response.Dispose();
            throw new IOException("Simulated lost successful peer response.");
        }
        protected override void Dispose(bool disposing) { if (disposing) _peer.Dispose(); base.Dispose(disposing); }
    }

    private sealed class NonSeekableFileStream(byte[] data) : MemoryStream(data)
    {
        public override bool CanSeek => false;
    }

    private static string CreateTestOidcToken() => new JwtSecurityTokenHandler().WriteToken(new JwtSecurityToken(
        TestOidcIssuer, TestOidcAudience, [new("sub", "test-account")], expires: DateTime.UtcNow.AddMinutes(5),
        signingCredentials: new SigningCredentials(TestOidcKey, SecurityAlgorithms.HmacSha256)));

    private static async Task<IHost> BuildAppAsync(bool delegated = false,
        Func<IServiceProvider, GatewayCapabilityRouter>? routerFactory = null,
        IGatewayCapabilityEnqueueFence? enqueueFence = null)
    {
        var builder = Host.CreateDefaultBuilder();
        builder.ConfigureWebHost(web =>
        {
            web.UseEnvironment(Environments.Development);
            web.UseTestServer();
            web.ConfigureServices(services =>
            {
                services.AddRouting();
                if (routerFactory is not null)
                {
                    services.AddHttpForwarder();
                    services.AddSingleton(routerFactory);
                    if (enqueueFence is not null) services.AddSingleton(enqueueFence);
                }
                services.AddDataProtection().UseEphemeralDataProtectionProvider();
                services.AddSingleton<FileBrowserOidcCredential>();
                services.AddAuthentication("FileTest")
                    .AddPolicyScheme("FileTest", null, options => options.ForwardDefaultSelector = context =>
                        context.Request.Headers.Authorization.ToString().StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) ? "Oidc" : "Test")
                    .AddScheme<AuthenticationSchemeOptions, TestAuthHandler>("Test", _ => { })
                    .AddJwtBearer("Oidc", options =>
                    {
                        options.TokenValidationParameters = new TokenValidationParameters
                        {
                            ValidAudience = TestOidcAudience,
                            ValidIssuer = TestOidcIssuer,
                            IssuerSigningKey = TestOidcKey,
                            AuthenticationType = "Oidc"
                        };
                        options.Events.OnMessageReceived = FileBrowserOidcAuthentication.ReadTokenAsync;
                    });
                services.AddAuthorization(policyOptions =>
                {
                    policyOptions.DefaultPolicy = new AuthorizationPolicyBuilder().RequireAuthenticatedUser()
                        .RequireAssertion(context => !context.User.HasClaim("netratel_explicit_access", "true")).Build();
                    policyOptions.AddPolicy("FileReader", policy => policy.RequireAuthenticatedUser());
                    policyOptions.AddPolicy("FileWriter", policy => policy.RequireAuthenticatedUser());
                    policyOptions.AddPolicy("FileDeleter", policy => policy.RequireAuthenticatedUser());
                    policyOptions.AddPolicy(AgentFileGatewayEndpoints.EntryMutationPolicy, AgentFileGatewayEndpoints.ConfigureEntryMutationPolicy);
                    policyOptions.AddPolicy("RemoteSupportOperator", policy => policy.RequireAuthenticatedUser());
                    policyOptions.AddPolicy(AgentRemoteSupportV3Endpoints.AuthorizationPolicy, policy => policy.RequireAuthenticatedUser());
                });
                services.AddSingleton<FileRegistry>();
                services.AddSingleton<IAgentFileGatewaySessionRegistry>(provider => provider.GetRequiredService<FileRegistry>());
                services.AddSingleton<FileAccess>();
                services.AddSingleton<IEffectiveAccessService>(provider => provider.GetRequiredService<FileAccess>());
                services.AddSingleton<FileAgentDirectory>();
                services.AddSingleton<IAgentManagementService>(provider => provider.GetRequiredService<FileAgentDirectory>());
                services.AddSingleton(TimeProvider.System);
                services.AddSingleton(new NetRatelAkkaOptions());
            });
            web.Configure(app =>
            {
                app.UseRouting();
                app.UseAuthentication();
                if (delegated)
                    app.Use((context, next) =>
                    {
                        context.Items[McpOperatorDelegationMiddleware.HttpContextItemKey] = true;
                        return next(context);
                    });
                app.UseAuthorization();
                if (app.ApplicationServices.GetService<GatewayCapabilityRouter>() is { } router)
                    app.Use((context, next) => GatewayCapabilityRouter.Handles(context)
                        ? router.InvokeAsync(context, next) : next(context));
                app.UseEndpoints(endpoints =>
                {
                    endpoints.MapAgentFileGatewayEndpoints();
                    endpoints.MapRetiredRemoteSupportV2Endpoints();
                });
            });
        });
        return await builder.StartAsync();
    }

    private sealed class FileRegistry : IAgentFileGatewaySessionRegistry, IAgentFileRegistrationBoundReads, IAgentFileRegistrationBoundMutations
    {
        public string? FailureCode { get; set; }
        public List<string> CreatedPaths { get; } = [];
        public List<string> DeletedPaths { get; } = [];
        public List<string> MutatedPaths { get; } = [];
        public long? RangeOffset { get; private set; }
        public Guid RegistrationId { get; set; } = Guid.NewGuid();
        public int RangeReadCount { get; private set; }
        public int FullReadCount { get; private set; }
        public int ListCount { get; private set; }
        public GatewayFileAccessPolicy? LastPolicy { get; private set; }
        public GatewayFileAccessPolicy? StatPolicy { get; private set; }
        public GatewayFileAccessPolicy? RangePolicy { get; private set; }
        public GatewayFileAccessPolicy? UploadPolicy { get; private set; }
        public GatewayFileMoveCopyAccessPolicy? MovePolicy { get; private set; }
        public List<Guid> MutationRegistrations { get; } = [];
        public byte[]? UploadedBytes { get; private set; }
        public string? UploadedVersion { get; private set; }
        public Action? OnMutation { get; set; }
        public GatewayFileGatewayAvailability? AvailabilityOverride { get; set; }

        public GatewayFileGatewayAvailability? GetAvailability(ClientKey client) => AvailabilityOverride ?? new(Guid.NewGuid(), 1,
            ["file-create-directory-v1", "file-delete-directory-v1", "file-delete-v1", "file-policy-roots-v1", "file-read-range-v1"], DateTimeOffset.UtcNow) { RegistrationId = RegistrationId };
        public Task<GatewayFileMetadata> StatAsync(ClientKey client, string path, CancellationToken cancellationToken) =>
            Task.FromResult(new GatewayFileMetadata(path, false, 16, DateTimeOffset.UtcNow, "application/octet-stream") { ObservedVersion = "v1:test" });
        public Task<GatewayFileMetadata> StatAsync(ClientKey client, string path, GatewayFileAccessPolicy accessPolicy, CancellationToken cancellationToken)
        {
            StatPolicy = accessPolicy;
            return StatAsync(client, path, cancellationToken);
        }
        public Task<GatewayFileReadOperation> ReadRangeAsync(ClientKey client, string path, long offset, long length,
            string expectedVersion, CancellationToken cancellationToken)
        {
            RangeOffset = offset;
            RangeReadCount++;
            return CreateFileRead("0123456789abcdef"u8.ToArray().AsMemory((int)offset, (int)length));
        }

        private static Task<GatewayFileReadOperation> CreateFileRead(ReadOnlyMemory<byte> content)
        {
            var chunks = Channel.CreateBounded<ReadOnlyMemory<byte>>(1);
            chunks.Writer.TryWrite(content);
            chunks.Writer.Complete();
            return Task.FromResult(new GatewayFileReadOperation(chunks.Reader, Task.CompletedTask, (_, _) => Task.CompletedTask));
        }
        public Task<GatewayFileReadOperation> ReadRangeAsync(ClientKey client, string path, long offset, long length,
            string expectedVersion, GatewayFileAccessPolicy accessPolicy, CancellationToken cancellationToken)
        {
            RangePolicy = accessPolicy;
            return ReadRangeAsync(client, path, offset, length, expectedVersion, cancellationToken);
        }
        public Task WriteConditionalAsync(ClientKey client, string path, Stream source, bool createOnly, string expectedVersion,
            GatewayFileAccessPolicy accessPolicy, CancellationToken cancellationToken)
        {
            UploadPolicy = accessPolicy;
            return Task.CompletedTask;
        }
        public Task<long> MutateEntryAsync(ClientKey client, string operation, string path, string? destinationPath,
            GatewayFileAccessPolicy policy, GatewayFileMoveCopyAccessPolicy? movePolicy, CancellationToken cancellationToken)
        {
            MutatedPaths.Add(path);
            LastPolicy = policy;
            MovePolicy = movePolicy;
            return path.EndsWith("bad", StringComparison.Ordinal) ? Task.FromException<long>(new AgentFileGatewayOperationException("path_already_exists")) : Task.FromResult(1L);
        }
        public Task CreateDirectoryAsync(ClientKey client, string path, GatewayFileAccessPolicy accessPolicy, CancellationToken cancellationToken)
        {
            CreatedPaths.Add(path);
            LastPolicy = accessPolicy;
            return Task.CompletedTask;
        }
        public Task DeleteDirectoryAsync(ClientKey client, string path, GatewayFileAccessPolicy accessPolicy, CancellationToken cancellationToken)
        {
            DeletedPaths.Add(path);
            LastPolicy = accessPolicy;
            return FailureCode is { } code ? Task.FromException(new AgentFileGatewayOperationException(code)) : Task.CompletedTask;
        }

        private void RequireRegistration(ClientKey client, Guid registration)
        {
            if (registration != RegistrationId) throw new AgentFileGatewaySessionUnavailableException(client);
        }

        Task<Task> IAgentFileRegistrationBoundMutations.WriteConditionalAsync(ClientKey client, Guid registration, string path, Stream source, bool createOnly, string expectedVersion, GatewayFileAccessPolicy? policy, CancellationToken ct)
        {
            RequireRegistration(client, registration);
            MutationRegistrations.Add(registration);
            UploadPolicy = policy;
            UploadedVersion = expectedVersion;
            return Task.FromResult(CaptureConditionalAsync(source, expectedVersion, ct));
        }
        private async Task CaptureConditionalAsync(Stream source, string expectedVersion, CancellationToken ct)
        {
            if (expectedVersion != "v1:test") throw new AgentFileGatewayOperationException("file_changed");
            using var buffer = new MemoryStream();
            await source.CopyToAsync(buffer, ct);
            UploadedBytes = buffer.ToArray();
        }
        Task<Task<long>> IAgentFileRegistrationBoundMutations.MutateEntryAsync(ClientKey client, Guid registration, string operation, string path, string? destination, GatewayFileAccessPolicy policy, GatewayFileMoveCopyAccessPolicy? movePolicy, CancellationToken ct)
        {
            RequireRegistration(client, registration);
            MutationRegistrations.Add(registration);
            var result = MutateEntryAsync(client, operation, path, destination, policy, movePolicy, ct);
            OnMutation?.Invoke();
            return Task.FromResult(result);
        }
        Task<Task> IAgentFileRegistrationBoundMutations.CreateDirectoryAsync(ClientKey client, Guid registration, string path, GatewayFileAccessPolicy policy, CancellationToken ct)
        { RequireRegistration(client, registration); MutationRegistrations.Add(registration); return Task.FromResult(CreateDirectoryAsync(client, path, policy, ct)); }
        Task<Task> IAgentFileRegistrationBoundMutations.DeleteDirectoryAsync(ClientKey client, Guid registration, string path, GatewayFileAccessPolicy policy, CancellationToken ct)
        { RequireRegistration(client, registration); MutationRegistrations.Add(registration); return Task.FromResult(DeleteDirectoryAsync(client, path, policy, ct)); }
        Task<Task> IAgentFileRegistrationBoundMutations.DeleteAsync(ClientKey client, Guid registration, string path, GatewayFileAccessPolicy policy, CancellationToken ct) => throw new NotSupportedException();
        Task<Task> IAgentFileRegistrationBoundMutations.WriteAsync(ClientKey client, Guid registration, string path, Stream source, GatewayFileAccessPolicy? policy, CancellationToken ct) => throw new NotSupportedException();
        Task<Task> IAgentFileRegistrationBoundMutations.CopyAsync(ClientKey client, Guid registration, string source, string destination, GatewayFileMoveCopyAccessPolicy policy, CancellationToken ct) => throw new NotSupportedException();
        Task<Task> IAgentFileRegistrationBoundMutations.MoveAsync(ClientKey client, Guid registration, string source, string destination, GatewayFileMoveCopyAccessPolicy policy, CancellationToken ct) => throw new NotSupportedException();

        GatewayFileGatewayAvailability IAgentFileRegistrationBoundReads.GetAvailability(ClientKey client, Guid registration)
        {
            RequireRegistration(client, registration);
            return GetAvailability(client)! with { RegistrationId = registration };
        }

        Task<IReadOnlyList<GatewayFileEntry>> IAgentFileRegistrationBoundReads.RootsAsync(ClientKey client, Guid registration,
            GatewayFileAccessPolicy? accessPolicy, CancellationToken cancellationToken) => throw new NotSupportedException();

        Task<IReadOnlyList<GatewayFileEntry>> IAgentFileRegistrationBoundReads.ListAsync(ClientKey client, Guid registration,
            string path, int pageSize, GatewayFileAccessPolicy? accessPolicy, CancellationToken cancellationToken)
        {
            RequireRegistration(client, registration);
            return accessPolicy is not null ? ListAsync(client, path, pageSize, accessPolicy, cancellationToken)
                : ListAsync(client, path, pageSize, cancellationToken);
        }

        Task<GatewayFileMetadata> IAgentFileRegistrationBoundReads.StatAsync(ClientKey client, Guid registration,
            string path, GatewayFileAccessPolicy? accessPolicy, CancellationToken cancellationToken)
        {
            RequireRegistration(client, registration);
            return accessPolicy is not null ? StatAsync(client, path, accessPolicy, cancellationToken)
                : StatAsync(client, path, cancellationToken);
        }

        Task<GatewayFileReadOperation> IAgentFileRegistrationBoundReads.ReadAsync(ClientKey client, Guid registration,
            string path, GatewayFileAccessPolicy? accessPolicy, CancellationToken cancellationToken)
        {
            RequireRegistration(client, registration);
            FullReadCount++;
            return CreateFileRead("0123456789abcdef"u8.ToArray());
        }

        Task<GatewayFileReadOperation> IAgentFileRegistrationBoundReads.ReadRangeAsync(ClientKey client, Guid registration,
            string path, long offset, long length, string expectedVersion, GatewayFileAccessPolicy? accessPolicy,
            CancellationToken cancellationToken)
        {
            RequireRegistration(client, registration);
            return accessPolicy is not null ? ReadRangeAsync(client, path, offset, length, expectedVersion, accessPolicy, cancellationToken)
                : ReadRangeAsync(client, path, offset, length, expectedVersion, cancellationToken);
        }

        public AgentFileGatewayRegistration Register(ClientKey client, Guid connectionId, ulong connectionEpoch) => throw new NotSupportedException();
        public Task<IReadOnlyList<GatewayFileEntry>> ListAsync(ClientKey client, string path, int pageSize, CancellationToken cancellationToken)
        {
            ListCount++;
            return FailureCode is { } failureCode
                ? Task.FromException<IReadOnlyList<GatewayFileEntry>>(new AgentFileGatewayOperationException(failureCode))
                : Task.FromResult<IReadOnlyList<GatewayFileEntry>>([new("gateway.txt", "/tmp/gateway.txt", false, 7)]);
        }
        public Task<IReadOnlyList<GatewayFileEntry>> ListAsync(ClientKey client, string path, int pageSize,
            GatewayFileAccessPolicy accessPolicy, CancellationToken cancellationToken)
        {
            LastPolicy = accessPolicy;
            return ListAsync(client, path, pageSize, cancellationToken);
        }
        public Task<GatewayFileReadOperation> ReadAsync(ClientKey client, string path, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task WriteAsync(ClientKey client, string path, Stream source, CancellationToken cancellationToken) => Task.CompletedTask;
        public bool TryAccept(ClientKey client, NetRatel.AgentGateway.Contracts.V1.FileRequestAccepted accepted) => false;
        public bool TryAddPage(ClientKey client, NetRatel.AgentGateway.Contracts.V1.FileListPage page) => false;
        public Task<bool> TryAddReadChunkAsync(ClientKey client, NetRatel.AgentGateway.Contracts.V1.FileTransferChunk chunk, CancellationToken cancellationToken) => Task.FromResult(false);
        public bool TryComplete(ClientKey client, NetRatel.AgentGateway.Contracts.V1.FileRequestCompleted completed) => false;
        public bool TryFail(ClientKey client, NetRatel.AgentGateway.Contracts.V1.FileRequestFailed failed) => false;
    }

    private sealed class FileAccess : IEffectiveAccessService
    {
        public HashSet<string> Permissions { get; } = [NetRatelPermissions.FileRead, NetRatelPermissions.FileWrite, NetRatelPermissions.FileDelete];
        public Task<bool> AuthorizeAsync(ClaimsPrincipal principal, string permission, int? tenantId, CancellationToken cancellationToken = default) =>
            Task.FromResult(tenantId == 3 && Permissions.Contains(permission));
        public Task<EffectiveAccessSnapshot> GetSnapshotAsync(ClaimsPrincipal principal, int? tenantId, CancellationToken cancellationToken = default) =>
            Task.FromResult(new EffectiveAccessSnapshot("test-admin", false, false, tenantId == 3 ? Permissions : new HashSet<string>()));
        public Task ReconcileBuiltInRolesAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    private sealed class FileAgentDirectory : IAgentManagementService
    {
        public bool Deleted { get; set; }
        public Task<AgentDetailDto?> GetAsync(int tenantId, Guid agentId, CancellationToken ct) =>
            Task.FromResult<AgentDetailDto?>(new(tenantId, agentId, "Test", true, null, DateTimeOffset.UtcNow, "test", null, null, null,
                Deleted ? DateTimeOffset.UtcNow : null));
        public Task<AgentListResponse> ListAsync(int tenantId, AgentListQuery query, CancellationToken ct) => throw new NotSupportedException();
        public Task DisableAsync(int tenantId, Guid agentId, string reason, string actor, CancellationToken ct) => throw new NotSupportedException();
        public Task EnableAsync(int tenantId, Guid agentId, string actor, CancellationToken ct) => throw new NotSupportedException();
        public Task DeleteAsync(int tenantId, Guid agentId, string reason, string actor, CancellationToken ct) => throw new NotSupportedException();
    }

    private sealed class TestAuthHandler(IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder)
        : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
    {
        protected override Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            var auth = Request.Headers.Authorization.ToString();
            if (auth is not ("Test" or "TestLocal" or "TestIntegration" or "TestService"))
            {
                return Task.FromResult(AuthenticateResult.NoResult());
            }

            var claims = new List<Claim> { new(ClaimTypes.Name, "test-admin") };
            if (auth == "TestLocal") claims.AddRange([new("auth_mode", "local"), new("netratel_explicit_access", "true")]);
            if (auth == "TestIntegration") claims.Add(new("auth_mode", "integration_credential"));
            if (auth == "TestService") claims.Add(new("auth_mode", "service"));
            var identity = new ClaimsIdentity(claims, auth switch
            {
                "TestIntegration" or "TestService" => "Oidc",
                "TestLocal" => NetRatel.API.Security.Local.LocalAuthenticationOptions.Scheme,
                _ => Scheme.Name
            });
            return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(identity), Scheme.Name)));
        }
    }
}
