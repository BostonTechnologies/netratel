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
using NetRatel.API.Middleware;
using NetRatel.API.Security.Authorization;
using NetRatel.API.Services.RemoteSupport;
using NetRatel.Akka.Observability;
using NetRatel.Akka.Configuration;
using NetRatel.Application.Presence;
using NetRatel.Application.Agents;
using NetRatel.Application.RemoteSupport;
using NetRatel.Infrastructure.Identity.Authorization;
using NetRatel.ServiceDefaults;
using NetRatel.Shared.Contracts.FileSystem;
using NetRatel.Shared.Contracts.RemoteSupport;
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

    [Fact]
    public async Task RemoteSupportV2Routes_AreRegisteredAndRequireOperatorAuthorization()
    {
        using var app = await BuildAppAsync();
        var client = app.GetTestClient();

        var agentId = Guid.NewGuid();
        var response = await client.GetAsync($"/api/v2/agents/3/{agentId:D}/remote-support/v2/capabilities");

        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);

        var routes = app.Services.GetRequiredService<EndpointDataSource>().Endpoints
            .OfType<RouteEndpoint>()
            .Select(endpoint => endpoint.RoutePattern.RawText)
            .ToArray();
        routes.Should().Contain("/api/v2/agents/{tenantId:int}/{agentId:guid}/remote-support/v2/capabilities");
        routes.Should().NotContain("/api/v2/agents/{tenantId:int}/{agentId:guid}/remote-support/sessions");
        routes.Should().NotContain("/api/v2/gateway-remote-support/{sessionId}");
    }

    [Fact]
    public async Task RemoteSupportV2Lifecycle_KeepsUnknownSessionsNotFoundForAuthorizedOperators()
    {
        var agentId = Guid.NewGuid();
        var sessionId = Guid.NewGuid();
        using var app = await BuildAppAsync();
        app.Services.GetRequiredService<V2LifecycleRouter>().ReturnMissingSnapshot = true;
        var client = app.GetTestClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Test");

        var response = await client.GetAsync(
            $"/api/v2/agents/3/{agentId:D}/remote-support/v2/lifecycle/sessions/{sessionId:D}");

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task RemoteSupportV2Events_UsesTheGreatestCursorAndEmitsOnlyDurableLifecycleStatus()
    {
        var agentId = Guid.NewGuid();
        var sessionId = Guid.NewGuid();
        using var app = await BuildAppAsync();
        var client = app.GetTestClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Test");
        client.DefaultRequestHeaders.Add("Last-Event-ID", "2");

        var response = await client.GetAsync($"/api/v2/agents/3/{agentId:D}/remote-support/v2/lifecycle/sessions/{sessionId:D}/events?after=1");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        response.Content.Headers.ContentType!.MediaType.Should().Be("text/event-stream");
        var body = await response.Content.ReadAsStringAsync();
        body.Should().Contain("id: 3\n");
        body.Should().Contain("id: 4\n");
        body.Should().NotContain("id: 2\n");
        body.Should().Contain("event: lifecycle_changed\n");
        body.Should().NotContain("sdp", because: "the SSE adapter only serializes lifecycle/audit contracts");
        app.Services.GetRequiredService<V2LifecycleRouter>().LastSubscribeCursor.Should().Be(2);
        app.Services.GetRequiredService<V2LifecycleRouter>().LastResumeCursor.Should().Be(2);
    }

    [Fact]
    public async Task RemoteSupportV2IceConfiguration_IsIssuedOnlyForTheCurrentReadySession()
    {
        var agentId = Guid.NewGuid();
        var sessionId = Guid.NewGuid();
        using var app = await BuildAppAsync();
        var client = app.GetTestClient();
        var router = app.Services.GetRequiredService<V2LifecycleRouter>();
        var requestUri = $"/api/v2/agents/3/{agentId:D}/remote-support/v2/lifecycle/sessions/{sessionId:D}/ice-configuration?generation=1";

        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Test");
        router.SnapshotState = RemoteSupportV2SessionStates.PreparingTarget;
        (await client.GetAsync(requestUri)).StatusCode.Should().Be(HttpStatusCode.NotFound);

        router.SnapshotState = RemoteSupportV2SessionStates.ReadyForOffer;
        router.SnapshotExpiresAtUtc = DateTimeOffset.UtcNow.AddMinutes(-1);
        (await client.GetAsync(requestUri)).StatusCode.Should().Be(HttpStatusCode.NotFound);

        router.SnapshotExpiresAtUtc = DateTimeOffset.UtcNow.AddMinutes(30);
        var response = await client.GetAsync(requestUri);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var body = await response.Content.ReadAsStringAsync();
        body.Should().Contain("turn:turn.example.invalid:3478?transport=udp");
        body.Should().NotContain("test-shared-secret");
    }

    private static string CreateTestOidcToken() => new JwtSecurityTokenHandler().WriteToken(new JwtSecurityToken(
        TestOidcIssuer, TestOidcAudience, [new("sub", "test-account")], expires: DateTime.UtcNow.AddMinutes(5),
        signingCredentials: new SigningCredentials(TestOidcKey, SecurityAlgorithms.HmacSha256)));

    private static async Task<IHost> BuildAppAsync(bool delegated = false)
    {
        var builder = Host.CreateDefaultBuilder();
        builder.ConfigureWebHost(web =>
        {
            web.UseEnvironment(Environments.Development);
            web.UseTestServer();
            web.ConfigureServices(services =>
            {
                services.AddRouting();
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
                });
                services.AddSingleton<FileRegistry>();
                services.AddSingleton<IAgentFileGatewaySessionRegistry>(provider => provider.GetRequiredService<FileRegistry>());
                services.AddSingleton<FileAccess>();
                services.AddSingleton<IEffectiveAccessService>(provider => provider.GetRequiredService<FileAccess>());
                services.AddSingleton<FileAgentDirectory>();
                services.AddSingleton<IAgentManagementService>(provider => provider.GetRequiredService<FileAgentDirectory>());
                services.AddSingleton<V2LifecycleRouter>();
                services.AddSingleton<IRemoteSupportLifecycleRouter>(provider => provider.GetRequiredService<V2LifecycleRouter>());
                services.AddSingleton(TimeProvider.System);
                services.AddSingleton<IRemoteSupportV2PreparationRegistry, RemoteSupportV2PreparationRegistry>();
                services.AddSingleton<IRemoteSupportIceConfigurationProvider>(new RemoteSupportIceConfigurationProvider(
                    Options.Create(new RemoteSupportIceOptions
                    {
                        Turn = new RemoteSupportTurnOptions
                        {
                            Enabled = true,
                            Urls = ["turn:turn.example.invalid:3478?transport=udp"],
                            Realm = "example.invalid",
                            SharedSecret = "test-shared-secret"
                        }
                    }), TimeProvider.System));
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
                app.UseEndpoints(endpoints =>
                {
                    endpoints.MapAgentFileGatewayEndpoints();
                    endpoints.MapAgentRemoteSupportV2Endpoints();
                });
            });
        });
        return await builder.StartAsync();
    }

    private sealed class FileRegistry : IAgentFileGatewaySessionRegistry
    {
        public string? FailureCode { get; set; }
        public List<string> CreatedPaths { get; } = [];
        public List<string> DeletedPaths { get; } = [];
        public List<string> MutatedPaths { get; } = [];
        public long? RangeOffset { get; private set; }
        public int ListCount { get; private set; }
        public GatewayFileAccessPolicy? LastPolicy { get; private set; }
        public GatewayFileAccessPolicy? StatPolicy { get; private set; }
        public GatewayFileAccessPolicy? RangePolicy { get; private set; }
        public GatewayFileAccessPolicy? UploadPolicy { get; private set; }
        public GatewayFileMoveCopyAccessPolicy? MovePolicy { get; private set; }

        public GatewayFileGatewayAvailability? GetAvailability(ClientKey client) => new(Guid.NewGuid(), 1,
            ["file-create-directory-v1", "file-delete-directory-v1", "file-delete-v1", "file-policy-roots-v1", "file-read-range-v1"], DateTimeOffset.UtcNow);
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
            var chunks = Channel.CreateBounded<ReadOnlyMemory<byte>>(1);
            chunks.Writer.TryWrite("0123456789abcdef"u8.ToArray().AsMemory((int)offset, (int)length));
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

    private sealed class V2LifecycleRouter : IRemoteSupportLifecycleRouter
    {
        public long? LastSubscribeCursor { get; private set; }
        public long? LastResumeCursor { get; private set; }
        public string SnapshotState { get; set; } = RemoteSupportV2SessionStates.ReadyForOffer;
        public DateTimeOffset? SnapshotExpiresAtUtc { get; set; } = DateTimeOffset.UtcNow.AddMinutes(30);
        public bool ReturnMissingSnapshot { get; set; }

        public Task<RemoteSupportSessionSnapshot> OpenAsync(RemoteSupportOpenSessionCommand command, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<RemoteSupportSessionSnapshot?> GetAsync(RemoteSupportSessionKey session, RemoteSupportOperatorBinding operatorBinding, CancellationToken cancellationToken) =>
            Task.FromResult<RemoteSupportSessionSnapshot?>(ReturnMissingSnapshot ? null : Snapshot(session));
        public Task<RemoteSupportLifecycleTransitionResult> ControlAsync(RemoteSupportControlCommand command, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<RemoteSupportLifecycleTransitionResult> AdvanceAsync(AdvanceRemoteSupportSessionLifecycle command, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<RemoteSupportSessionResume?> ResumeAsync(RemoteSupportResumeRequest request, CancellationToken cancellationToken)
        {
            LastResumeCursor = request.AfterAuditSequence;
            var snapshot = Snapshot(request.Session);
            return Task.FromResult<RemoteSupportSessionResume?>(new(snapshot,
            [
                new(RemoteSupportV2ContractVersions.Current, request.Session, 3, Guid.NewGuid(),
                    RemoteSupportV2AuditEventTypes.LifecycleChanged, "agent", request.Session.AgentId.ToString("D"), Guid.NewGuid(), "accepted", null, DateTimeOffset.UtcNow)
            ]));
        }

        public Task<RemoteSupportBrowserEdgeSubscription?> SubscribeAsync(RemoteSupportSessionKey session, RemoteSupportOperatorBinding operatorBinding, long afterAuditSequence, CancellationToken cancellationToken)
        {
            LastSubscribeCursor = afterAuditSequence;
            var events = Channel.CreateBounded<RemoteSupportBrowserLifecycleEvent>(1);
            events.Writer.TryWrite(new RemoteSupportBrowserLifecycleEvent(4, Snapshot(session), RemoteSupportV2AuditEventTypes.LifecycleChanged));
            events.Writer.TryComplete();
            return Task.FromResult<RemoteSupportBrowserEdgeSubscription?>(new(events.Reader, () => ValueTask.CompletedTask));
        }

        private RemoteSupportSessionSnapshot Snapshot(RemoteSupportSessionKey session) => new(
            RemoteSupportV2ContractVersions.Current, session, Guid.NewGuid(), new RemoteSupportOperatorBinding("test-admin"),
            new(RemoteSupportV2TargetKinds.Console), ["view"], SnapshotState, 3,
            DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, SnapshotExpiresAtUtc);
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
