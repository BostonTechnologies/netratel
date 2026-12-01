using System.Net;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using NetRatel.API.Services.Jobs;
using NetRatel.Application.Monitoring;
using NetRatel.Application.Secrets;
using NetRatel.Infrastructure.Identity.Authorization;
using NetRatel.Infrastructure.Identity.Branding;
using NetRatel.Infrastructure.Persistence;
using NetRatel.Shared.Contracts.Sensors;
using NetRatel.Shared.Sensors;

namespace NetRatel.API.Services.Sensors;

public sealed class SensorAdmission(IEffectiveAccessService access, OrchestratorDbContext db,
    SensorStore store, ITenantSecretService vault, IMonitoringPublishedFlowProvider publishedFlows,
    IOptionsMonitor<SensorRuntimeOptions> options, SensorMcpPolicy delegatedPolicy,
    IDeploymentBrandingService branding, IOptionsMonitor<ClientInstallationEndpointOptions> publicEndpoints)
{
    public Task<bool> AllowsAsync(ClaimsPrincipal actor, int tenantId, string permission, CancellationToken ct) =>
        access.AuthorizeAsync(actor, permission, tenantId, ct);

    public async Task RequireAsync(ClaimsPrincipal actor, int tenantId, string permission, CancellationToken ct)
    {
        if (tenantId <= 0 || !await access.AuthorizeAsync(actor, permission, tenantId, ct).ConfigureAwait(false) ||
            !await db.Tenants.AsNoTracking().AnyAsync(row => row.Id == tenantId, ct).ConfigureAwait(false))
            throw new SensorAdmissionException("sensor_tenant_permission_required");
    }

    public SensorAuthority Identity(ClaimsPrincipal actor)
    {
        var principalId = actor.FindFirstValue("netratel_principal_id");
        if (string.IsNullOrWhiteSpace(principalId)) throw new SensorAdmissionException("sensor_stable_identity_required");
        return new(principalId, actor.FindFirstValue("netratel_integration_credential_id"), delegatedPolicy.Captured);
    }

    public static ClaimsPrincipal Principal(SensorAuthority authority) =>
        JobScheduleAuthority.CreateSavedPrincipal(authority.PrincipalId, authority.IntegrationCredentialId);

    public async Task RequireExecutionAsync(SensorAuthority authority, int tenantId, CancellationToken ct)
    {
        await RequireAsync(Principal(authority), tenantId, NetRatelPermissions.SensorRun, ct).ConfigureAwait(false);
        await delegatedPolicy.RequireCurrentAsync(authority, tenantId, ct).ConfigureAwait(false);
    }

    public async Task<SensorSettings> AuthorizeDefinitionAsync(ClaimsPrincipal actor, int tenantId,
        SensorSettings settings, CancellationToken ct)
    {
        settings = SensorValidation.Normalize(settings);
        if (settings.PollIntervalSeconds < options.CurrentValue.MinimumIntervalSeconds)
            throw new SensorValidationException("sensor_interval_below_deployment_minimum");
        if (settings.Enabled) await RequireAsync(actor, tenantId, NetRatelPermissions.SensorRun, ct).ConfigureAwait(false);
        await RequireClientAsync(tenantId, settings.Source, ct).ConfigureAwait(false);
        if (settings.Source.AgentId is { } client &&
            !await store.SupportsClientSensorAsync(tenantId, client, SensorValidation.Endpoint(settings.Target).Kind, ct).ConfigureAwait(false))
            throw new SensorValidationException("sensor_client_capability_required");
        await RequireApprovalAsync(tenantId, settings, ct).ConfigureAwait(false);
        if (settings.Target is HttpSensorTarget { Authentication: { } authentication })
        {
            await RequireAsync(actor, tenantId, NetRatelPermissions.SecretUse, ct).ConfigureAwait(false);
            await vault.BindReferenceAsync(tenantId, authentication.Secret, ct).ConfigureAwait(false);
        }

        var flows = settings.Conditions.Select(condition => condition.PublishedFlowVersionId).OfType<Guid>().Distinct().ToArray();
        if (flows.Length != 0)
        {
            await RequireAsync(actor, tenantId, NetRatelPermissions.FlowRead, ct).ConfigureAwait(false);
            await RequireAsync(actor, tenantId, NetRatelPermissions.FlowExecute, ct).ConfigureAwait(false);
            foreach (var version in flows)
            {
                if (!await publishedFlows.IsPublishedAsync(tenantId, version, ct).ConfigureAwait(false))
                    throw new SensorValidationException("sensor_published_flow_unavailable");
            }
        }
        return settings;
    }

    public async Task<SensorTargetApproval> AuthorizePolicyAsync(ClaimsPrincipal actor, int tenantId,
        SensorTargetApproval input, CancellationToken ct)
    {
        var approval = SensorTargetPolicy.Normalize(input);
        await RequireClientAsync(tenantId, approval.Source, ct).ConfigureAwait(false);
        RequireAllowedAddressScope(approval, await RestrictionsAsync(ct).ConfigureAwait(false));
        if (!approval.HttpSecrets.IsDefaultOrEmpty)
        {
            await RequireAsync(actor, tenantId, NetRatelPermissions.SecretUse, ct).ConfigureAwait(false);
            foreach (var credential in approval.HttpSecrets)
                await vault.BindReferenceAsync(tenantId, credential.Secret, ct).ConfigureAwait(false);
        }
        return approval;
    }

    internal async Task<SensorTargetPolicyDefinition> RequireApprovalAsync(int tenantId, SensorSettings settings,
        CancellationToken ct, SensorEgressRestrictions? restrictions = null)
    {
        var approval = await store.FindApprovalAsync(tenantId, settings.Source, settings.Target, ct).ConfigureAwait(false);
        if (approval is null) throw new SensorAdmissionException("sensor_target_policy_required");
        RequireAllowedAddressScope(approval.Approval, restrictions ?? await RestrictionsAsync(ct).ConfigureAwait(false));
        return approval;
    }

    public async Task<SensorTargetReview> ReviewTargetAsync(ClaimsPrincipal actor, int tenantId, SensorSettings settings,
        CancellationToken ct)
    {
        settings = SensorValidation.Normalize(settings);
        await RequireClientAsync(tenantId, settings.Source, ct).ConfigureAwait(false);
        var existing = await store.FindApprovalAsync(tenantId, settings.Source, settings.Target, ct).ConfigureAwait(false);
        if (existing is not null)
        {
            RequireAllowedAddressScope(existing.Approval, await RestrictionsAsync(ct).ConfigureAwait(false));
            return new(true);
        }

        if (settings.Target is not HttpSensorTarget { Method: SensorHttpMethod.Get or SensorHttpMethod.Head, Authentication: null } http ||
            !http.Headers.IsDefaultOrEmpty ||
            !await AllowsAsync(actor, tenantId, NetRatelPermissions.SensorTargetPolicyManage, ct).ConfigureAwait(false))
            return new(false);

        var endpoint = SensorValidation.Endpoint(http);
        var suggestion = new SensorTargetApproval(settings.Source, endpoint.Protocol, endpoint.Host, endpoint.Port);
        var restrictions = await RestrictionsAsync(ct).ConfigureAwait(false);
        var addresses = restrictions.AddressScope(suggestion);
        if (!addresses.AllowsHost(suggestion.Host))
            throw new SensorAdmissionException("sensor_destination_prohibited");
        if (IPAddress.TryParse(suggestion.Host, out var literal) && !addresses.AllowsAddress(literal))
            return new(false);
        return new(false, suggestion);
    }

    public async Task<string?> ResolveSecretAsync(ClaimsPrincipal actor, int tenantId, SensorSettings settings,
        CancellationToken ct)
    {
        if (settings.Target is not HttpSensorTarget { Authentication: { } authentication }) return null;
        await RequireAsync(actor, tenantId, NetRatelPermissions.SecretUse, ct).ConfigureAwait(false);
        var resolved = await vault.ResolveForExecutionAsync(tenantId, [authentication.Secret], ct).ConfigureAwait(false);
        return resolved.Single().Value;
    }

    internal async Task<SensorEgressRestrictions> RestrictionsAsync(CancellationToken ct)
    {
        var deployment = options.CurrentValue;
        var endpoints = publicEndpoints.CurrentValue;
        var effective = await branding.GetEffectiveAsync(ct).ConfigureAwait(false);
        string?[] origins = [effective.SiteUrl.Value, effective.GatewayUrl?.Value, endpoints.PublicBaseUrl, endpoints.PublicGatewayBaseUrl];
        var hosts = deployment.ProtectedHosts.Concat(origins.Select(OriginHost).OfType<string>())
            .Select(host => SensorValidation.NormalizeHost(host))
            .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
        var networks = deployment.ProtectedNetworks.Select(network => IPNetwork.Parse(network).ToString())
            .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
        return new(hosts, networks);
    }

    public Task RequireClientAsync(int tenantId, SensorSource source, CancellationToken ct) =>
        source.AgentId is { } agentId ? RequireActiveClientAsync(tenantId, agentId, ct) : Task.CompletedTask;

    private async Task RequireActiveClientAsync(int tenantId, Guid agentId, CancellationToken ct)
    {
        if (!await db.Agents.AsNoTracking().AnyAsync(agent => agent.TenantId == tenantId && agent.Id == agentId && agent.IsEnabled &&
            agent.RevokedAtUtc == null && agent.DeletedAtUtc == null && agent.SupersededAtUtc == null, ct).ConfigureAwait(false))
            throw new SensorAdmissionException("sensor_client_unavailable");
    }

    private static string? OriginHost(string? endpoint) => Uri.TryCreate(endpoint, UriKind.Absolute, out var uri) &&
        uri.Scheme is "https" or "http" &&
        (uri.HostNameType is UriHostNameType.IPv4 or UriHostNameType.IPv6 || uri.IdnHost.Contains('.')) ? uri.IdnHost : null;

    private static void RequireAllowedAddressScope(SensorTargetApproval approval, SensorEgressRestrictions restrictions)
    {
        var policy = restrictions.AddressScope(approval);
        if (!policy.AllowsHost(approval.Host) ||
            IPAddress.TryParse(approval.Host, out var literal) && !policy.AllowsAddress(literal) ||
            approval.DnsResolver is { } resolver && !policy.AllowsAddress(SensorTargetPolicy.ParseResolver(resolver)))
            throw new SensorAdmissionException("sensor_destination_prohibited");
    }
}

internal sealed class SensorAdmissionException(string code) : UnauthorizedAccessException(code)
{
    public string Code { get; } = code;
}

public sealed record SensorEgressRestrictions(string[] Hosts, string[] Networks)
{
    public string Fingerprint { get; } = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
        string.Join('\n', Hosts) + "\n\n" + string.Join('\n', Networks))));

    public SensorAddressPolicy AddressScope(SensorTargetApproval approval) =>
        SensorAddressPolicy.FromConfiguration(approval.PrivateNetworks, Networks, Hosts);
}
