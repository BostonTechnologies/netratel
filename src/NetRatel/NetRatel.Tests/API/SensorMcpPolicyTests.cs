using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using NetRatel.API.Middleware;
using NetRatel.API.Services.Jobs;
using NetRatel.API.Services.Sensors;
using NetRatel.Application.Operations;
using NetRatel.Infrastructure.Identity;
using NetRatel.Infrastructure.Persistence;
using NetRatel.Infrastructure.Services;
using NetRatel.Shared.Operations;
using Xunit;

namespace NetRatel.Tests.API;

public sealed class SensorMcpPolicyTests
{
    private const string Issuer = "https://issuer.example.test";
    private const string Subject = "sensor-operator";
    private const string Client = "monitoring-mcp";
    private const string Resource = "https://mcp.example.test/mcp";
    private const string Group = "probe-operators";
    private const string Service = "synthetic-service";

    [Theory]
    [InlineData(McpOperatorPrincipalSelectorKind.OidcGroup, Group)]
    [InlineData(McpOperatorPrincipalSelectorKind.OAuthSubject, Subject)]
    [InlineData(McpOperatorPrincipalSelectorKind.OAuthClientId, Client)]
    [InlineData(McpOperatorPrincipalSelectorKind.MappedRole, "Operator")]
    public async Task Delegated_group_schedule_accepts_authorized_polls_and_unrelated_policy_revisions(
        McpOperatorPrincipalSelectorKind selector, string value)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var db = new OrchestratorDbContext(new DbContextOptionsBuilder<OrchestratorDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
        await using var identities = new NetRatelIdentityDbContext(new DbContextOptionsBuilder<NetRatelIdentityDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
        var owner = new ApplicationPrincipal { ExternalIssuer = Issuer, ExternalSubject = Subject };
        identities.ApplicationPrincipals.Add(owner);
        await identities.SaveChangesAsync(ct);
        var policy = new McpOperatorPolicyRecord
        {
            Id = Guid.NewGuid(), Name = "Group sensor access", Environment = McpOperatorEnvironment.Production,
            Effect = McpOperatorPolicyEffect.Allow, PrincipalSelectorKind = selector,
            PrincipalSelectorValue = value, TargetSelectorKind = McpOperatorTargetSelectorKind.Tenant, TenantId = 11,
            OperationFamily = McpOperatorOperationFamily.AutomationWrite, Operation = "netratel_sensors/create",
            ConstraintsJson = JsonSerializer.Serialize(new McpOperatorConstraints(), McpOperatorJsonContext.Default.McpOperatorConstraints),
            CreatedAtUtc = DateTimeOffset.UtcNow, CreatedBy = "fixture-reviewer", Version = 1
        };
        db.McpOperatorPolicies.Add(policy);
        await db.SaveChangesAsync(ct);

        var policies = new McpOperatorAuthorization(db);
        using var host = new HostBuilder().UseEnvironment(Environments.Production).Build();
        var clock = new ScheduleClock();
        var directory = new DirectoryOptions();
        var delegationOptions = new McpOperatorDelegationOptions { Enabled = true, ServicePrincipal = Service };
        var configuration = new ConfigurationBuilder().AddInMemoryCollection().Build();
        configuration["Integration:HttpMcp:PublicResourceUri"] = Resource;
        var sensorPolicy = new SensorMcpPolicy(policies, new IntegrationCredentialService(identities),
            new ApplicationPrincipalResolver(identities), host.Services.GetRequiredService<IHostEnvironment>(),
            new McpRecurringOAuthAuthority(db, clock), directory, clock, delegationOptions, configuration);
        var identity = new McpOperatorDelegationIdentity(Subject, Client, Client, [Group], ["Operator"], ["netratel.mcp.write"])
        {
            ExternalIssuer = Issuer, ExternalIssuedAtUtc = DateTimeOffset.UtcNow.AddMinutes(-1),
            ExternalExpiresAtUtc = DateTimeOffset.UtcNow.AddMinutes(5)
        };
        var http = new DefaultHttpContext();
        http.Items[McpOperatorDelegationMiddleware.HttpContextItemKey] = new McpOperatorDelegation(identity, Service,
            "netratel_sensors", "create", "sensor-request", DateTimeOffset.UtcNow.AddSeconds(30), Resource, "prod", 11);
        var caller = new McpOperatorPrincipal(Subject, Client, Client, identity.Groups.ToHashSet(), identity.Roles.ToHashSet(),
            identity.Scopes.ToHashSet(), Service);
        var decision = await policies.EvaluateAsync(new(policy.Environment, caller, 11, null, null, policy.OperationFamily,
            policy.Operation, caller.Scopes, McpOperatorConfirmationClass.StandardMutation, "sensor-test", "sensor-request",
            McpResource: Resource, McpInstance: "prod", Tool: "netratel_sensors"), ct);
        Assert.True(decision.IsAllowed, decision.FailureCode);
        sensorPolicy.Capture(http, decision, Service);
        Assert.NotNull(sensorPolicy.Captured);
        var saved = new SensorAuthority(owner.Id, null, sensorPolicy.Captured);
        async Task DeniedAsync(string code, int tenant = 11)
        {
            var error = await Assert.ThrowsAsync<SensorAdmissionException>(() => sensorPolicy.RequireCurrentAsync(saved, tenant, ct));
            Assert.Equal(code, error.Code);
        }

        await DeniedAsync("sensor_oauth_authority_unavailable");
        var grant = new SensorOidcEntitlement
        {
            TenantId = 11, Issuer = Issuer, Subject = Subject, ClientId = Client, AuthorizedParty = Client,
            Resource = Resource, Instance = "prod", ServicePrincipal = Service, Groups = [Group], Roles = ["Operator"],
            Scopes = ["netratel.mcp.write"], IssuedAtUtc = clock.Now, ExpiresAtUtc = clock.Now.AddMinutes(30)
        };
        directory.CurrentValue = new() { OidcEntitlements = [grant] };
        clock.Now = clock.Now.AddMinutes(10);
        await sensorPolicy.RequireCurrentAsync(saved, 11, ct);
        await DeniedAsync("sensor_delegated_schedule_policy_required", 12);
        delegationOptions.Enabled = false;
        await DeniedAsync("sensor_delegated_schedule_policy_required");
        delegationOptions.Enabled = true;
        configuration["Integration:HttpMcp:PublicResourceUri"] = "https://other.example.test/mcp";
        await DeniedAsync("sensor_delegated_schedule_policy_required");
        configuration["Integration:HttpMcp:PublicResourceUri"] = Resource;
        if (selector == McpOperatorPrincipalSelectorKind.OidcGroup)
        {
            grant.Groups[0] = "former-group";
            await DeniedAsync("sensor_delegated_schedule_policy_changed");
            grant.Groups[0] = Group;
        }
        grant.Scopes[0] = "netratel.mcp.read";
        await DeniedAsync("sensor_delegated_schedule_policy_changed");
        grant.Scopes[0] = "netratel.mcp.write";
        policy.Name = "Renamed grant";
        policy.Version++;
        await db.SaveChangesAsync(ct);
        await sensorPolicy.RequireCurrentAsync(saved, 11, ct);
        policy.LifecycleState = McpOperatorPolicyLifecycleState.Revoked;
        await db.SaveChangesAsync(ct);
        await DeniedAsync("sensor_delegated_schedule_policy_changed");
        clock.Now = grant.ExpiresAtUtc;
        await DeniedAsync("sensor_oauth_authority_unavailable");
    }

    private sealed class DirectoryOptions : IOptionsMonitor<SensorRuntimeOptions>
    {
        public SensorRuntimeOptions CurrentValue { get; set; } = new();
        public SensorRuntimeOptions Get(string? name) => CurrentValue;
        public IDisposable? OnChange(Action<SensorRuntimeOptions, string?> listener) => null;
    }

    private sealed class ScheduleClock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => Now;
    }
}
