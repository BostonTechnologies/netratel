using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Reflection;
using System.Security.Claims;
using System.Text.Encodings.Web;
using AwesomeAssertions;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using NetRatel.API.Endpoints;
using NetRatel.API.Endpoints.Systems;
using NetRatel.API.Models.TenantModels;
using NetRatel.API.Services.Orchestration;
using NetRatel.Application.Agents;
using NetRatel.Application.Events;
using NetRatel.Application.Scripts;
using NetRatel.Application.Tenants;
using NetRatel.Infrastructure.Persistence;
using NetRatel.Infrastructure.Identity.Authorization;
using NetRatel.API.Security.Authorization;
using NetRatel.Infrastructure.Services;
using NetRatel.Shared.Contracts.Requests;
using NetRatel.Shared.Contracts.Scripts;
using Xunit;

namespace NetRatel.Tests.API;

public sealed class CoreBusinessApiEndpointsTests
{
    [Fact]
    public async Task Scoped_library_lists_and_copies_only_authorized_sources()
    {
        using var app = await BuildAppAsync();
        using var admin = app.GetTestClient();
        admin.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Test");
        using var tenant = app.GetTestClient();
        tenant.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Test");
        tenant.DefaultRequestHeaders.Add("X-Fixture-Script-Tenant", "7");
        await using var scope = app.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<OrchestratorDbContext>();
        db.Tenants.AddRange(new Tenant { Id = 7, Name = "Engineering" }, new Tenant { Id = 8, Name = "Other" });
        db.Scripts.Add(new ScriptDefinition { Id = 61, Name = "Restricted source", ScriptType = "Bash", Content = "restricted" });
        db.McpOperatorScripts.Add(new McpOperatorScriptRecord { Id = Guid.NewGuid(), ScriptId = 61, TenantId = 7 });
        await db.SaveChangesAsync();

        const string script = "printf 'scope-fixture'";
        using var sharedCreate = await admin.PostAsJsonAsync("/api/v1/script-library", new CreateScriptRequest("Report", "/Ops/", "", script, "Bash")
            { Scope = ScriptDefinitionScope.Shared });
        sharedCreate.EnsureSuccessStatusCode();
        var sharedId = (await sharedCreate.Content.ReadFromJsonAsync<System.Text.Json.JsonElement>()).GetProperty("id").GetUInt64();
        using var otherCreate = await admin.PostAsJsonAsync("/api/v1/script-library", new CreateScriptRequest("Private", "/Ops/", "", script, "Bash")
            { Scope = ScriptDefinitionScope.Tenant, TenantId = 8 });
        otherCreate.EnsureSuccessStatusCode();
        var otherId = (await otherCreate.Content.ReadFromJsonAsync<System.Text.Json.JsonElement>()).GetProperty("id").GetUInt64();

        var accessible = await tenant.GetFromJsonAsync<ScriptLibraryAccess>("/api/v1/script-library/scopes");
        Assert.True(accessible!.CanReadShared);
        Assert.False(accessible.CanWriteShared);
        Assert.Equal(7, Assert.Single(accessible.Tenants).Id);
        Assert.Equal(sharedId, Assert.Single((await tenant.GetFromJsonAsync<ScriptResponse[]>("/api/v1/script-library?scope=all"))!).Id);
        Assert.Equal(HttpStatusCode.NotFound, (await tenant.GetAsync($"/api/v1/script-library/{otherId}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await admin.GetAsync("/api/v1/script-library/61")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await tenant.PutAsJsonAsync($"/api/v1/script-library/{sharedId}",
            new UpdateScriptRequest(null, null, null, "different", null, 1))).StatusCode);

        using var response = await tenant.PostAsJsonAsync($"/api/v1/script-library/{sharedId}/copy-to-tenant", new CopySharedScriptRequest(7, 1));
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var copy = (await response.Content.ReadFromJsonAsync<ScriptResponse>())!;
        Assert.NotEqual(sharedId, copy.Id);
        Assert.Equal(7, copy.TenantId);
        Assert.Equal(1, copy.SourceRevision);
        (await tenant.PutAsJsonAsync($"/api/v1/script-library/{copy.Id}", new UpdateScriptRequest(null, null, null, "tenant edit", null, 1))).EnsureSuccessStatusCode();
        Assert.Equal(script, (await tenant.GetFromJsonAsync<ScriptResponse>($"/api/v1/script-library/{sharedId}"))!.Content);
        Assert.Equal("tenant edit", (await tenant.GetFromJsonAsync<ScriptResponse>($"/api/v1/script-library/{copy.Id}"))!.Content);
        var picker = await tenant.GetFromJsonAsync<ScriptResponse[]>("/api/v1/script-library?scope=tenant&tenantId=7&includeShared=true&metadataOnly=true");
        Assert.Equal(new[] { sharedId, copy.Id }, picker!.Select(source => source.Id));
        Assert.All(picker, source => Assert.Empty(source.Content));
    }

    [Fact]
    public async Task TenantEndpoints_UsePostgresServiceForCrudWithoutSpacetime()
    {
        using var app = await BuildAppAsync();
        var client = app.GetTestClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Test");

        var created = await client.PostAsJsonAsync("/api/v1/tenants", new CreateTenantRequest
        {
            Name = "Acme",
            Description = "Managed tenant",
            Location = "Cape Town",
            Domains = ["acme.example"],
            ContactPerson = "Ada",
            ContactEmail = "ada@acme.example",
            AutoUpdate = true,
            AutoUpdateChannel = "prerelease",
            AutoUpdateTargetVersion = "0.4.131-rc.1"
        });

        created.StatusCode.Should().Be(HttpStatusCode.Created);
        var tenant = await created.Content.ReadFromJsonAsync<TenantResponse>();
        tenant.Should().NotBeNull();
        tenant!.Name.Should().Be("Acme");
        tenant.AutoUpdateChannel.Should().Be("prerelease");
        tenant.AutoUpdateTargetVersion.Should().Be("0.4.131-rc.1");

        var collection = await client.GetFromJsonAsync<List<TenantResponse>>("/api/v1/tenants");
        collection.Should().ContainSingle(row => row.TenantId == tenant.TenantId);

        var lookup = await client.GetFromJsonAsync<TenantResponse>($"/api/v1/tenants/{tenant.TenantId}");
        lookup!.ContactEmail.Should().Be("ada@acme.example");
        lookup.AutoUpdateChannel.Should().Be("prerelease");
        lookup.AutoUpdateTargetVersion.Should().Be("0.4.131-rc.1");

        var update = await client.PutAsJsonAsync($"/api/v1/tenants/{tenant.TenantId}", new UpdateTenantRequest
        {
            Name = "Acme Updated",
            Description = "Updated",
            Location = "Johannesburg",
            Domains = ["updated.acme.example"],
            ContactPerson = "Grace",
            ContactEmail = "grace@acme.example",
            AutoUpdate = false
        });
        update.StatusCode.Should().Be(HttpStatusCode.Accepted);

        var delete = await client.DeleteAsync($"/api/v1/tenants/{tenant.TenantId}");
        delete.StatusCode.Should().Be(HttpStatusCode.Accepted);

        (await client.GetAsync($"/api/v1/tenants/{tenant.TenantId}")).StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Tenant_target_changes_and_explicit_clear_are_versioned_and_audited()
    {
        using var app = await BuildAppAsync();
        using var client = app.GetTestClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Test");
        var created = await client.PostAsJsonAsync("/api/v1/tenants", new CreateTenantRequest
        {
            Name = "Update canary", AutoUpdate = true, AutoUpdateTargetVersion = "1.2.3"
        });
        created.StatusCode.Should().Be(HttpStatusCode.Created);
        var tenant = (await created.Content.ReadFromJsonAsync<TenantResponse>())!;
        tenant.Version.Should().Be(1);
        var path = $"/api/v1/tenants/{tenant.TenantId}";

        // An omitted pin is a partial update; an explicit empty string clears it.
        (await client.PutAsJsonAsync(path, new UpdateTenantRequest
        {
            Description = "Preserve current policy", ExpectedVersion = tenant.Version
        })).StatusCode.Should().Be(HttpStatusCode.Accepted);
        tenant = (await client.GetFromJsonAsync<TenantResponse>(path))!;
        tenant.AutoUpdateTargetVersion.Should().Be("1.2.3");
        tenant.Version.Should().Be(2);
        (await client.PutAsJsonAsync(path, new UpdateTenantRequest
        {
            AutoUpdateTargetVersion = "1.2.4", ExpectedVersion = tenant.Version
        })).StatusCode.Should().Be(HttpStatusCode.Accepted);

        var events = app.Services.GetRequiredService<RecordingEventRecorder>();
        var beforeStale = events.Events.Count;
        (await client.PutAsJsonAsync(path, new UpdateTenantRequest
        {
            AutoUpdateTargetVersion = string.Empty, ExpectedVersion = tenant.Version
        })).StatusCode.Should().Be(HttpStatusCode.Conflict);
        events.Events.Count.Should().Be(beforeStale);
        tenant = (await client.GetFromJsonAsync<TenantResponse>(path))!;
        tenant.AutoUpdateTargetVersion.Should().Be("1.2.4");
        tenant.Version.Should().Be(3);
        (await client.PutAsJsonAsync(path, new UpdateTenantRequest
        {
            AutoUpdateTargetVersion = string.Empty, ExpectedVersion = tenant.Version
        })).StatusCode.Should().Be(HttpStatusCode.Accepted);
        tenant = (await client.GetFromJsonAsync<TenantResponse>(path))!;
        tenant.AutoUpdateTargetVersion.Should().BeNull();
        tenant.AutoUpdate.Should().BeTrue();
        tenant.AutoUpdateChannel.Should().Be("stable");
        tenant.Version.Should().Be(4);
        var audit = events.Events.Last(domainEvent => domainEvent.EventType == NetRatelEventTypes.Tenant.Updated)
            .Payload.Should().BeOfType<TenantChangedPayload>().Which;
        audit.ChangedFields.Should().Contain("autoUpdateTargetVersion");
        audit.Actor.Should().Be("test-admin");
    }

    [Fact]
    public async Task Invalid_and_unauthorized_tenant_pins_leave_policy_and_audit_unchanged()
    {
        using var app = await BuildAppAsync();
        using var client = app.GetTestClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Test");
        var created = await client.PostAsJsonAsync("/api/v1/tenants", new CreateTenantRequest { Name = "Update canary" });
        var tenant = (await created.Content.ReadFromJsonAsync<TenantResponse>())!;
        var path = $"/api/v1/tenants/{tenant.TenantId}";
        var events = app.Services.GetRequiredService<RecordingEventRecorder>();
        var beforeRejected = events.Events.Count;
        foreach (var target in new[] { "latest", "1.2.3-beta.1" })
        {
            var rejected = await client.PutAsJsonAsync(path, new UpdateTenantRequest
            {
                AutoUpdateTargetVersion = target, ExpectedVersion = tenant.Version
            });
            rejected.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        }
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Reader");
        (await client.PutAsJsonAsync(path, new UpdateTenantRequest
        {
            AutoUpdateTargetVersion = "1.2.3", ExpectedVersion = tenant.Version
        })).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Test");
        var after = (await client.GetFromJsonAsync<TenantResponse>(path))!;
        after.AutoUpdateTargetVersion.Should().BeNull();
        after.Version.Should().Be(tenant.Version);
        events.Events.Count.Should().Be(beforeRejected);

        // Older clients could create an excluded pin. Editing unrelated fields
        // must retain that explicit restriction until the operator clears it.
        using (var scope = app.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<OrchestratorDbContext>();
            var legacy = await db.Tenants.SingleAsync(row => row.Id == tenant.TenantId);
            legacy.AutoUpdateTargetVersion = "1.2.3-beta.1";
            await db.SaveChangesAsync();
        }
        (await client.PutAsJsonAsync(path, new UpdateTenantRequest
        {
            Location = "New location", ExpectedVersion = tenant.Version
        })).StatusCode.Should().Be(HttpStatusCode.Accepted);
        var preserved = (await client.GetFromJsonAsync<TenantResponse>(path))!;
        preserved.AutoUpdateTargetVersion.Should().Be("1.2.3-beta.1");
        preserved.AutoUpdateChannel.Should().Be("stable");
        (await client.PutAsJsonAsync(path, new UpdateTenantRequest
        {
            AutoUpdateChannel = "prerelease", ExpectedVersion = preserved.Version
        })).StatusCode.Should().Be(HttpStatusCode.Accepted);
        var eligible = (await client.GetFromJsonAsync<TenantResponse>(path))!;
        var beforeChannelRejected = events.Events.Count;
        (await client.PutAsJsonAsync(path, new UpdateTenantRequest
        {
            AutoUpdateChannel = "stable", ExpectedVersion = eligible.Version
        })).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var afterChannelRejected = (await client.GetFromJsonAsync<TenantResponse>(path))!;
        afterChannelRejected.AutoUpdateChannel.Should().Be("prerelease");
        afterChannelRejected.Version.Should().Be(eligible.Version);
        events.Events.Count.Should().Be(beforeChannelRejected);
    }

    [Fact]
    public async Task ScriptEndpoints_PersistCrudWithoutSpacetimeMirror()
    {
        using var app = await BuildAppAsync();
        var client = app.GetTestClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Test");

        var create = await client.PostAsJsonAsync("/api/v1/script-library", new CreateScriptRequest(
            "Collect disk facts",
            "/operations",
            "Collects disk state",
            "echo disk",
            "bash"));
        create.StatusCode.Should().Be(HttpStatusCode.OK);

        var created = await create.Content.ReadFromJsonAsync<ScriptCreatedResponse>();
        created.Should().NotBeNull();

        var list = await client.GetFromJsonAsync<List<ScriptResponse>>("/api/v1/script-library");
        list.Should().ContainSingle(script => script.Id == created!.Id && script.Name == "Collect disk facts");

        var update = await client.PutAsJsonAsync($"/api/v1/script-library/{created!.Id}", new UpdateScriptRequest(
            "Collect storage facts",
            "/operations",
            "Collects storage state",
            "echo storage",
            "bash",
            ExpectedSourceRevision: list!.Single(script => script.Id == created!.Id).SourceRevision));
        update.StatusCode.Should().Be(HttpStatusCode.OK);

        var updated = await client.GetFromJsonAsync<ScriptResponse>($"/api/v1/script-library/{created.Id}");
        updated!.Name.Should().Be("Collect storage facts");
        updated.SourceRevision.Should().BeGreaterThan(list!.Single(script => script.Id == created.Id).SourceRevision);

        var delete = await client.DeleteAsync($"/api/v1/script-library/{created.Id}?expectedSourceRevision={updated.SourceRevision}");
        delete.StatusCode.Should().Be(HttpStatusCode.Accepted);
        (await client.GetAsync($"/api/v1/script-library/{created.Id}")).StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task SystemEndpoints_ExposeCoreRoutesAndKeepSpacetimeDiagnosticsRetired()
    {
        using var app = await BuildAppAsync();
        var client = app.GetTestClient();

        var version = await client.GetFromJsonAsync<SystemVersionResponse>("/api/v1/system/version");
        version.Should().NotBeNull();
        version!.ServiceName.Should().Be("NetRatel.API");
        var assemblyVersion = typeof(SystemEndpoints).Assembly
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()!.InformationalVersion.Split('+')[0];
        version.DisplayVersion.Should().Be($"v{assemblyVersion}");

        (await client.GetAsync("/api/v1/system/spacetime-health")).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await client.GetAsync("/api/v1/system/spacetime-connection-debug")).StatusCode.Should().Be(HttpStatusCode.NotFound);

        (await client.GetAsync("/api/v1/system/m2m/ping")).StatusCode.Should().Be(HttpStatusCode.Unauthorized);

        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("M2M");
        (await client.GetAsync("/api/v1/system/m2m/ping")).StatusCode.Should().Be(HttpStatusCode.OK);

        client.DefaultRequestHeaders.Remove("Authorization");
        client.DefaultRequestHeaders.Add("X-System-Secret", "test-system-secret-for-hs256-signing");
        var token = await client.PostAsync("/api/v1/system/token", content: null);
        token.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    private static async Task<IHost> BuildAppAsync()
    {
        var databaseName = Guid.NewGuid().ToString("N");
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["DevelopmentOperator:Enabled"] = "true",
                ["SystemTokenSecret"] = "test-system-secret-for-hs256-signing",
                ["SystemToken:Issuer"] = "https://netratel.test",
                ["SystemToken:Audience"] = "netratel-test"
            })
            .Build();

        var builder = Host.CreateDefaultBuilder();
        builder.ConfigureWebHost(web =>
        {
            web.UseEnvironment(Environments.Development);
            web.UseTestServer();
            web.ConfigureServices(services =>
            {
                services.AddRouting();
                services.AddAuthentication(options =>
                {
                    options.DefaultAuthenticateScheme = "Test";
                    options.DefaultChallengeScheme = "Test";
                })
                .AddScheme<AuthenticationSchemeOptions, TestAuthHandler>("Test", _ => { })
                .AddScheme<AuthenticationSchemeOptions, TestAuthHandler>("M2M", _ => { });
                services.AddAuthorization(options =>
                {
                    options.AddPolicy("Operator", policy => policy.RequireAuthenticatedUser());
                    options.AddPolicy("M2MOnly", policy => policy.RequireAuthenticatedUser());
                    // This route-shape fixture exercises the legacy read branch.
                    // Actual managed grants are covered by the PostgreSQL HTTP fixture.
                    options.AddPolicy(OrchestrationManagedAuthorization.ReadPolicy, policy =>
                        policy.AddAuthenticationSchemes("M2M").RequireAuthenticatedUser());
                    options.AddPolicy("InstanceAdministrator", policy => policy.RequireAuthenticatedUser().RequireRole("Administrator"));
                    options.AddPolicy("TenantAdministrator", policy => policy.RequireAuthenticatedUser().RequireRole("Administrator"));
                    options.AddPolicy(ScriptLibraryAuthorization.PolicyName, policy => policy.RequireAuthenticatedUser());
                });
                services.AddSingleton<IConfiguration>(configuration);
                services.AddDbContext<OrchestratorDbContext>(options => options.UseInMemoryDatabase(databaseName));
                services.AddScoped<ITenantService, TenantService>();
                services.AddScoped<IScriptService, ScriptService>();
                services.AddSingleton<IEffectiveAccessService, ScriptLibraryFixtureAccess>();
                services.AddSingleton<RecordingEventRecorder>();
                services.AddSingleton<IEventRecorder>(provider => provider.GetRequiredService<RecordingEventRecorder>());
                services.AddScoped<ICorrelationContext, TestCorrelationContext>();
                services.Configure<AgentAuthOptions>(options =>
                {
                    options.Issuer = "https://netratel.test";
                    options.Audience = "netratel-test";
                });
                services.Configure<SecurityHardeningOptions>(_ => { });
                services.AddScoped<AgentNonceReplayService>();
                services.AddScoped<IAgentTokenService, AgentTokenService>();
                services.AddScoped<OidcSigningService>();
            });
            web.Configure(app =>
            {
                app.UseRouting();
                app.UseAuthentication();
                app.UseAuthorization();
                app.UseEndpoints(endpoints =>
                {
                    endpoints.MapTenantEndpoints();
                    endpoints.MapScriptEndpoints();
                    endpoints.MapSystemEndpoints();
                });
            });
        });

        return await builder.StartAsync();
    }

    private sealed record ScriptCreatedResponse(ulong Id);

    private sealed record SystemVersionResponse(
        string ServiceName,
        string DisplayVersion,
        string InformationalVersion,
        string AssemblyVersion,
        string Environment);

    private sealed class RecordingEventRecorder : IEventRecorder
    {
        public List<DomainEvent> Events { get; } = [];
        public Task RecordAsync(DomainEvent domainEvent, CancellationToken ct = default)
        {
            Events.Add(domainEvent);
            return Task.CompletedTask;
        }
    }

    private sealed class TestCorrelationContext : ICorrelationContext
    {
        public string? Current => "test-correlation";

        public string GetOrCreate() => Current!;
    }

    private sealed class TestAuthHandler(
        IOptionsMonitor<AuthenticationSchemeOptions> options,
        ILoggerFactory logger,
        UrlEncoder encoder)
        : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
    {
        protected override Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            if (!Request.Headers.ContainsKey("Authorization"))
            {
                return Task.FromResult(AuthenticateResult.Fail("Missing authorization header."));
            }

            var identity = new ClaimsIdentity([new Claim(ClaimTypes.Name, "test-admin")], Scheme.Name);
            if (Request.Headers.TryGetValue("X-Fixture-Script-Tenant", out var tenant))
                identity.AddClaim(new Claim("fixture_script_tenant", tenant.ToString()));
            if (!string.Equals(Request.Headers.Authorization.ToString(), "Reader", StringComparison.Ordinal))
                identity.AddClaim(new Claim(ClaimTypes.Role, "Administrator"));
            var principal = new ClaimsPrincipal(identity);
            return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(principal, Scheme.Name)));
        }
    }
}
