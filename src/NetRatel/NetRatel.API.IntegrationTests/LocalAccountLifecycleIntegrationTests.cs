using System.Net;
using System.Net.Http.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using NetRatel.API.Endpoints.Auth;
using NetRatel.Infrastructure.Identity;
using Xunit;

[Collection(ApiIntegrationCollection.Name)]
public sealed class LocalAccountLifecycleIntegrationTests(ApiFactory factory)
{
    [Fact]
    public async Task Reissuing_and_redeeming_activation_keeps_handoffs_single_use_and_sessions_revocable()
    {
        var ct = TestContext.Current.CancellationToken;
        var email = $"activation-{Guid.NewGuid():N}@example.test";
        const string passphrase = "A1! synthetic activation passphrase";
        using var administrator = await factory.CreateLocalAdministratorClientAsync();
        administrator.DefaultRequestHeaders.Add("X-NetRatel-Account-Request", "1");
        using var created = await administrator.PostAsJsonAsync("/api/v2/local-auth/users",
            new LocalAuthenticationEndpoints.CreateLocalAccountRequest("Synthetic account", email) { RequireExplicitPermissions = true }, ct);
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var original = Assert.IsType<LocalAuthenticationEndpoints.ActivationResponse>(
            await created.Content.ReadFromJsonAsync<LocalAuthenticationEndpoints.ActivationResponse>(ct));
        using var duplicate = await administrator.PostAsJsonAsync("/api/v2/local-auth/users",
            new LocalAuthenticationEndpoints.CreateLocalAccountRequest("Duplicate synthetic account", email.ToUpperInvariant()), ct);
        Assert.Equal(HttpStatusCode.BadRequest, duplicate.StatusCode);

        await using var scope = factory.Services.CreateAsyncScope();
        var identity = scope.ServiceProvider.GetRequiredService<NetRatelIdentityDbContext>();
        var pending = await identity.Users.AsNoTracking().SingleAsync(user => user.Id == original.UserId, ct);
        Assert.True(pending.ActivationPending);
        Assert.False(pending.IsEnabled);
        using var intended = factory.CreateClient();
        using var reissue = await administrator.PostAsJsonAsync($"/api/v2/local-auth/users/{original.UserId}/activation",
            new { ExpectedRevision = pending.AuthorizationRevision }, ct);
        Assert.Equal(HttpStatusCode.OK, reissue.StatusCode);
        var current = Assert.IsType<LocalAuthenticationEndpoints.ActivationResponse>(
            await reissue.Content.ReadFromJsonAsync<LocalAuthenticationEndpoints.ActivationResponse>(ct));

        using var stale = await ActivateAsync(original.ActivationToken);
        Assert.Equal(HttpStatusCode.BadRequest, stale.StatusCode);
        using var activated = await ActivateAsync(current.ActivationToken);
        Assert.Equal(HttpStatusCode.NoContent, activated.StatusCode);
        using var replay = await ActivateAsync(current.ActivationToken);
        Assert.Equal(HttpStatusCode.BadRequest, replay.StatusCode);
        using var signIn = await intended.PostAsJsonAsync("/api/v2/local-auth/login", new { Email = email, Password = passphrase }, ct);
        Assert.Equal(HttpStatusCode.NoContent, signIn.StatusCode);
        var ownAccess = Assert.IsType<AccessAdministrationEndpoints.EffectiveAccessSummary>(
            await intended.GetFromJsonAsync<AccessAdministrationEndpoints.EffectiveAccessSummary>("/api/v2/access/self", ct));
        Assert.False(ownAccess.IsInstanceAdministrator);
        Assert.Empty(ownAccess.Permissions);
        Assert.False(ownAccess.Workspace!.IntegrationAdministration);
        Assert.False(ownAccess.Workspace.PlatformSettings);

        var enabled = await identity.Users.AsNoTracking().SingleAsync(user => user.Id == original.UserId, ct);
        using var revoked = await administrator.PostAsJsonAsync($"/api/v2/local-auth/users/{original.UserId}/revoke-sessions",
            new { ExpectedRevision = enabled.AuthorizationRevision, Reason = "Synthetic session reset" }, ct);
        Assert.Equal(HttpStatusCode.NoContent, revoked.StatusCode);
        using var oldSession = await intended.GetAsync("/api/v2/access/self", ct);
        Assert.Equal(HttpStatusCode.Unauthorized, oldSession.StatusCode);
        using var disabled = await administrator.PostAsync($"/api/v2/local-auth/users/{original.UserId}/disable", null, ct);
        Assert.Equal(HttpStatusCode.NoContent, disabled.StatusCode);
        using var deniedLogin = await intended.PostAsJsonAsync("/api/v2/local-auth/login", new { Email = email, Password = passphrase }, ct);
        Assert.Equal(HttpStatusCode.Unauthorized, deniedLogin.StatusCode);

        var audit = await identity.IdentityAccessAuditEvents.AsNoTracking().Where(entry => entry.TargetId == enabled.PrincipalId)
            .OrderBy(entry => entry.OccurredAtUtc).ToArrayAsync(ct);
        Assert.Equal(["user.created", "user.activation-reissued", "user.activated", "user.sessions-revoked", "user.disabled"],
            audit.Select(entry => entry.Action));
        Assert.All(audit, entry =>
        {
            var values = $"{entry.Before}\n{entry.After}\n{entry.Reason}";
            Assert.DoesNotContain(current.ActivationToken, values, StringComparison.Ordinal);
            Assert.DoesNotContain(original.ActivationToken, values, StringComparison.Ordinal);
            Assert.DoesNotContain(passphrase, values, StringComparison.Ordinal);
        });

        Task<HttpResponseMessage> ActivateAsync(string handoff) => intended.PostAsJsonAsync("/api/v2/local-auth/activate",
            new LocalAuthenticationEndpoints.ActivateLocalAccountRequest(email, handoff, passphrase), ct);
    }
}
