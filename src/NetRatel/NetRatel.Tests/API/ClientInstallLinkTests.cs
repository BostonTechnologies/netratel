using System.IO.Compression;
using System.Text.Json;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using NetRatel.API.Models;
using NetRatel.API.Endpoints;
using NetRatel.API.Middleware;
using NetRatel.API.Services;
using NetRatel.Application.Agents;
using NetRatel.Application.Artifacts;
using NetRatel.Infrastructure.Artifacts;
using NetRatel.Infrastructure.Identity.Branding;
using NetRatel.Infrastructure.Persistence;
using NetRatel.Infrastructure.Services;
using NetRatel.Shared.Client;
using NetRatel.Tests.Infrastructure;
using System.Threading.RateLimiting;
using Xunit;

namespace NetRatel.Tests.API;

public sealed class ClientInstallLinkTests(PostgreSqlPersistenceFixture postgres)
    : IAsyncLifetime, IClassFixture<PostgreSqlPersistenceFixture>
{
    private string _connectionString = null!;
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"client-install-link-{Guid.NewGuid():N}");
    private string Keys => Path.Combine(_root, "keys");

    public async ValueTask InitializeAsync()
    {
        Directory.CreateDirectory(Keys);
        _connectionString = await postgres.CreateDatabaseAsync();
        await using var services = BuildServices(Keys);
        await using var scope = services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<OrchestratorDbContext>().Database.MigrateAsync();
    }

    public ValueTask DisposeAsync()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
        return ValueTask.CompletedTask;
    }

    [Fact]
    public async Task CorrelationLogsRedactTheBearerPathInMessagesAndScopes()
    {
        var token = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        var context = new DefaultHttpContext();
        context.Request.Method = HttpMethods.Get;
        context.Request.Path = $"/clients/install/{token}.sh";
        var logger = new CapturingLogger();
        var middleware = new CorrelationLoggingMiddleware(
            _ => Task.CompletedTask, logger);

        await middleware.Invoke(context);

        Assert.Equal(2, logger.Messages.Count);
        Assert.All(logger.Messages, message =>
        {
            Assert.Contains("/clients/install/{capability}", message);
            Assert.DoesNotContain(token, message);
        });
        Assert.Equal("/clients/install/{capability}", logger.RequestPath);
    }

    [Fact]
    public async Task MissingGatewayRejectsNewLinksBeforeCreatingCredentials()
    {
        await using var services = BuildServices(Keys, brandingGateway: "");
        await using var scope = services.CreateAsyncScope();
        var links = scope.ServiceProvider.GetRequiredService<ClientInstallLinkService>();
        await Assert.ThrowsAsync<InvalidOperationException>(() => links.PreviewEndpointsAsync(21, TestContext.Current.CancellationToken));
        await Assert.ThrowsAsync<InvalidOperationException>(() => links.CreateAsync(Request(), "fixture-admin", TestContext.Current.CancellationToken));
        var db = scope.ServiceProvider.GetRequiredService<OrchestratorDbContext>();
        Assert.Equal(0, await db.ClientInstallGrants.CountAsync());
        Assert.Equal(0, await db.EnrollmentCodes.CountAsync());
    }

    [Fact]
    public async Task PreviewDoesNotMintGrantsAndCreationReresolvesWhileReplayKeepsTheOriginalEndpoints()
    {
        await using var services = BuildServices(Keys);
        await using var scope = services.CreateAsyncScope();
        var links = scope.ServiceProvider.GetRequiredService<ClientInstallLinkService>();
        var configuration = services.GetRequiredService<IConfiguration>();
        var db = scope.ServiceProvider.GetRequiredService<OrchestratorDbContext>();

        var preview = await links.PreviewEndpointsAsync(21, TestContext.Current.CancellationToken);
        Assert.Equal("https://netratel.example", preview.EffectiveGatewayBaseUrl);
        Assert.Equal("branding-site-url", preview.PublicApiSource);
        Assert.Equal("branding-gateway-url:administrator", preview.GatewaySource);
        Assert.Equal(0, await db.ClientInstallGrants.CountAsync());
        Assert.Equal(0, await db.EnrollmentCodes.CountAsync());

        configuration["ClientArtifacts:PublicBaseUrl"] = "https://api.example.invalid/api/";
        configuration["ClientArtifacts:PublicGatewayBaseUrl"] = "https://gateway.example.invalid/";
        ((IConfigurationRoot)configuration).Reload();
        var request = Request();
        var created = await links.CreateAsync(request, "fixture-admin", TestContext.Current.CancellationToken);
        Assert.NotEqual(preview, created.Endpoints);
        Assert.Equal(preview.PublicWebBaseUrl, created.Endpoints.PublicWebBaseUrl);
        Assert.Equal("https://api.example.invalid", created.Endpoints.PublicApiBaseUrl);
        Assert.Equal("https://gateway.example.invalid", created.Endpoints.EffectiveGatewayBaseUrl);
        Assert.Equal("client-artifacts-public-base-url", created.Endpoints.PublicApiSource);
        Assert.Equal("client-artifacts-public-gateway-base-url", created.Endpoints.GatewaySource);
        Assert.Contains("API_BASE='https://api.example.invalid'", created.Script);
        Assert.Contains("GATEWAY_ENDPOINT='https://gateway.example.invalid'", created.Script);

        // A replay must not resolve even invalid current settings or rewrite its script.
        configuration["ClientArtifacts:PublicBaseUrl"] = "http://localhost:1234";
        configuration["ClientArtifacts:PublicGatewayBaseUrl"] = null;
        ((IConfigurationRoot)configuration).Reload();
        var replay = await links.CreateAsync(request, "fixture-admin", TestContext.Current.CancellationToken);
        Assert.Equal(created.Endpoints, replay.Endpoints);
        Assert.Equal(created.Script, replay.Script);
        Assert.Equal(created.PublicUrl, replay.PublicUrl);
        Assert.Equal(1, await db.ClientInstallGrants.CountAsync());
        Assert.Equal(0, (await db.EnrollmentCodes.SingleAsync()).Uses);
    }

    [Fact]
    public async Task OlderSnapshotReplayLeavesUnrecordedGatewayAndProvenanceUnknown()
    {
        await using var services = BuildServices(Keys);
        await using var scope = services.CreateAsyncScope();
        var links = scope.ServiceProvider.GetRequiredService<ClientInstallLinkService>();
        var db = scope.ServiceProvider.GetRequiredService<OrchestratorDbContext>();
        var request = Request();
        var created = await links.CreateAsync(request, "fixture-admin", TestContext.Current.CancellationToken);
        var grant = await db.ClientInstallGrants.SingleAsync();
        grant.EffectiveGatewayBaseUrl = null;
        grant.PublicWebSource = grant.PublicApiSource = grant.GatewaySource = null;
        await db.SaveChangesAsync();
        services.GetRequiredService<IConfiguration>()["ClientArtifacts:PublicGatewayBaseUrl"] = "https://changed.example.invalid";

        var replay = await links.CreateAsync(request, "fixture-admin", TestContext.Current.CancellationToken);
        Assert.Equal(created.Endpoints.PublicWebBaseUrl, replay.Endpoints.PublicWebBaseUrl);
        Assert.Equal(created.Endpoints.PublicApiBaseUrl, replay.Endpoints.PublicApiBaseUrl);
        Assert.Null(replay.Endpoints.EffectiveGatewayBaseUrl);
        Assert.Null(replay.Endpoints.PublicWebSource);
        Assert.Null(replay.Endpoints.PublicApiSource);
        Assert.Null(replay.Endpoints.GatewaySource);
        Assert.Equal(created.Script, replay.Script);
    }

    [Theory]
    [InlineData("linux-x64", false)]
    [InlineData("linux-musl-x64", true)]
    public async Task ProtectedGrantFetchDoesNotSpendUsesAndIdempotencyReturnsTheSameCapability(string runtime, bool service)
    {
        await using var services = BuildServices(Keys, runtime: runtime);
        await using var scope = services.CreateAsyncScope();
        var links = scope.ServiceProvider.GetRequiredService<ClientInstallLinkService>();
        var db = scope.ServiceProvider.GetRequiredService<OrchestratorDbContext>();
        var request = Request() with { RuntimeId = runtime, InstallAsService = service };

        var created = await links.CreateAsync(request, "fixture-admin", TestContext.Current.CancellationToken);
        var replay = await links.CreateAsync(request, "fixture-admin", TestContext.Current.CancellationToken);
        Assert.True(replay.Replay);
        Assert.Equal(runtime, created.RuntimeId);
        Assert.Equal(service, created.InstallAsService);
        Assert.True(created.SilentInstall);
        Assert.Equal(request.TenantId, created.TenantId);
        Assert.Equal(request.MaxUses, created.RemainingUses);
        Assert.Contains($"RUNTIME='{runtime}'", created.Script);
        Assert.Contains($"EXPECTED_SHA='{created.ArtifactSha256}'", created.Script);
        Assert.Contains(created.PublicUrl, created.InstallCommand);
        if (runtime == "linux-musl-x64")
        {
            Assert.StartsWith("#!/bin/sh", created.Script);
            Assert.Contains("wget", created.InstallCommand);
            Assert.DoesNotContain("bash", created.InstallCommand);
        }
        Assert.StartsWith("https://netratel.example/clients/install/", created.PublicUrl);
        Assert.Contains("API_BASE='https://netratel.example'", created.Script);
        Assert.Contains("GATEWAY_ENDPOINT='https://netratel.example'", created.Script);
        Assert.Contains("gateway_key = 'NetRatelCLIENT__Gateway__Endpoint'", created.Script);
        Assert.Equal(created.PublicUrl, replay.PublicUrl);
        Assert.Equal(created.Script, replay.Script);
        Assert.Equal(created.Endpoints, replay.Endpoints);
        Assert.Equal(1, await db.ClientInstallGrants.CountAsync());

        var grant = await db.ClientInstallGrants.AsNoTracking().Include(x => x.EnrollmentCode).SingleAsync();
        Assert.StartsWith("PROTECTED-", grant.EnrollmentCode.Code);
        Assert.DoesNotContain(grant.EnrollmentCode.Code, created.Script);
        Assert.DoesNotContain(created.Script, grant.ProtectedScript);
        Assert.DoesNotContain(created.PublicUrl.Split('/').Last().Split('.')[0], grant.ProtectedToken);
        var code = Regex.Match(created.Script, "ENR-[A-F0-9]{32}").Value;
        Assert.NotEmpty(code);
        Assert.NotEqual(code, grant.EnrollmentCode.Code);
        Assert.Equal(EnrollmentCodeLookup.Hash(code), grant.EnrollmentCode.CodeHash);

        var token = created.PublicUrl.Split('/').Last().Split('.')[0];
        Assert.Equal(created.Script, (await links.GetPublicScriptAsync(token, "sh", TestContext.Current.CancellationToken))?.Script);
        Assert.Equal(created.Script, (await links.GetPublicScriptAsync(token, "sh", TestContext.Current.CancellationToken))?.Script);
        Assert.Null(await links.GetPublicScriptAsync(token, "ps1", TestContext.Current.CancellationToken));
        Assert.Equal(0, (await db.EnrollmentCodes.AsNoTracking().SingleAsync()).Uses);

        var enrollmentCodes = new EnrollmentCodeIssueService(db);
        var validated = await enrollmentCodes.ValidateActiveCodeAsync(code, request.TenantId,
            TestContext.Current.CancellationToken);
        Assert.Equal(code, validated.Code);
        await Assert.ThrowsAsync<InvalidOperationException>(() => links.CreateAsync(
            request with { MaxUses = 3 }, "fixture-admin", TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task ExplicitApiAndGatewayOriginsNormalizeOnceAndRemainInTheImmutableScriptSnapshot()
    {
        await using var services = BuildServices(
            Keys,
            siteUrl: "https://brand.example.test",
            publicApiBase: "https://public-api.example.test/api/",
            publicGatewayBase: "https://public-gateway.example.test/");
        await using var scope = services.CreateAsyncScope();
        var links = scope.ServiceProvider.GetRequiredService<ClientInstallLinkService>();
        var request = Request();

        var created = await links.CreateAsync(request, "fixture-admin", TestContext.Current.CancellationToken);
        var replay = await links.CreateAsync(request, "fixture-admin", TestContext.Current.CancellationToken);

        Assert.Contains("API_BASE='https://public-api.example.test'", created.Script);
        Assert.Contains("GATEWAY_ENDPOINT='https://public-gateway.example.test'", created.Script);
        Assert.DoesNotContain("public-api.example.test/api/api", created.Script);
        Assert.Equal(created.Script, replay.Script);
        Assert.Equal(created.PublicUrl, replay.PublicUrl);
    }

    [Fact]
    public async Task SameOriginGatewayConfigurationIsPersistedInTheIssuedScript()
    {
        await using var services = BuildServices(
            Keys,
            siteUrl: "https://brand.example.test",
            publicApiBase: "https://shared.example.test/api/",
            publicGatewayBase: "https://shared.example.test/");
        await using var scope = services.CreateAsyncScope();
        var links = scope.ServiceProvider.GetRequiredService<ClientInstallLinkService>();

        var created = await links.CreateAsync(Request(), "fixture-admin", TestContext.Current.CancellationToken);

        Assert.Contains("API_BASE='https://shared.example.test'", created.Script);
        Assert.Contains("GATEWAY_ENDPOINT='https://shared.example.test'", created.Script);
        Assert.Equal("https://shared.example.test", created.Endpoints.EffectiveGatewayBaseUrl);
        Assert.Equal("client-artifacts-public-gateway-base-url", created.Endpoints.GatewaySource);
        Assert.Contains("gateway_key = 'NetRatelCLIENT__Gateway__Endpoint'", created.Script);
    }

    [Fact]
    public async Task ConcurrentCreationWithOneRequestKeyReturnsOneGrant()
    {
        await using var services = BuildServices(Keys);
        var request = Request();
        var results = await Task.WhenAll(Enumerable.Range(0, 6).Select(async _ =>
        {
            await using var scope = services.CreateAsyncScope();
            return await scope.ServiceProvider.GetRequiredService<ClientInstallLinkService>()
                .CreateAsync(request, "fixture-admin", TestContext.Current.CancellationToken);
        }));

        Assert.Single(results.Select(x => x.Id).Distinct());
        Assert.Single(results.Select(x => x.PublicUrl).Distinct());
        Assert.Single(results.Select(x => x.Script).Distinct());
        await using var inspect = services.CreateAsyncScope();
        var db = inspect.ServiceProvider.GetRequiredService<OrchestratorDbContext>();
        Assert.Equal(1, await db.EnrollmentCodes.CountAsync());
        Assert.Equal(1, await db.ClientInstallGrants.CountAsync());
    }

    [Fact]
    public async Task ExpiryAndRevocationStopFetchAndRedeemingAnAlreadyFetchedScript()
    {
        await using var services = BuildServices(Keys);
        await using var scope = services.CreateAsyncScope();
        var links = scope.ServiceProvider.GetRequiredService<ClientInstallLinkService>();
        var db = scope.ServiceProvider.GetRequiredService<OrchestratorDbContext>();
        var created = await links.CreateAsync(Request(), "fixture-admin", TestContext.Current.CancellationToken);
        var token = created.PublicUrl.Split('/').Last().Split('.')[0];
        var code = Regex.Match(created.Script, "ENR-[A-F0-9]{32}").Value;
        Assert.NotNull(await links.GetPublicScriptAsync(token, "sh", TestContext.Current.CancellationToken));

        var grant = await db.ClientInstallGrants.Include(x => x.EnrollmentCode).SingleAsync();
        grant.ExpiresAtUtc = DateTimeOffset.UtcNow.AddMinutes(-1);
        await db.SaveChangesAsync();
        Assert.Null(await links.GetPublicScriptAsync(token, "sh", TestContext.Current.CancellationToken));
        grant.ExpiresAtUtc = DateTimeOffset.UtcNow.AddMinutes(5);
        await db.SaveChangesAsync();

        Assert.True(await links.RevokeAsync(created.Id, "fixture-admin", TestContext.Current.CancellationToken));
        Assert.Null(await links.GetPublicScriptAsync(token, "sh", TestContext.Current.CancellationToken));
        await Assert.ThrowsAsync<AgentAuthException>(() => new EnrollmentCodeIssueService(db)
            .ValidateActiveCodeAsync(code, created.TenantId, TestContext.Current.CancellationToken));
        Assert.False((await links.GetAsync(created.Id, TestContext.Current.CancellationToken))!.IsActive);
    }

    [Fact]
    public async Task MissingProtectionKeyFailsClosedAndInvalidBrandingSiteUrlIssuesNoEnrollmentCode()
    {
        await using (var services = BuildServices(Keys))
        {
            await using var scope = services.CreateAsyncScope();
            var links = scope.ServiceProvider.GetRequiredService<ClientInstallLinkService>();
            var created = await links.CreateAsync(Request(), "fixture-admin", TestContext.Current.CancellationToken);
            var token = created.PublicUrl.Split('/').Last().Split('.')[0];
            var otherKeys = Path.Combine(_root, "other-keys");
            Directory.CreateDirectory(otherKeys);
            await using var wrongServices = BuildServices(otherKeys);
            await using var wrongScope = wrongServices.CreateAsyncScope();
            await Assert.ThrowsAsync<CryptographicException>(() => wrongScope.ServiceProvider
                .GetRequiredService<ClientInstallLinkService>()
                .GetPublicScriptAsync(token, "sh", TestContext.Current.CancellationToken));
        }

        await using var badServices = BuildServices(Keys, "http://localhost:5000");
        await using var badScope = badServices.CreateAsyncScope();
        await Assert.ThrowsAsync<InvalidOperationException>(() => badScope.ServiceProvider
            .GetRequiredService<ClientInstallLinkService>()
            .CreateAsync(Request(), "fixture-admin", TestContext.Current.CancellationToken));
        Assert.Equal(1, await badScope.ServiceProvider.GetRequiredService<OrchestratorDbContext>()
            .EnrollmentCodes.CountAsync());
    }

    [Fact]
    public async Task AnonymousGetAndHeadReturnRawScriptWithoutSpendingEnrollmentUses()
    {
        var builder = WebApplication.CreateBuilder();
        builder.Logging.SetMinimumLevel(Microsoft.Extensions.Logging.LogLevel.Warning);
        builder.WebHost.UseTestServer();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["DataProtection:KeysDirectory"] = Keys
        });
        builder.Services.AddDbContext<OrchestratorDbContext>(options => options.UseNpgsql(_connectionString));
        builder.Services.AddSingleton<TimeProvider>(TimeProvider.System);
        builder.Services.AddSingleton<ITenantLookupService>(new FixtureTenantLookup());
        builder.Services.AddSingleton<IClientArtifactsService>(new FixtureArtifacts(MakeArchive("linux-x64"), "linux-x64"));
        builder.Services.AddSingleton<IScriptTemplateService, ScriptTemplateService>();
        builder.Services.AddSingleton<IDeploymentBrandingService>(new FixtureBranding("https://netratel.example"));
        builder.Services.AddOptions<ClientInstallationEndpointOptions>().Bind(builder.Configuration.GetSection("ClientArtifacts"));
        builder.Services.AddScoped<ClientInstallLinkService>();
        builder.Services.AddDataProtection().PersistKeysToFileSystem(new DirectoryInfo(Keys))
            .SetApplicationName("NetRatel-Link-Test");
        builder.Services.AddAuthentication("Fixture")
            .AddScheme<AuthenticationSchemeOptions, FixtureAuthenticationHandler>("Fixture", _ => { });
        builder.Services.AddAuthorization(options => options.AddPolicy("ClientArtifactsWrite",
            policy => policy.RequireAuthenticatedUser().RequireClaim("permission", "client-management")));
        builder.Services.AddRateLimiter(options => options.AddPolicy("public-client-install", _ =>
            RateLimitPartition.GetFixedWindowLimiter("fixture", _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = 100, Window = TimeSpan.FromMinutes(1), QueueLimit = 0
            })));
        await using var app = builder.Build();
        app.UseRouting();
        app.UseRateLimiter();
        app.UseAuthentication();
        app.UseAuthorization();
        app.MapClientInstallLinkEndpoints();
        await app.StartAsync();

        await using var scope = app.Services.CreateAsyncScope();
        var client = app.GetTestClient();
        const string previewPath = "/api/v1/client-install-links/endpoints/21";
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync(previewPath)).StatusCode);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Denied");
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync(previewPath)).StatusCode);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Fixture");
        var previewResponse = await client.GetAsync(previewPath);
        Assert.Equal(HttpStatusCode.OK, previewResponse.StatusCode);
        Assert.Equal("no-store", previewResponse.Headers.CacheControl?.ToString());
        var preview = await previewResponse.Content.ReadFromJsonAsync<ClientInstallEndpointSummary>();
        Assert.Equal("https://netratel.example", preview!.PublicWebBaseUrl);
        Assert.Equal(preview.PublicApiBaseUrl, preview.EffectiveGatewayBaseUrl);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.GetAsync("/api/v1/client-install-links/endpoints/999")).StatusCode);
        Assert.Equal(0, await scope.ServiceProvider.GetRequiredService<OrchestratorDbContext>().ClientInstallGrants.CountAsync());
        Assert.Equal(0, await scope.ServiceProvider.GetRequiredService<OrchestratorDbContext>().EnrollmentCodes.CountAsync());
        client.DefaultRequestHeaders.Authorization = null;
        var created = await scope.ServiceProvider.GetRequiredService<ClientInstallLinkService>()
            .CreateAsync(Request(), "fixture-admin", TestContext.Current.CancellationToken);
        var path = new Uri(created.PublicUrl).PathAndQuery;
        var response = await client.GetAsync(path);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.StartsWith("text/x-shellscript", response.Content.Headers.ContentType?.MediaType);
        Assert.Equal("no-store, max-age=0", response.Headers.CacheControl?.ToString());
        Assert.Equal(created.Script, await response.Content.ReadAsStringAsync());
        Assert.StartsWith("#!/usr/bin/env bash", created.Script);

        var head = await client.SendAsync(new HttpRequestMessage(HttpMethod.Head, path));
        Assert.Equal(HttpStatusCode.OK, head.StatusCode);
        Assert.Empty(await head.Content.ReadAsByteArrayAsync());
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync(path + "?tenantId=999")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync(path[..^2] + "ps1")).StatusCode);
        var db = scope.ServiceProvider.GetRequiredService<OrchestratorDbContext>();
        Assert.Equal(0, (await db.EnrollmentCodes.AsNoTracking().SingleAsync()).Uses);

        await scope.ServiceProvider.GetRequiredService<ClientInstallLinkService>()
            .RevokeAsync(created.Id, "fixture-admin", TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync(path)).StatusCode);
    }

    [Fact]
    public async Task ConcurrentEnrollmentCannotExceedTheGrantUseLimit()
    {
        await using var services = BuildServices(Keys);
        await using (var scope = services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<OrchestratorDbContext>();
            db.Tenants.Add(new Tenant { Id = 21, Name = "Fixture", CreatedAtUtc = DateTimeOffset.UtcNow });
            await db.SaveChangesAsync();
        }
        ClientInstallLinkResult created;
        await using (var scope = services.CreateAsyncScope())
        {
            created = await scope.ServiceProvider.GetRequiredService<ClientInstallLinkService>()
                .CreateAsync(Request() with { MaxUses = 1 }, "fixture-admin", TestContext.Current.CancellationToken);
        }
        var code = Regex.Match(created.Script, "ENR-[A-F0-9]{32}").Value;
        var attempts = Enumerable.Range(0, 8).Select(async _ =>
        {
            using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            var publicKey = Convert.ToBase64String(key.ExportSubjectPublicKeyInfo());
            await using var scope = services.CreateAsyncScope();
            try
            {
                await scope.ServiceProvider.GetRequiredService<EnrollmentService>()
                    .EnrollAsync(new AgentEnrollRequest(code, publicKey), TestContext.Current.CancellationToken);
                return true;
            }
            catch (AgentAuthException exception) when (exception.Message.Contains("maximum uses", StringComparison.Ordinal))
            {
                return false;
            }
        });
        var outcomes = await Task.WhenAll(attempts);
        Assert.Single(outcomes, outcome => outcome);
        await using var finalScope = services.CreateAsyncScope();
        var finalDb = finalScope.ServiceProvider.GetRequiredService<OrchestratorDbContext>();
        Assert.Equal(1, (await finalDb.EnrollmentCodes.AsNoTracking().SingleAsync()).Uses);
        Assert.Equal(1, await finalDb.Agents.CountAsync());
    }

    private ServiceProvider BuildServices(
        string keys,
        string? siteUrl = "https://netratel.example",
        string? publicApiBase = null,
        string? publicGatewayBase = null,
        string? brandingGateway = null,
        string runtime = "linux-x64")
    {
        var archive = MakeArchive(runtime);
        var artifacts = new FixtureArtifacts(archive, runtime);
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["DataProtection:KeysDirectory"] = keys,
            ["ClientArtifacts:PublicBaseUrl"] = publicApiBase,
            ["ClientArtifacts:PublicGatewayBaseUrl"] = publicGatewayBase
        }).Build();
        var services = new ServiceCollection()
            .AddLogging()
            .AddOptions()
            .AddDbContext<OrchestratorDbContext>(options => options.UseNpgsql(_connectionString))
            .AddSingleton<IConfiguration>(configuration)
            .AddSingleton<TimeProvider>(TimeProvider.System)
            .AddSingleton<ITenantLookupService>(new FixtureTenantLookup())
            .AddSingleton<IClientArtifactsService>(artifacts)
            .AddSingleton<IScriptTemplateService, ScriptTemplateService>()
            .AddSingleton<IDeploymentBrandingService>(new FixtureBranding(siteUrl, brandingGateway))
            .AddScoped<IPrimaryClientAgentBindingService, PrimaryClientAgentBindingService>()
            .AddScoped<EnrollmentService>()
            .AddScoped<ClientInstallLinkService>();
        services.AddOptions<ClientInstallationEndpointOptions>().Bind(configuration.GetSection("ClientArtifacts"));
        services.AddDataProtection().PersistKeysToFileSystem(new DirectoryInfo(keys))
            .SetApplicationName("NetRatel-Link-Test");
        return services.BuildServiceProvider();
    }

    private static ClientInstallLinkCreateRequest Request() =>
        new(21, "linux-x64", "1.2.3", 60, 2, false, true, Guid.NewGuid().ToString("D"));

    private sealed class FixtureBranding(string? siteUrl, string? gatewayUrl = null) : IDeploymentBrandingService
    {
        public Task<EffectiveDeploymentBranding> GetEffectiveAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(new EffectiveDeploymentBranding(
                new("NetRatel", BrandingValueSource.Default, false),
                new("NetRatel", BrandingValueSource.Default, false),
                new("Automation Platform", BrandingValueSource.Default, false),
                new("brand/netratel-wordmark-600.webp", BrandingValueSource.Default, false),
                new("brand/netratel-wordmark-600.webp", BrandingValueSource.Default, false),
                new("brand/netratel-mark-64.png", BrandingValueSource.Default, false),
                new("favicon.ico", BrandingValueSource.Default, false),
                new(string.Empty, BrandingValueSource.Default, false),
                new(siteUrl ?? string.Empty, BrandingValueSource.Administrator, false),
                1, new(gatewayUrl ?? siteUrl ?? string.Empty, BrandingValueSource.Administrator, false)));

        public Task<EffectiveDeploymentBranding> UpdateAsync(UpdateDeploymentBrandingRequest request,
            string? actorPrincipalId, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<BrandingAssetUploadResult> UploadAssetAsync(BrandingAssetUpload upload,
            string? actorPrincipalId, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<DeploymentBrandingAsset?> FindAssetAsync(string assetId,
            CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
    }

    private static byte[] MakeArchive(string runtime)
    {
        using var output = new MemoryStream();
        using (var zip = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true))
        {
            var manifest = zip.CreateEntry("netratel-client-manifest.json");
            using (var writer = new StreamWriter(manifest.Open()))
                writer.Write(JsonSerializer.Serialize(new { schema = "netratel.client.manifest.v1", product = "NetRatel.Client",
                    version = "1.2.3", runtimeId = runtime, commitSha = new string('a', 40), executable = "NetRatel.Client" }));
            var executable = zip.CreateEntry("NetRatel.Client");
            using var content = new StreamWriter(executable.Open());
            content.Write("fixture executable");
        }
        return output.ToArray();
    }

    private sealed class FixtureTenantLookup : ITenantLookupService
    {
        public Task<bool> TenantExistsAsync(int tenantId, CancellationToken ct = default) =>
            Task.FromResult(tenantId == 21);
    }

    private sealed class FixtureAuthenticationHandler(
        IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder)
        : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
    {
        protected override Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            var header = Request.Headers.Authorization.ToString();
            if (header is not ("Fixture" or "Denied")) return Task.FromResult(AuthenticateResult.NoResult());
            var claims = new List<Claim> { new(ClaimTypes.NameIdentifier, "fixture-admin") };
            if (header == "Fixture") claims.Add(new("permission", "client-management"));
            return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(
                new ClaimsPrincipal(new ClaimsIdentity(claims, Scheme.Name)), Scheme.Name)));
        }
    }

    private sealed class CapturingLogger : ILogger<CorrelationLoggingMiddleware>
    {
        public List<string> Messages { get; } = [];
        public string? RequestPath { get; private set; }

        public IDisposable BeginScope<TState>(TState state) where TState : notnull
        {
            if (state is IReadOnlyDictionary<string, object> values &&
                values.TryGetValue("request_path", out var path)) RequestPath = path.ToString();
            return NoopScope.Instance;
        }

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state,
            Exception? exception, Func<TState, Exception?, string> formatter) =>
            Messages.Add(formatter(state, exception));

        private sealed class NoopScope : IDisposable
        {
            public static readonly NoopScope Instance = new();
            public void Dispose() { }
        }
    }

    private sealed class FixtureArtifacts(byte[] archive, string runtime) : IClientArtifactsService
    {
        private readonly ClientArtifactSummaryDto _summary = new()
        {
            Rid = runtime, Version = "1.2.3", FileName = "fixture.zip",
            Size = archive.Length,
            Sha256 = Convert.ToHexString(SHA256.HashData(archive)).ToLowerInvariant()
        };
        public Task<ClientArtifactSummaryDto?> GetLatestAsync(string rid, CancellationToken ct) =>
            Task.FromResult<ClientArtifactSummaryDto?>(rid == _summary.Rid ? _summary : null);
        public Task<ClientArtifactSummaryDto?> GetMetadataAsync(string rid, string version, CancellationToken ct) =>
            Task.FromResult<ClientArtifactSummaryDto?>(rid == _summary.Rid && version == _summary.Version ? _summary : null);
        public Task<ClientArtifactDownloadResult> DownloadRawAsync(string rid, string versionOrLatest, CancellationToken ct) =>
            Task.FromResult(new ClientArtifactDownloadResult(new MemoryStream(archive, writable: false),
                "application/zip", _summary.FileName, false, _summary));
        public Task<ClientArtifactListDto> ListAsync(string? rid, int skip, int take, CancellationToken ct) => throw new NotSupportedException();
        public Task<ClientArtifactUploadResultDto> UploadAsync(IFormFile file, string rid, string version, string? notes, string? uploadedBy, CancellationToken ct) => throw new NotSupportedException();
        public Task<ClientArtifactDownloadResult> DownloadAsync(string rid, string versionOrLatest, bool allowFallback, CancellationToken ct) => throw new NotSupportedException();
        public Task<ClientArtifactDownloadResult> DownloadForClientAsync(ClientDownloadRequest request, CancellationToken ct) => throw new NotSupportedException();
        public Task DeleteAsync(string rid, string version, CancellationToken ct) => throw new NotSupportedException();
        public Task<ClientArtifactDownloadResult> RunFallbackScanAsync(string rid, string? version, CancellationToken ct) => throw new NotSupportedException();
    }
}
