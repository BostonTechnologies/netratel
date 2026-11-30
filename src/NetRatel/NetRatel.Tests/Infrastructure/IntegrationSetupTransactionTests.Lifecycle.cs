using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using NetRatel.Application.Operations;
using NetRatel.Infrastructure.Identity;
using NetRatel.Infrastructure.Identity.Authorization;
using NetRatel.Infrastructure.Persistence;
using NetRatel.Infrastructure.Services;
using NetRatel.Shared.Connectivity;
using NetRatel.Tests.API;
using Xunit;

namespace NetRatel.Tests.Infrastructure;

public sealed partial class IntegrationSetupTransactionTests
{
    [Fact]
    public async Task Browser_only_OIDC_authority_is_blocked_for_every_scope_and_durable_assignment_allows_retry()
    {
        var ct = TestContext.Current.CancellationToken;
        var connection = await InitializeAsync();
        var protection = new EphemeralDataProtectionProvider();
        await using var session = Open(connection, protection);
        session.App.Tenants.AddRange(Enumerable.Range(703, 4).Select(id => new Tenant { Id = id, Name = $"Synthetic tenant {id}" }));
        await session.App.SaveChangesAsync(ct);
        var now = IntegrationCredentialLifetime.Reference(DateTimeOffset.UtcNow);
        var browser = new ClaimsPrincipal(new ClaimsIdentity([
            new("iss", "https://login.example.test/first"), new("sub", "synthetic-shared-subject"),
            new("name", "Synthetic operator"), new("email", "operator@example.test"), new("groups", "fixture-admin"),
            new("iat", now.ToUnixTimeSeconds().ToString()), new("exp", now.AddHours(1).ToUnixTimeSeconds().ToString())], "Oidc"));
        var resolver = new ApplicationPrincipalResolver(session.Identity);
        var owner = (await resolver.ResolveExternalAsync(browser, ct))!;
        ((ClaimsIdentity)browser.Identity!).AddClaim(new("netratel_principal_id", owner));
        var beforeLabel = await ApplicationPrincipalResolver.DescribeAsync(session.Identity, owner, ct);
        Assert.Equal("Synthetic operator", beforeLabel!.Label);
        Assert.Equal("operator@example.test", beforeLabel.Email);

        var otherIssuer = new ClaimsPrincipal(new ClaimsIdentity([new("iss", "https://login.example.test/second"),
            new("sub", "synthetic-shared-subject")], "Oidc"));
        var other = (await resolver.ResolveExternalAsync(otherIssuer, ct))!;
        Assert.NotEqual(owner, other);
        Assert.Equal("synthetic-shared-subject", (await ApplicationPrincipalResolver.DescribeAsync(session.Identity, other, ct))!.Label);
        var refreshed = new ClaimsPrincipal(new ClaimsIdentity(browser.Claims.Where(claim => claim.Type is not ("name" or "email" or "iat"))
            .Append(new Claim("name", "Renamed synthetic operator")).Append(new Claim("iat", now.AddSeconds(1).ToUnixTimeSeconds().ToString())), "Oidc"));
        Assert.Equal(owner, await resolver.ResolveExternalAsync(refreshed, ct));
        Assert.Equal(owner, await resolver.ResolveExternalAsync(browser, ct));
        var currentProfile = await ApplicationPrincipalResolver.DescribeAsync(session.Identity, owner, ct);
        Assert.Equal("Renamed synthetic operator", currentProfile!.Label);
        Assert.Null(currentProfile.Email);

        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        { ["Authorization:Oidc:AdminGroupId"] = "fixture-admin" }).Build();
        var access = new EffectiveAccessService(session.Identity, config);
        var credentials = new IntegrationCredentialService(session.Identity);
        var setup = new IntegrationSetupService(session.Identity, session.App, credentials,
            new IntegrationCredentialGrantValidator(session.Identity, session.App, access, TimeProvider.System), access,
            new McpOperatorPolicyAdministration(session.App), protection);
        await access.ReconcileBuiltInRolesAsync(ct);
        var permissions = IntegrationPermissionCatalog.Delegable.Select(permission => permission.Id).ToArray();
        var create = new IntegrationCredentialCreateRequest("Five synthetic tenants", IntegrationCredentialPurpose.HttpMcp,
            now.AddDays(7), Enumerable.Range(701, 5).SelectMany(id => permissions.Select(permission => new IntegrationCredentialGrantRequest(id, permission))).ToArray(),
            Resource, permissions);
        var policies = Plan(create);
        var requestId = Guid.NewGuid().ToString("N");
        var blocked = await Assert.ThrowsAsync<IntegrationCredentialGrantValidationException>(() => setup.ReviewAsync(browser, create, policies, ct));
        Assert.Equal(new[] { 0, 701, 702, 703, 704, 705 }, blocked.ReviewFailure!.BlockedScopes!.Select(scope => scope.TenantId));
        await Assert.ThrowsAsync<IntegrationCredentialGrantValidationException>(() => setup.CreateAsync(browser, requestId,
            create, policies, McpOperatorEnvironment.Production, ct));
        Assert.False(await session.Identity.IntegrationCredentials.AnyAsync(ct));
        var admin = await session.Identity.AccessRoles.SingleAsync(role => role.IsInstanceAdministratorRole, ct);
        var assignment = new PrincipalRoleAssignment { PrincipalId = owner, RoleId = admin.Id };
        session.Identity.PrincipalRoleAssignments.Add(assignment);
        await session.Identity.SaveChangesAsync(ct);
        await setup.ReviewAsync(browser, create, policies, ct);
        var issued = await setup.CreateAsync(browser, requestId, create, policies, McpOperatorEnvironment.Production, ct);
        var replay = await setup.CreateAsync(browser, requestId, create, policies, McpOperatorEnvironment.Production, ct);
        Assert.True(issued.Secret == replay.Secret, "The setup retry must recover the original handoff.");
        Assert.Equal(issued.CredentialId, replay.CredentialId);
        await setup.AcknowledgeAsync(owner, requestId, ct);
        Assert.Equal(6, await session.App.McpOperatorPolicies.CountAsync(row => row.IntegrationCredentialId == issued.CredentialId, ct));

        var bearer = new ClaimsPrincipal(new ClaimsIdentity([new("netratel_principal_id", owner),
            new("netratel_integration_credential_id", issued.CredentialId)], "McpLocalExecution"));
        foreach (var tenant in Enumerable.Range(701, 5)) Assert.True(await access.AuthorizeAsync(bearer, NetRatelPermissions.FlowRead, tenant, ct));
        Assert.False(await access.AuthorizeAsync(bearer, NetRatelPermissions.FlowRead, 706, ct));
        session.Identity.PrincipalRoleAssignments.Remove(assignment);
        await session.Identity.SaveChangesAsync(ct);
        Assert.False(await access.AuthorizeAsync(bearer, NetRatelPermissions.FlowRead, 701, ct));
        Assert.NotNull(await credentials.VerifyAsync(issued.Secret, IntegrationCredentialPurpose.HttpMcp, ct));
    }

    [Fact]
    public async Task Protected_rotation_serializes_retries_and_supports_overlap_abandonment_and_compromise()
    {
        var ct = TestContext.Current.CancellationToken;
        var connection = await InitializeAsync();
        var protection = new EphemeralDataProtectionProvider();
        var clock = new LifecycleClock();
        await using var host = await StartAccountApiAsync(connection, protection, clock: clock);
        using var api = IntegrationCredentialAccessEndpointTests.AccountClient(host, owner: Owner);
        using var wrongOwner = IntegrationCredentialAccessEndpointTests.AccountClient(host, owner: "other-owner");
        await using var setup = Open(connection, protection);
        var original = await new IntegrationCredentialService(setup.Identity, clock).CreateAsync(Owner,
            new("Synthetic API integration", IntegrationCredentialPurpose.Api, clock.GetUtcNow().AddDays(3), [new(701, NetRatelPermissions.FlowRead)]), ct);
        const string root = "/api/v2/account/integration-credentials/";
        var path = root + original.CredentialId + "/rotation";
        async Task<IntegrationCredentialSummary> ReadAsync() => Assert.Single((await api.GetFromJsonAsync<IntegrationCredentialSummary[]>(root, ct))!);
        var before = await ReadAsync();
        var request = new IntegrationKeyRotationRequest(Guid.NewGuid(), before.LifecycleRevision!, IntegrationKeyRotationMode.Planned);
        using (var denied = await wrongOwner.PostAsJsonAsync(path, request, ct)) Assert.Equal(HttpStatusCode.NotFound, denied.StatusCode);
        var concurrent = await Task.WhenAll(RotateAsync(request), RotateAsync(request));
        var delivery = concurrent[0];
        Assert.True(delivery.Key.Secret == concurrent[1].Key.Secret, "A duplicate request must recover the same replacement key.");
        using (var collision = await api.PostAsJsonAsync(path, request with { RequestId = Guid.NewGuid() }, ct)) Assert.Equal(HttpStatusCode.Conflict, collision.StatusCode);
        Assert.True(await AcceptedAsync(original.Secret));
        Assert.True(await AcceptedAsync(delivery.Key.Secret));
        var acknowledgement = new IntegrationKeyRotationAcknowledgement(delivery.ConfirmationRevision);
        for (var attempt = 0; attempt < 2; attempt++)
        {
            using var complete = await api.PostAsJsonAsync($"{path}/{request.RequestId:D}/acknowledge", acknowledgement, ct);
            Assert.Equal(HttpStatusCode.NoContent, complete.StatusCode);
        }
        Assert.False(await AcceptedAsync(original.Secret));
        Assert.True(await AcceptedAsync(delivery.Key.Secret));
        using (var alreadyCompleted = await api.PostAsJsonAsync(path, request, ct)) Assert.Equal(HttpStatusCode.Conflict, alreadyCompleted.StatusCode);

        var active = await ReadAsync();
        Assert.Equal(before.Id, active.Id);
        Assert.Equal(before.ExpiresAtUtc, active.ExpiresAtUtc);
        Assert.Equal(before.Grants, active.Grants);
        var abandoned = await RotateAsync(new(Guid.NewGuid(), active.LifecycleRevision!, IntegrationKeyRotationMode.Planned));
        clock.UtcNow = clock.GetUtcNow().AddMinutes(6);
        Assert.False(await AcceptedAsync(abandoned.Key.Secret));
        Assert.True(await AcceptedAsync(delivery.Key.Secret));
        await using (var cleanup = host.Services.CreateAsyncScope())
            await cleanup.ServiceProvider.GetRequiredService<IntegrationCredentialLifecycle>().CleanupRotationsAsync(ct);
        var compromise = await RotateAsync(new(Guid.NewGuid(), (await ReadAsync()).LifecycleRevision!, IntegrationKeyRotationMode.Compromise));
        Assert.False(await AcceptedAsync(delivery.Key.Secret));
        Assert.True(await AcceptedAsync(compromise.Key.Secret));
        clock.UtcNow = clock.GetUtcNow().AddMinutes(6);
        Assert.False(await AcceptedAsync(compromise.Key.Secret));

        var audited = await setup.Identity.IntegrationCredentialLifecycleEvents.Select(row => row.Action).ToArrayAsync(ct);
        Assert.Contains("rotation_retired", audited);
        Assert.Contains("rotation_acknowledged", audited);
        Assert.Contains("rotation_handoff_expired", audited);
        Assert.Contains("rotation_invalidated", audited);

        async Task<IntegrationKeyRotationDelivery> RotateAsync(IntegrationKeyRotationRequest rotation)
        {
            using var response = await api.PostAsJsonAsync(path, rotation, ct);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Equal("no-store", response.Headers.CacheControl!.ToString());
            return (await response.Content.ReadFromJsonAsync<IntegrationKeyRotationDelivery>(ct))!;
        }
        async Task<bool> AcceptedAsync(string bearer)
        {
            await using var scope = host.Services.CreateAsyncScope();
            return await scope.ServiceProvider.GetRequiredService<IIntegrationCredentialService>()
                .VerifyAsync(bearer, IntegrationCredentialPurpose.Api, ct) is not null;
        }
    }

    private sealed class LifecycleClock : TimeProvider
    {
        public DateTimeOffset UtcNow { get; set; } = IntegrationCredentialLifetime.Reference(DateTimeOffset.UtcNow);
        public override DateTimeOffset GetUtcNow() => UtcNow;
    }

    [Fact]
    public async Task Expiry_extension_preserves_the_bearer_and_independent_policy_deadlines()
    {
        var ct = TestContext.Current.CancellationToken;
        var connection = await InitializeAsync();
        var protection = new EphemeralDataProtectionProvider();
        var clock = new LifecycleClock();
        var oldExpiry = clock.GetUtcNow().AddDays(7);
        await using var setup = Open(connection, protection);
        var create = new IntegrationCredentialCreateRequest("Synthetic HTTP credential", IntegrationCredentialPurpose.HttpMcp,
            oldExpiry, [new(701, NetRatelPermissions.FlowRead), new(702, NetRatelPermissions.FlowRead)], Resource, [NetRatelPermissions.McpDiscoveryRead]);
        var plan = Plan(create).Select(policy => policy.TenantId == 702 ? policy with { ExpiresAtUtc = oldExpiry.AddDays(-1) } : policy).ToArray();
        var requestId = Guid.NewGuid().ToString("N");
        var issued = await setup.Setup.CreateAsync(Principal(), requestId, create, plan, McpOperatorEnvironment.Production, ct);
        await setup.Setup.AcknowledgeAsync(Owner, requestId, ct);
        var deny = await new McpOperatorPolicyAdministration(setup.App).CreateAsync(new("Synthetic flow denial", McpOperatorEnvironment.Production,
            McpOperatorPolicyEffect.Deny, 3, new(McpOperatorPrincipalSelectorKind.OAuthClientId, issued.CredentialId),
            new(McpOperatorTargetSelectorKind.Tenant, 701), null, McpOperatorOperationFamily.AutomationRead,
            "netratel_flows/get", new(), oldExpiry, null), Owner, ct);
        var auditFailure = new FailExpiryAuditOnce();
        await using var host = await StartAccountApiAsync(connection, protection, auditFailure, clock);
        using var api = IntegrationCredentialAccessEndpointTests.AccountClient(host, owner: Owner);
        using var wrongOwner = IntegrationCredentialAccessEndpointTests.AccountClient(host, owner: "other-owner");
        const string root = "/api/v2/account/integration-credentials/";
        var path = root + issued.CredentialId + "/expiry";
        var before = Assert.Single((await api.GetFromJsonAsync<IntegrationCredentialSummary[]>(root, ct))!);
        var exact = oldExpiry.AddMonths(3).AddTicks(123450);
        var request = new IntegrationExpiryPreviewRequest(exact, before.LifecycleRevision!);
        using var denied = await wrongOwner.PostAsJsonAsync(path + "/preview", request, ct);
        Assert.Equal(HttpStatusCode.NotFound, denied.StatusCode);
        using var reviewed = await api.PostAsJsonAsync(path + "/preview", request, ct);
        Assert.Equal(HttpStatusCode.OK, reviewed.StatusCode);
        var preview = (await reviewed.Content.ReadFromJsonAsync<IntegrationExpiryPreview>(ct))!;
        Assert.Equal(exact, preview.ExpiresAtUtc);
        Assert.Equal(new[] { 0, 701 }, preview.Policies.Where(policy => policy.WillExtend).Select(policy => policy.TenantId));
        Assert.Contains(preview.Policies, policy => policy.PolicyId == deny.PolicyId && !policy.WillExtend);
        Assert.Contains(preview.Policies, policy => policy.TenantId == 702 && !policy.WillExtend && policy.ExpiresAtUtc == oldExpiry.AddDays(-1));
        var confirmation = new IntegrationExpiryConfirmation(preview.PlanToken);
        auditFailure.Armed = true;
        using (var failed = await api.PostAsJsonAsync(path + "/confirm", confirmation, ct))
            Assert.Equal(HttpStatusCode.ServiceUnavailable, failed.StatusCode);
        Assert.Equal(oldExpiry, await setup.Identity.IntegrationCredentials.AsNoTracking().Select(row => row.ExpiresAtUtc).SingleAsync(ct));
        var rolledBack = await setup.App.McpOperatorPolicies.AsNoTracking().ToDictionaryAsync(policy => policy.Id, ct);
        Assert.All(preview.Policies, policy => Assert.Equal(policy.ExpiresAtUtc, rolledBack[policy.PolicyId].ExpiresAtUtc));

        var attempts = await Task.WhenAll(api.PostAsJsonAsync(path + "/confirm", confirmation, ct),
            api.PostAsJsonAsync(path + "/confirm", confirmation, ct));
        Assert.Single(attempts, attempt => attempt.StatusCode == HttpStatusCode.Conflict).Dispose();
        using var accepted = Assert.Single(attempts, attempt => attempt.StatusCode == HttpStatusCode.OK);
        var after = (await accepted.Content.ReadFromJsonAsync<IntegrationCredentialSummary>(ct))!;
        Assert.Equal(before.Grants, after.Grants);
        Assert.Equal(exact, after.ExpiresAtUtc);
        var persisted = await setup.App.McpOperatorPolicies.AsNoTracking().ToDictionaryAsync(policy => policy.Id, ct);
        Assert.All(preview.Policies, policy => Assert.Equal(policy.WillExtend ? exact : policy.ExpiresAtUtc, persisted[policy.PolicyId].ExpiresAtUtc));
        Assert.Equal(McpOperatorPolicyEffect.Deny, persisted[deny.PolicyId].Effect);

        var verifier = new IntegrationCredentialService(setup.Identity, clock);
        clock.UtcNow = oldExpiry.AddSeconds(1);
        Assert.NotNull(await verifier.VerifyAsync(issued.Secret, IntegrationCredentialPurpose.HttpMcp, ct));
        clock.UtcNow = exact.AddSeconds(1);
        Assert.Null(await verifier.VerifyAsync(issued.Secret, IntegrationCredentialPurpose.HttpMcp, ct));
        using var expired = await api.PostAsJsonAsync(path + "/preview", new IntegrationExpiryPreviewRequest(exact.AddMonths(1), after.LifecycleRevision!), ct);
        Assert.Equal(HttpStatusCode.Conflict, expired.StatusCode);
    }

    private sealed class FailExpiryAuditOnce : SaveChangesInterceptor
    {
        public bool Armed { get; set; }

        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData,
            InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (Armed && eventData.Context?.ChangeTracker.Entries<McpOperatorPolicyChangeAuditRecord>()
                .Any(entry => entry.State == EntityState.Added && entry.Entity.Action == "credential_expiry_extended") == true)
            {
                Armed = false;
                throw new TimeoutException("Synthetic failure at policy audit persistence.");
            }
            return base.SavingChangesAsync(eventData, result, cancellationToken);
        }
    }
}
