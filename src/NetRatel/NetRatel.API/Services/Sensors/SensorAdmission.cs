using System.Collections.Immutable;
using System.Net;
using System.Net.Sockets;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using NetRatel.Application.Monitoring;
using NetRatel.Application.Secrets;
using NetRatel.Infrastructure.Identity.Authorization;
using NetRatel.Infrastructure.Identity.Branding;
using NetRatel.Infrastructure.Persistence;
using NetRatel.Shared.Contracts.Sensors;
using NetRatel.Shared.Contracts.Access;
using NetRatel.Shared.Sensors;

namespace NetRatel.API.Services.Sensors;

public sealed class SensorAdmission(IEffectiveAccessService access, OrchestratorDbContext db,
    SensorStore store, ITenantSecretService vault, IMonitoringPublishedFlowProvider publishedFlows,
    IOptionsMonitor<SensorRuntimeOptions> options, SensorMcpPolicy delegatedPolicy,
    IDeploymentBrandingService branding, IOptionsMonitor<ClientInstallationEndpointOptions> publicEndpoints)
{
    private static readonly SensorDnsResolverOption[] PublicDnsResolvers =
    [
        new("Cloudflare", "1.1.1.1"),
        new("Google", "8.8.8.8"),
        new("Quad9", "9.9.9.9")
    ];

    private static readonly string[] LocalDnsSuffixes =
        ["corp", "example", "home", "home.arpa", "internal", "invalid", "lan", "local", "localdomain", "localhost", "onion", "test"];

    public Task<bool> AllowsAsync(ClaimsPrincipal actor, int tenantId, string permission, CancellationToken ct) =>
        access.AuthorizeAsync(actor, permission, tenantId, ct);

    public Task<Guid[]?> ReadScopeAsync(ClaimsPrincipal actor, int tenantId, string permission, AccessResourceKind kind, CancellationToken ct) =>
        access.GetAuthorizedResourceIdsAsync(actor, permission, tenantId, kind, ct);

    public async Task<Guid[]?> RequireSensorReadAsync(ClaimsPrincipal actor, int tenantId, string permission, Guid? sensorId, CancellationToken ct)
    {
        var ids = await ReadScopeAsync(actor, tenantId, permission, AccessResourceKind.Sensor, ct).ConfigureAwait(false);
        if (sensorId == Guid.Empty || ids is { Length: 0 } ||
            sensorId is { } id && ids is not null && !ids.Contains(id) ||
            !await HasActiveTenantAsync(tenantId, ct).ConfigureAwait(false))
            throw new SensorAdmissionException("sensor_tenant_permission_required");
        return ids;
    }

    public async Task RequireAsync(ClaimsPrincipal actor, int tenantId, string permission, CancellationToken ct)
    {
        // Check the principal for every request. Even a global administrator
        // must resolve to a live, positive tenant in this deployment.
        var authorized = await access.AuthorizeAsync(actor, permission, tenantId, ct).ConfigureAwait(false);
        if (!authorized ||
            !await HasActiveTenantAsync(tenantId, ct).ConfigureAwait(false))
            throw new SensorAdmissionException("sensor_tenant_permission_required");
    }

    private Task<bool> HasActiveTenantAsync(int tenantId, CancellationToken ct) =>
        db.Tenants.AsNoTracking().AnyAsync(row => row.Id > 0 && row.Id == tenantId && row.DeletedAtUtc == null, ct);

    public SensorAuthority Identity(ClaimsPrincipal actor)
    {
        var principalId = actor.FindFirstValue("netratel_principal_id");
        if (string.IsNullOrWhiteSpace(principalId)) throw new SensorAdmissionException("sensor_stable_identity_required");
        return new(principalId, actor.FindFirstValue("netratel_integration_credential_id"), delegatedPolicy.Captured);
    }

    public static ClaimsPrincipal Principal(SensorAuthority authority)
    {
        // Use current tenant assignments, never an operator role cached from a browser session.
        var identity = new ClaimsIdentity("SensorExecutionAuthority");
        identity.AddClaim(new("netratel_principal_id", authority.PrincipalId));
        if (authority.IntegrationCredentialId is { } id)
            identity.AddClaim(new("netratel_integration_credential_id", id));
        return new(identity);
    }

    public async Task RequireExecutionAsync(SensorAuthority authority, int tenantId, CancellationToken ct, bool test = false)
    {
        if (string.IsNullOrWhiteSpace(authority.PrincipalId))
            throw new SensorAdmissionException("sensor_stable_identity_required");
        await delegatedPolicy.RequireCurrentAsync(authority, tenantId, ct, test).ConfigureAwait(false);
        var saved = Principal(authority);
        await RequireAsync(saved, tenantId, NetRatelPermissions.SensorRun, ct).ConfigureAwait(false);
        if (!test && authority.DelegatedPolicyJson is not null)
            await RequireAsync(saved, tenantId, NetRatelPermissions.SensorManage, ct).ConfigureAwait(false);
    }

    internal async Task PreflightAsync(SensorAuthority execution, SensorAuthority flow, int tenantId, SensorSettings settings,
        CancellationToken ct)
    {
        await RequireExecutionAsync(execution, tenantId, ct).ConfigureAwait(false);
        if (settings.Target is HttpSensorTarget { Authentication: not null } &&
            !await AllowsAsync(Principal(execution), tenantId, NetRatelPermissions.SecretUse, ct).ConfigureAwait(false))
            throw new SensorAdmissionException("sensor_execution_secret_permission_required");
        foreach (var version in settings.Conditions.Select(condition => condition.PublishedFlowVersionId).OfType<Guid>().Distinct())
        {
            if (!await publishedFlows.CanExecuteAsync(tenantId, version, flow.PrincipalId, flow.IntegrationCredentialId,
                    sensor: true, ct).ConfigureAwait(false))
                throw new SensorAdmissionException("sensor_flow_authority_unavailable");
        }
    }

    internal async Task InspectAsync(SensorAuthority execution, SensorAuthority flow, int tenantId, SensorSettings settings,
        CancellationToken ct)
    {
        await PreflightAsync(execution, flow, tenantId, settings, ct).ConfigureAwait(false);
        var problem = await ExecutorProblemAsync(tenantId, settings.Source, SensorValidation.Endpoint(settings.Target), ct)
            .ConfigureAwait(false);
        if (problem is not null) throw new SensorAdmissionException(problem);
        await RequireApprovalAsync(tenantId, settings, ct).ConfigureAwait(false);
        if (settings.Target is HttpSensorTarget { Authentication: { } authentication })
            await vault.BindReferenceAsync(tenantId, authentication.Secret, ct).ConfigureAwait(false);
    }

    public async Task<SensorSettings> AuthorizeDefinitionAsync(ClaimsPrincipal actor, int tenantId,
        SensorSettings settings, CancellationToken ct)
    {
        settings = SensorValidation.Normalize(settings);
        if (settings.PollIntervalSeconds < options.CurrentValue.MinimumIntervalSeconds)
            throw new SensorValidationException("sensor_interval_below_deployment_minimum");
        if (settings.Enabled) await RequireAsync(actor, tenantId, NetRatelPermissions.SensorRun, ct).ConfigureAwait(false);
        var executorProblem = await ExecutorProblemAsync(tenantId, settings.Source, SensorValidation.Endpoint(settings.Target), ct)
            .ConfigureAwait(false);
        if (executorProblem is not null) throw new SensorValidationException(executorProblem);
        var policy = await RequireApprovalAsync(tenantId, settings, ct).ConfigureAwait(false);
        if (settings.Target is DnsSensorTarget dns)
            settings = settings with { Target = dns with { Resolver = policy.Approval.DnsResolver } };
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
                var saved = await publishedFlows.ReadVersionAsync(tenantId, version, ct).ConfigureAwait(false);
                if (saved is { Disabled: true }) throw new SensorValidationException("sensor_published_flow_disabled");
                if (saved?.SensorIssue is { } issue)
                    throw new SensorValidationException(issue.Code) { FlowIssue = issue };
                if (!await publishedFlows.IsSourceCompatibleAsync(tenantId, version, sensor: true, ct).ConfigureAwait(false))
                    throw new SensorValidationException("incident_template_source_incompatible");
            }
        }
        return settings;
    }

    public async Task<SensorTargetApproval> AuthorizePolicyAsync(ClaimsPrincipal actor, int tenantId,
        SensorTargetApproval input, CancellationToken ct)
    {
        var approval = SensorTargetPolicy.Normalize(input);
        await RequireClientAsync(tenantId, approval.Source, ct).ConfigureAwait(false);
        if (approval.PublicInstanceCheck && !await IsInstanceAdministratorAsync(actor, ct).ConfigureAwait(false))
            throw new SensorAdmissionException("sensor_instance_approval_permission_required");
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
        ImmutableArray<string> privateNetworks, CancellationToken ct)
    {
        settings = SensorValidation.Normalize(settings);
        var endpoint = SensorValidation.Endpoint(settings.Target);
        var restrictions = await RestrictionsAsync(ct).ConfigureAwait(false);
        var executorProblem = await ExecutorProblemAsync(tenantId, settings.Source, endpoint, ct).ConfigureAwait(false);
        if (executorProblem is not null) return new(false) { Reason = executorProblem };

        var existing = await store.FindEndpointPolicyAsync(tenantId, settings.Source, endpoint, ct).ConfigureAwait(false);
        var requestedNetworks = SensorTargetPolicy.NormalizePrivateNetworks(privateNetworks);
        var approval = existing?.Approval ?? new SensorTargetApproval(settings.Source, endpoint.Protocol, endpoint.Host, endpoint.Port);
        var accessSnapshot = settings.Target is DnsSensorTarget
            ? await access.GetSnapshotAsync(actor, tenantId, ct).ConfigureAwait(false) : null;
        var review = new SensorTargetReview(false);
        if (accessSnapshot?.Permissions.Contains(NetRatelPermissions.SensorTargetPolicyManage) == true &&
            requestedNetworks.IsEmpty && approval.PrivateNetworks.IsDefaultOrEmpty)
            review = review with { DnsResolverOptions = EligibleDnsResolvers(approval, restrictions) };

        if (existing is not null && SensorTargetPolicy.Grants(existing.Approval, settings.Source, settings.Target) &&
            (requestedNetworks.IsEmpty || requestedNetworks.SequenceEqual(existing.Approval.PrivateNetworks)))
        {
            var problem = DestinationProblem(approval, restrictions);
            return problem is null ? review with { Approved = true, DnsResolver = approval.DnsResolver }
                : review with { Reason = problem };
        }

        if (settings.Target is DnsSensorTarget dns)
            approval = approval with { DnsResolver = dns.Resolver ?? approval.DnsResolver };
        if (!requestedNetworks.IsEmpty) approval = approval with { PrivateNetworks = requestedNetworks };
        if (restrictions.AllowsPublicInstanceCheck(approval)) approval = approval with { PublicInstanceCheck = true };
        var blocked = DestinationProblem(approval, restrictions);
        if (blocked is not null) return review with { Reason = blocked };

        accessSnapshot ??= await access.GetSnapshotAsync(actor, tenantId, ct).ConfigureAwait(false);
        if (approval.PublicInstanceCheck && !accessSnapshot.IsInstanceAdministrator)
            return review with { Reason = "sensor_instance_approval_permission_required" };
        if (!accessSnapshot.Permissions.Contains(NetRatelPermissions.SensorTargetPolicyManage))
            return review with { Reason = "sensor_target_approval_permission_required" };
        if (settings.Target is HttpSensorTarget http &&
            (http.Method == SensorHttpMethod.Post || http.Authentication is not null || !http.Headers.IsDefaultOrEmpty))
            return review with { Reason = "sensor_advanced_target_policy_required" };

        return review with
        {
            SuggestedApproval = SensorTargetPolicy.Normalize(approval),
            DnsResolver = approval.DnsResolver,
            PolicyToUpdate = existing is null ? null : new(existing.PolicyId, existing.Revision)
        };
    }

    private SensorDnsResolverOption[]? EligibleDnsResolvers(SensorTargetApproval approval, SensorEgressRestrictions restrictions)
    {
        var deployment = options.CurrentValue;
        var scope = restrictions.AddressScope(approval);
        if (!deployment.EnablePublicDnsResolverPresets ||
            (!scope.AllowsHost(approval.Host) && approval.Host != restrictions.PublicSite?.Host) ||
            LocalDnsSuffixes.Concat(deployment.PrivateDnsSuffixes.Select(SensorRuntimeOptions.NormalizeDnsSuffix))
                .Any(suffix => approval.Host.Equals(suffix, StringComparison.Ordinal) ||
                    approval.Host.EndsWith("." + suffix, StringComparison.Ordinal)))
            return null;

        var eligible = PublicDnsResolvers.Where(resolver => scope.AllowsAddress(IPAddress.Parse(resolver.Address))).ToArray();
        return eligible.Length > 0 ? eligible : null;
    }

    private async Task<bool> IsInstanceAdministratorAsync(ClaimsPrincipal actor, CancellationToken ct) =>
        (await access.GetSnapshotAsync(actor, null, ct).ConfigureAwait(false)).IsInstanceAdministrator;

    private async Task<string?> ExecutorProblemAsync(int tenantId, SensorSource source, SensorEndpoint endpoint, CancellationToken ct)
    {
        await RequireClientAsync(tenantId, source, ct).ConfigureAwait(false);
        if (source.AgentId is { } client)
            return await store.SupportsClientSensorAsync(tenantId, client, endpoint.Kind, ct).ConfigureAwait(false)
                ? null : "sensor_client_capability_required";
        if (endpoint.Kind != SensorKind.Icmp) return null;
        AddressFamily? family = IPAddress.TryParse(endpoint.Host, out var address) ? address.AddressFamily : null;
        return SensorProbeRunner.IcmpCapability(family) switch
        {
            SensorFailure.None => null,
            SensorFailure.ExecutorPermissionDenied => "sensor_server_icmp_permission_required",
            _ => "sensor_server_icmp_unsupported"
        };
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
        var protectedHosts = deployment.ProtectedHosts.Select(host => SensorValidation.NormalizeHost(host)).ToArray();
        var hosts = protectedHosts.Concat(origins.Select(OriginHost).OfType<string>().Select(host => SensorValidation.NormalizeHost(host)))
            .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
        var networks = deployment.ProtectedNetworks.Select(network => IPNetwork.Parse(network).ToString())
            .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
        var publicSite = PublicListener(effective.SiteUrl.Value);
        if (publicSite is { } site)
        {
            if (!SensorAddressPolicy.FromConfiguration([], networks, protectedHosts).AllowsHost(site.Host))
                publicSite = null;
            else if (origins.Skip(1).Select(PublicListener).Any(listener => listener is { } other &&
                other.Host == site.Host && other.Port == site.Port))
                publicSite = site with { Port = 0 };
        }
        return new(hosts, networks, publicSite);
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

    private static SensorEndpoint? PublicListener(string? origin) =>
        Uri.TryCreate(origin, UriKind.Absolute, out var uri) && uri.Scheme is "https" or "http" &&
        uri.HostNameType == UriHostNameType.Dns && uri.IdnHost.Contains('.') ? SensorValidation.HttpEndpoint(uri) : null;

    private static void RequireAllowedAddressScope(SensorTargetApproval approval, SensorEgressRestrictions restrictions)
    {
        if (DestinationProblem(approval, restrictions) is { } problem) throw new SensorAdmissionException(problem);
    }

    private static string? DestinationProblem(SensorTargetApproval approval, SensorEgressRestrictions restrictions)
    {
        var policy = restrictions.AddressScope(approval);
        if (approval.Protocol == SensorProtocol.Dns)
            return approval.DnsResolver is { } resolver ? AddressProblem(SensorTargetPolicy.ParseResolver(resolver), policy)
                : "sensor_dns_resolver_required";
        if ((approval.PublicInstanceCheck && !restrictions.AllowsPublicInstanceCheck(approval)) || !policy.AllowsHost(approval.Host))
            return "sensor_destination_prohibited";
        return IPAddress.TryParse(approval.Host, out var literal) ? AddressProblem(literal, policy) : null;
    }

    private static string? AddressProblem(IPAddress address, SensorAddressPolicy policy) =>
        policy.IsProhibitedAddress(address) ? "sensor_destination_prohibited"
        : !policy.AllowsAddress(address) ? "sensor_private_network_approval_required" : null;
}

internal sealed class SensorAdmissionException(string code) : UnauthorizedAccessException(code)
{
    public string Code { get; } = code;

    internal static SensorFailure Classify(UnauthorizedAccessException error) =>
        error is SensorAdmissionException denied ? denied.Code switch
        {
            "sensor_stable_identity_required" or "sensor_delegated_identity_unavailable" or "sensor_oauth_authority_unavailable"
                => SensorFailure.ExecutionIdentityUnavailable,
            "sensor_tenant_permission_required" or "sensor_execution_secret_permission_required"
                => SensorFailure.ExecutionPermissionDenied,
            "sensor_delegated_schedule_policy_required" or "sensor_delegated_schedule_policy_changed"
                => SensorFailure.DelegatedPolicyDenied,
            "sensor_delegated_credential_unavailable" => SensorFailure.ExecutionCredentialUnavailable,
            "sensor_target_policy_required" or "sensor_destination_prohibited" or "sensor_dns_resolver_required" or
                "sensor_private_network_approval_required" => SensorFailure.DestinationDenied,
            "sensor_client_unavailable" => SensorFailure.ExecutorUnavailable,
            _ => SensorFailure.PolicyDenied
        } : SensorFailure.PolicyDenied;
}

public sealed record SensorEgressRestrictions(string[] Hosts, string[] Networks, SensorEndpoint? PublicSite = null)
{
    public string Fingerprint { get; } = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
        string.Join('\n', Hosts) + "\n\n" + string.Join('\n', Networks) + "\n\n" + PublicSite?.Label)));

    public bool AllowsPublicInstanceCheck(SensorTargetApproval approval) =>
        PublicSite is { } site && approval.Host == site.Host && approval.Source.Kind == SensorSourceKind.Server &&
        approval.PrivateNetworks.IsDefaultOrEmpty && (approval.Protocol == SensorProtocol.Icmp ||
            approval.Protocol is SensorProtocol.Tcp or SensorProtocol.Tls && approval.Port == site.Port);

    public SensorAddressPolicy AddressScope(SensorTargetApproval approval) =>
        SensorAddressPolicy.FromConfiguration(approval.PrivateNetworks, Networks,
            approval.PublicInstanceCheck && AllowsPublicInstanceCheck(approval) ? Hosts.Where(host => host != approval.Host) : Hosts);
}
