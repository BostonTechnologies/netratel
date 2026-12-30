using System.Net;
using System.Net.Http.Json;
using NetRatel.Tests.Infrastructure;
using NetRatel.Shared.Connectivity;
using System.Security.Claims;
using System.Text.Encodings.Web;
using AwesomeAssertions;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using NetRatel.API.Endpoints.Auth;
using NetRatel.API.Security.Local;
using NetRatel.Infrastructure.Identity;
using NetRatel.Infrastructure.Identity.Authorization;
using NetRatel.Infrastructure.Persistence;
using NetRatel.Application.Operations;
using Xunit;

namespace NetRatel.Tests.API;

public sealed class IntegrationCredentialDeletionEndpointTests
{
    [Theory]
    [InlineData("owned", true)]
    [InlineData("missing-or-other-owner", false)]
    public async Task Delete_uses_current_owner_and_returns_non_enumerating_no_store_success(string id, bool found)
    {
        var credentials = new RecordingCredentials { Found = found };
        using var app = await BuildAppAsync(credentials);
        using var client = app.GetTestClient();
        client.DefaultRequestHeaders.Add("X-Test-Identity", "local");
        client.DefaultRequestHeaders.Add("X-NetRatel-Account-Request", "1");

        using var response = await client.DeleteAsync($"/api/v2/account/integration-credentials/{id}");
        response.StatusCode.Should().Be(HttpStatusCode.NoContent);
        response.Headers.CacheControl!.NoStore.Should().BeTrue();
        credentials.Deletions.Should().ContainSingle().Which.Should().Be(("owner", id, "owner"));
    }

    [Theory]
    [InlineData(null, null, HttpStatusCode.Unauthorized)]
    [InlineData("integration_credential", "1", HttpStatusCode.Forbidden)]
    [InlineData("local", null, HttpStatusCode.Forbidden)]
    [InlineData("local", "invalid", HttpStatusCode.Forbidden)]
    public async Task Delete_rejects_noninteractive_or_unvalidated_cookie_mutations(string? identity, string? mutation, HttpStatusCode expected)
    {
        var credentials = new RecordingCredentials();
        using var app = await BuildAppAsync(credentials);
        using var client = app.GetTestClient();
        if (identity is not null) client.DefaultRequestHeaders.Add("X-Test-Identity", identity);
        if (mutation is not null) client.DefaultRequestHeaders.Add("X-NetRatel-Account-Request", mutation);

        using var response = await client.DeleteAsync("/api/v2/account/integration-credentials/owned");
        response.StatusCode.Should().Be(expected);
        credentials.Deletions.Should().BeEmpty();
    }

    [Fact]
    public async Task Admission_reports_linked_policy_identity_and_current_tenant_labels_without_resolving_account_values()
    {
        await using var fixture = await ReviewedMcpAccessTests.Fixture.CreateAsync();
        var id = fixture.Credential.CredentialId;
        var expiry = fixture.Clock.GetUtcNow().AddMinutes(-1).AddTicks(40);
        McpOperatorPolicyRecord Linked(int tenant, Guid? parent = null) => new()
        {
            Id = Guid.NewGuid(), Name = "Daily review", IntegrationCredentialId = id, ParentPolicyId = parent,
            PrincipalSelectorKind = McpOperatorPrincipalSelectorKind.OAuthClientId, PrincipalSelectorValue = id,
            TenantId = tenant, Environment = McpOperatorEnvironment.Production, Version = 2,
            TargetSelectorKind = tenant == 0 ? McpOperatorTargetSelectorKind.ControlPlane : McpOperatorTargetSelectorKind.Tenant,
            LifecycleState = McpOperatorPolicyLifecycleState.Disabled, Effect = McpOperatorPolicyEffect.Allow
        };
        var parent = Linked(17);
        var child = Linked(17, parent.Id);
        child.ExpiresAtUtc = expiry;
        var other = Linked(29);
        other.PrincipalSelectorKind = McpOperatorPrincipalSelectorKind.OAuthSubject;
        other.PrincipalSelectorValue = "synthetic-other-subject";
        var historical = Linked(82);
        historical.PrincipalSelectorValue = "";
        historical.LifecycleState = McpOperatorPolicyLifecycleState.Revoked;
        var unrelated = Linked(29);
        unrelated.IntegrationCredentialId = "another-credential";
        fixture.App.McpOperatorPolicies.AddRange(Linked(0), parent, child, other, historical, unrelated);
        (await fixture.App.Tenants.SingleAsync(t => t.Id == 29)).Name = "Renamed B";
        await fixture.App.SaveChangesAsync();

        using var app = await BuildAppAsync(fixture.Credentials, fixture.Pairing);
        using var client = app.GetTestClient();
        client.DefaultRequestHeaders.Add("X-Test-Identity", "local");
        client.DefaultRequestHeaders.Add("X-Test-Owner", "requester");
        var response = await client.GetAsync($"/api/v2/account/integration-credentials/{id}/admission");
        response.EnsureSuccessStatusCode();
        (await response.Content.ReadAsStringAsync()).Should().NotContain(other.PrincipalSelectorValue);
        var rows = (await response.Content.ReadFromJsonAsync<CredentialMcpAdmission>())!.LinkedPolicies;
        rows.Should().HaveCount(5).And.OnlyContain(p => p.Name == "Daily review" && p.BindsExecutionIdentity == false);
        rows.Single(p => p.TenantId == 0).TenantName.Should().Be("Server / instance");
        var exception = rows.Single(p => p.PolicyId == child.Id);
        exception.ParentPolicyId.Should().Be(parent.Id);
        exception.TenantName.Should().Be("Synthetic A");
        exception.MatchesCredentialIdentity.Should().BeTrue();
        exception.ExpiresAtUtc.Should().Be(expiry);
        var renamed = rows.Single(p => p.PolicyId == other.Id);
        renamed.TenantName.Should().Be("Renamed B");
        renamed.MatchesCredentialIdentity.Should().BeFalse();
        var revoked = rows.Single(p => p.PolicyId == historical.Id);
        revoked.LifecycleState.Should().Be("Revoked");
        revoked.MatchesCredentialIdentity.Should().BeNull();
        revoked.TenantName.Should().BeNull();
    }

    [Fact]
    public async Task Current_admission_is_owner_scoped_secret_free_and_read_only_for_configured_Production_grants()
    {
        await using var fixture = await ReviewedMcpAccessTests.Fixture.CreateAsync();
        using var app = await BuildAppAsync(fixture.Credentials, fixture.Pairing);
        using var client = app.GetTestClient();
        client.DefaultRequestHeaders.Add("X-Test-Identity", "local");
        client.DefaultRequestHeaders.Add("X-Test-Owner", "requester");
        var path = $"/api/v2/account/integration-credentials/{fixture.Credential.CredentialId}/admission";
        using var response = await client.GetAsync(path);
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        response.Headers.CacheControl!.NoStore.Should().BeTrue();
        var admission = await response.Content.ReadFromJsonAsync<CredentialMcpAdmission>();
        admission!.ConfiguredGrants.Should().HaveCount(2);
        admission.EffectiveAdmission.Should().HaveCount(3);
        admission.EffectiveAdmission.Where(x => x.Target.TenantId > 0).Should().HaveCount(2)
            .And.OnlyContain(x => x.ApplicationGrantConfigured && !x.AuthorizationAdmitted && x.FailureCode == "tenant_not_authorized");
        var server = admission.EffectiveAdmission.Should().ContainSingle(x => x.Target.TenantId == 0).Which;
        server.Target.Tool.Should().Be("netratel_health"); server.Target.Operation.Should().Be("get");
        server.AuthorizationAdmitted.Should().BeTrue(); server.PolicyAllowed.Should().BeNull();
        server.PolicyAdmissionStatus.Should().Be("not_required_by_route");
        server.TargetReadiness.Should().Be("not_checked"); server.CapabilityAvailability.Should().Be("not_checked");
        (await response.Content.ReadAsStringAsync()).Should().NotContain(fixture.Credential.Secret).And.NotContain("DeviceCapability");
        (await fixture.App.McpOperatorPolicies.CountAsync()).Should().Be(0);
        using var invalid = await client.PostAsJsonAsync(path, new { targets = new object?[] { null } });
        invalid.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        client.DefaultRequestHeaders.Remove("X-Test-Owner");
        using var unowned = await client.GetAsync(path);
        using var missing = await client.GetAsync($"/api/v2/account/integration-credentials/{Guid.NewGuid():N}/admission");
        unowned.StatusCode.Should().Be(HttpStatusCode.NotFound);
        missing.StatusCode.Should().Be(unowned.StatusCode);
    }

    private static async Task<IHost> BuildAppAsync(IIntegrationCredentialService credentials, IntegrationPairingService? pairing = null)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = Environments.Production });
        builder.WebHost.UseTestServer();
        builder.Services.AddAuthentication("DeleteTest").AddScheme<AuthenticationSchemeOptions, AccountAuthentication>("DeleteTest", _ => { });
        builder.Services.AddAuthorization(options => options.AddPolicy("InteractiveAccount", policy =>
        {
            policy.RequireAuthenticatedUser();
            policy.RequireAssertion(context => context.User.Identities.Any(identity => identity.IsAuthenticated &&
                (identity.AuthenticationType == "Oidc" || identity.AuthenticationType == LocalAuthenticationOptions.Scheme)));
        }));
        builder.Services.AddSingleton<IIntegrationCredentialService>(credentials);
        if (pairing is not null) builder.Services.AddSingleton(pairing);
        builder.Services.AddDbContext<NetRatelIdentityDbContext>(options => options.UseInMemoryDatabase("credential-delete-identity-" + Guid.NewGuid().ToString("N")));
        builder.Services.AddDbContext<OrchestratorDbContext>(options => options.UseInMemoryDatabase("credential-delete-app-" + Guid.NewGuid().ToString("N")));
        builder.Services.AddScoped<IEffectiveAccessService, EffectiveAccessService>();
        builder.Services.AddScoped<IIntegrationCredentialGrantValidator, IntegrationCredentialGrantValidator>();
        var app = builder.Build();
        app.UseAuthentication();
        app.UseAuthorization();
        app.MapIntegrationCredentialEndpoints();
        await app.StartAsync();
        return app;
    }

    private sealed class AccountAuthentication(IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder)
        : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
    {
        protected override Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            var mode = Request.Headers["X-Test-Identity"].ToString();
            if (mode.Length == 0) return Task.FromResult(AuthenticateResult.NoResult());
            var identity = new ClaimsIdentity([new Claim("netratel_principal_id", Request.Headers["X-Test-Owner"].FirstOrDefault() ?? "owner"), new Claim("auth_mode", mode)],
                mode == "local" ? LocalAuthenticationOptions.Scheme : mode);
            return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(identity), "DeleteTest")));
        }
    }

    private sealed class RecordingCredentials : IIntegrationCredentialService
    {
        public bool Found { get; init; } = true;
        public List<(string Owner, string Id, string Actor)> Deletions { get; } = [];
        public Task<bool> DeleteAsync(string ownerPrincipalId, string credentialId, string deletedByPrincipalId, CancellationToken cancellationToken = default)
        {
            Deletions.Add((ownerPrincipalId, credentialId, deletedByPrincipalId));
            return Task.FromResult(Found);
        }
        public Task<IntegrationCredentialSecret> CreateAsync(string ownerPrincipalId, IntegrationCredentialCreateRequest request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<IntegrationCredentialSummary>> ListAsync(string ownerPrincipalId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<bool> RevokeAsync(string ownerPrincipalId, string credentialId, string revokedByPrincipalId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<VerifiedIntegrationCredential?> VerifyAsync(string secret, IntegrationCredentialPurpose purpose, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }
}
