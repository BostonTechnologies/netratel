using System.Collections.Immutable;
using System.Security.Claims;
using NetRatel.Application.Monitoring;
using NetRatel.Application.Secrets;
using NetRatel.Infrastructure.Identity.Authorization;
using NetRatel.Infrastructure.Persistence;
using NetRatel.Shared.Contracts.Sensors;
using NetRatel.Shared.Contracts.Access;
using NetRatel.Shared.Contracts.Monitoring;
using NetRatel.Shared.Sensors;

namespace NetRatel.API.Services.Sensors;

public sealed class SensorApiService(SensorStore store, SensorAdmission admission, SensorTestQueue tests,
    SensorClientTestTransport clientTests, IMonitoringPublishedFlowProvider flows)
{
    public async Task<SensorPermissions> PermissionsAsync(int tenantId, ClaimsPrincipal actor, CancellationToken ct)
    {
        await admission.RequireSensorReadAsync(actor, tenantId, NetRatelPermissions.SensorRead, null, ct).ConfigureAwait(false);
        return new(await admission.AllowsAsync(actor, tenantId, NetRatelPermissions.SensorManage, ct).ConfigureAwait(false),
            await admission.AllowsAsync(actor, tenantId, NetRatelPermissions.SensorRun, ct).ConfigureAwait(false),
            await admission.AllowsAsync(actor, tenantId, NetRatelPermissions.SensorTargetPolicyManage, ct).ConfigureAwait(false))
        {
            CanReadAlerts = await admission.ReadScopeAsync(actor, tenantId, NetRatelPermissions.AlertRead, AccessResourceKind.Sensor, ct)
                .ConfigureAwait(false) is not { Length: 0 }
        };
    }

    public async Task<MonitoringPublishedFlowDto[]> PublishedFlowsAsync(int tenantId, ClaimsPrincipal actor, CancellationToken ct,
        Guid[]? pins = null, bool includeIncompatible = false)
    {
        await admission.RequireAsync(actor, tenantId, NetRatelPermissions.SensorManage, ct).ConfigureAwait(false);
        if (!await admission.AllowsAsync(actor, tenantId, NetRatelPermissions.FlowRead, ct).ConfigureAwait(false) ||
            !await admission.AllowsAsync(actor, tenantId, NetRatelPermissions.FlowExecute, ct).ConfigureAwait(false)) return [];
        if (pins is { Length: > 8 } || pins?.Contains(Guid.Empty) == true)
            throw new SensorValidationException("sensor_published_flow_unavailable");
        var active = await flows.ListPublishedAsync(tenantId, MonitoringLimits.MaximumRowsPerRead, ct).ConfigureAwait(false);
        var choices = active.Where(flow => includeIncompatible || flow.SensorIssue is null && !flow.FiltersSensors).ToList();
        foreach (var pin in (pins ?? []).Distinct())
        {
            if (choices.Any(flow => flow.PublishedFlowVersionId == pin)) continue;
            if (await flows.ReadVersionAsync(tenantId, pin, ct).ConfigureAwait(false) is { } pinned)
                choices.Add(pinned);
        }
        return choices.ToArray();
    }

    public async Task<SensorListPage> ListAsync(int tenantId, SensorListQuery query, ClaimsPrincipal actor, CancellationToken ct)
    {
        var sensors = await admission.RequireSensorReadAsync(actor, tenantId, NetRatelPermissions.SensorRead, null, ct).ConfigureAwait(false);
        if (await admission.AllowsAsync(actor, tenantId, NetRatelPermissions.SensorRead, ct).ConfigureAwait(false))
            return await store.ListAsync(tenantId, query, ct).ConfigureAwait(false);
        var clients = await admission.ReadScopeAsync(actor, tenantId, NetRatelPermissions.ClientRead, AccessResourceKind.Client, ct).ConfigureAwait(false);
        var history = await admission.ReadScopeAsync(actor, tenantId, NetRatelPermissions.SensorHistoryRead, AccessResourceKind.Sensor, ct).ConfigureAwait(false);
        return await store.ListAsync(tenantId, query, ct, sensors, clients, history).ConfigureAwait(false);
    }

    public async Task<SensorStateCount[]> SummaryAsync(int tenantId, ClaimsPrincipal actor, CancellationToken ct)
    {
        var scope = await admission.RequireSensorReadAsync(actor, tenantId, NetRatelPermissions.SensorRead, null, ct).ConfigureAwait(false);
        return await store.CountStatesAsync(tenantId, ct, scope).ConfigureAwait(false);
    }

    public async Task<SensorClientOption[]> ClientsAsync(int tenantId, string? search, int limit, ClaimsPrincipal actor,
        CancellationToken ct)
    {
        await admission.RequireAsync(actor, tenantId, NetRatelPermissions.SensorRead, ct).ConfigureAwait(false);
        return await store.ClientsAsync(tenantId, search, limit, ct).ConfigureAwait(false);
    }

    public async Task<SensorDefinition> GetAsync(int tenantId, Guid sensorId, ClaimsPrincipal actor, CancellationToken ct)
    {
        await admission.RequireSensorReadAsync(actor, tenantId, NetRatelPermissions.SensorRead, sensorId, ct).ConfigureAwait(false);
        var definition = await store.GetDetailsAsync(tenantId, sensorId, ct).ConfigureAwait(false);
        if (await admission.AllowsAsync(actor, tenantId, NetRatelPermissions.SensorRead, ct).ConfigureAwait(false)) return definition;
        var settings = definition.Settings;
        var clients = await admission.ReadScopeAsync(actor, tenantId, NetRatelPermissions.ClientRead, AccessResourceKind.Client, ct).ConfigureAwait(false);
        var hideClient = settings.Source.AgentId is { } agentId && clients is not null && !clients.Contains(agentId);
        return definition with
        {
            ClientName = hideClient ? null : definition.ClientName,
            Settings = settings with
            {
                Source = hideClient ? settings.Source with { AgentId = null } : settings.Source,
                Target = settings.Target is HttpSensorTarget http ? http with { Authentication = null } : settings.Target,
                Conditions = settings.Conditions.IsDefault ? [] : [.. settings.Conditions.Select(condition => condition with { PublishedFlowVersionId = null })]
            }
        };
    }

    public async Task<SensorDefinition> CreateAsync(int tenantId, SensorSettings settings, ClaimsPrincipal actor, CancellationToken ct)
    {
        await admission.RequireAsync(actor, tenantId, NetRatelPermissions.SensorManage, ct).ConfigureAwait(false);
        var validated = await admission.AuthorizeDefinitionAsync(actor, tenantId, settings, ct).ConfigureAwait(false);
        var owner = admission.Identity(actor);
        if (validated.Enabled)
            await admission.PreflightAsync(owner, owner, tenantId, validated, ct).ConfigureAwait(false);
        return await store.CreateAsync(tenantId, validated, owner, ct).ConfigureAwait(false);
    }

    public async Task<SensorDefinition> UpdateAsync(int tenantId, Guid sensorId, SensorWrite write, ClaimsPrincipal actor, CancellationToken ct)
    {
        await admission.RequireAsync(actor, tenantId, NetRatelPermissions.SensorManage, ct).ConfigureAwait(false);
        var validated = await admission.AuthorizeDefinitionAsync(actor, tenantId, write.Settings, ct).ConfigureAwait(false);
        var (definition, execution, flow) = await store.GetBindingsAsync(tenantId, sensorId, ct).ConfigureAwait(false);
        RequireRevision(definition, write.ExpectedRevision);
        var editor = admission.Identity(actor);
        // Editing another operator's check must not repurpose their execution grant.
        if (!SameProbe(definition.Settings, validated) && !SensorMcpPolicy.SameExecutionIdentity(execution, editor))
            throw new SensorAdmissionException("sensor_probe_change_requires_rebind");
        if (validated.Enabled)
            await admission.PreflightAsync(execution, flow, tenantId, validated, ct).ConfigureAwait(false);
        return await store.UpdateAsync(tenantId, sensorId, write with { Settings = validated }, editor, ct)
            .ConfigureAwait(false);
    }

    public async Task<SensorDefinition> SetEnabledAsync(int tenantId, Guid sensorId, long revision, bool enabled,
        ClaimsPrincipal actor, CancellationToken ct)
    {
        await admission.RequireAsync(actor, tenantId, NetRatelPermissions.SensorManage, ct).ConfigureAwait(false);
        if (enabled)
        {
            var (definition, execution, flow) = await store.GetBindingsAsync(tenantId, sensorId, ct).ConfigureAwait(false);
            RequireRevision(definition, revision);
            var settings = await admission.AuthorizeDefinitionAsync(actor, tenantId, definition.Settings with { Enabled = true }, ct)
                .ConfigureAwait(false);
            await admission.PreflightAsync(execution, flow, tenantId, settings, ct).ConfigureAwait(false);
        }
        return await store.SetEnabledAsync(tenantId, sensorId, revision, enabled, admission.Identity(actor), ct).ConfigureAwait(false);
    }

    private static void RequireRevision(SensorDefinition definition, long revision)
    {
        if (definition.Revision != revision)
            throw new SensorStoreException(SensorStoreFailure.Conflict, "sensor_revision_conflict");
    }

    private static bool SameAccount(SensorAuthority first, SensorAuthority second) =>
        first.PrincipalId == second.PrincipalId && first.IntegrationCredentialId == second.IntegrationCredentialId;

    private static bool SameProbe(SensorSettings original, SensorSettings proposed)
    {
        if (original.Source != proposed.Source) return false;
        if (original.Target is HttpSensorTarget left && proposed.Target is HttpSensorTarget right)
            return left with { Headers = [], MinimumStatus = right.MinimumStatus, MaximumStatus = right.MaximumStatus,
                Assertion = right.Assertion } == right with { Headers = [] } && left.Headers.SequenceEqual(right.Headers);
        if (original.Target is DnsSensorTarget dns && proposed.Target is DnsSensorTarget updated)
            return dns with { ExpectedValue = updated.ExpectedValue } == updated;
        return original.Target == proposed.Target;
    }

    public async Task<SensorAuthorityStatus> InspectAuthorityAsync(int tenantId, Guid sensorId, ClaimsPrincipal actor,
        CancellationToken ct)
    {
        await admission.RequireAsync(actor, tenantId, NetRatelPermissions.SensorManage, ct).ConfigureAwait(false);
        await admission.RequireSensorReadAsync(actor, tenantId, NetRatelPermissions.SensorRead, sensorId, ct).ConfigureAwait(false);
        var (definition, execution, flow) = await store.GetBindingsAsync(tenantId, sensorId, ct).ConfigureAwait(false);
        string? reason = null;
        try
        {
            await admission.InspectAsync(execution, flow, tenantId, definition.Settings, ct).ConfigureAwait(false);
        }
        catch (SensorAdmissionException error) { reason = error.Code; }
        catch (SensorValidationException error) { reason = error.Code; }
        catch (SecretProviderException) { reason = "sensor_credential_unavailable"; }
        return new(sensorId, definition.Revision, definition.Settings.Enabled, execution.DelegatedPolicyJson is not null,
            execution.IntegrationCredentialId is not null, SameAccount(execution, admission.Identity(actor)),
            !SameAccount(execution, flow), reason is null, reason);
    }

    public async Task<SensorDefinition> RebindAuthorityAsync(int tenantId, Guid sensorId, SensorRebindRequest request,
        ClaimsPrincipal actor, CancellationToken ct)
    {
        await admission.RequireAsync(actor, tenantId, NetRatelPermissions.SensorManage, ct).ConfigureAwait(false);
        await admission.RequireAsync(actor, tenantId, NetRatelPermissions.SensorRead, ct).ConfigureAwait(false);
        await admission.RequireAsync(actor, tenantId, NetRatelPermissions.SensorRun, ct).ConfigureAwait(false);
        var (definition, _, flow) = await store.GetBindingsAsync(tenantId, sensorId, ct).ConfigureAwait(false);
        RequireRevision(definition, request.ExpectedRevision);
        var validated = await admission.AuthorizeDefinitionAsync(actor, tenantId, definition.Settings, ct).ConfigureAwait(false);
        var owner = admission.Identity(actor);
        await admission.PreflightAsync(owner, request.TransferFlowAuthority ? owner : flow, tenantId, validated, ct)
            .ConfigureAwait(false);
        return await store.RebindAsync(tenantId, sensorId, request.ExpectedRevision, owner, request.TransferFlowAuthority, ct)
            .ConfigureAwait(false);
    }

    public async Task<SensorDefinition> CloneAsync(int tenantId, Guid sensorId, long revision, ClaimsPrincipal actor, CancellationToken ct)
    {
        await admission.RequireAsync(actor, tenantId, NetRatelPermissions.SensorManage, ct).ConfigureAwait(false);
        var definition = await store.GetAsync(tenantId, sensorId, ct).ConfigureAwait(false);
        if (definition.Revision != revision)
            throw new SensorStoreException(SensorStoreFailure.Conflict, "sensor_revision_conflict");
        var settings = definition.Settings;
        var target = settings.Target is HttpSensorTarget http ? http with { Authentication = null } : settings.Target;
        var draft = settings with
        {
            Target = target, Enabled = false, Name = settings.Name[..Math.Min(settings.Name.Length, 123)] + " copy",
            Conditions = [..settings.Conditions.Select(condition => condition with { PublishedFlowVersionId = null })]
        };
        return await CreateAsync(tenantId, draft, actor, ct).ConfigureAwait(false);
    }

    public async Task<bool> DeleteAsync(int tenantId, Guid sensorId, long revision, ClaimsPrincipal actor, CancellationToken ct)
    {
        await admission.RequireAsync(actor, tenantId, NetRatelPermissions.SensorManage, ct).ConfigureAwait(false);
        await store.RetireAsync(tenantId, sensorId, revision, admission.Identity(actor), ct).ConfigureAwait(false);
        return true;
    }

    public async Task<SensorHistoryPage> HistoryAsync(int tenantId, Guid sensorId, DateTimeOffset fromUtc,
        DateTimeOffset toUtc, long? before, int limit, ClaimsPrincipal actor, CancellationToken ct)
    {
        await admission.RequireSensorReadAsync(actor, tenantId, NetRatelPermissions.SensorHistoryRead, sensorId, ct).ConfigureAwait(false);
        return await store.HistoryAsync(tenantId, sensorId, fromUtc, toUtc, before, limit, ct).ConfigureAwait(false);
    }

    public async Task<SensorAlertLink[]> ActiveAlertsAsync(int tenantId, Guid sensorId, ClaimsPrincipal actor, CancellationToken ct)
    {
        await admission.RequireSensorReadAsync(actor, tenantId, NetRatelPermissions.SensorRead, sensorId, ct).ConfigureAwait(false);
        var allowed = await admission.ReadScopeAsync(actor, tenantId, NetRatelPermissions.AlertRead, AccessResourceKind.Sensor, ct).ConfigureAwait(false);
        if (allowed is not null && !allowed.Contains(sensorId)) return [];
        return await store.ActiveAlertsAsync(tenantId, sensorId,
            await admission.AllowsAsync(actor, tenantId, NetRatelPermissions.FlowRead, ct).ConfigureAwait(false), ct).ConfigureAwait(false);
    }

    public async Task<SensorAvailabilityPoint[]> AvailabilityAsync(int tenantId, Guid sensorId, DateTimeOffset fromUtc,
        DateTimeOffset toUtc, int points, ClaimsPrincipal actor, CancellationToken ct)
    {
        await admission.RequireSensorReadAsync(actor, tenantId, NetRatelPermissions.SensorHistoryRead, sensorId, ct).ConfigureAwait(false);
        return await store.AvailabilityAsync(tenantId, sensorId, fromUtc, toUtc, points, ct).ConfigureAwait(false);
    }

    public async Task<bool> RunAsync(int tenantId, Guid sensorId, long revision, ClaimsPrincipal actor, CancellationToken ct)
    {
        await admission.RequireAsync(actor, tenantId, NetRatelPermissions.SensorRun, ct).ConfigureAwait(false);
        var (definition, execution, _) = await store.GetBindingsAsync(tenantId, sensorId, ct).ConfigureAwait(false);
        RequireRevision(definition, revision);
        await admission.RequireExecutionAsync(execution, tenantId, ct).ConfigureAwait(false);
        await admission.RequireClientAsync(tenantId, definition.Settings.Source, ct).ConfigureAwait(false);
        await admission.RequireApprovalAsync(tenantId, definition.Settings, ct).ConfigureAwait(false);
        if (definition.Settings.Target is HttpSensorTarget { Authentication: not null })
            await admission.RequireAsync(actor, tenantId, NetRatelPermissions.SecretUse, ct).ConfigureAwait(false);
        return await store.RequestRunAsync(tenantId, sensorId, revision, admission.Identity(actor), ct).ConfigureAwait(false);
    }

    public async Task<SensorProbeResult> TestAsync(int tenantId, SensorSettings settings, ClaimsPrincipal actor, CancellationToken ct)
    {
        await admission.RequireAsync(actor, tenantId, NetRatelPermissions.SensorRun, ct).ConfigureAwait(false);
        if (settings is null) throw new SensorValidationException("sensor_invalid_definition");
        settings = await admission.AuthorizeDefinitionAsync(actor, tenantId, settings with { Enabled = false, Conditions = [] }, ct)
            .ConfigureAwait(false);
        var authority = admission.Identity(actor);
        await store.RecordTestAsync(tenantId, authority, ct).ConfigureAwait(false);
        return settings.Source.Kind == SensorSourceKind.Server
            ? await tests.EnqueueAsync(tenantId, settings, authority, ct).ConfigureAwait(false)
            : await clientTests.SubmitAsync(tenantId, settings, authority, ct).ConfigureAwait(false);
    }

    public async Task<SensorTargetPolicyDefinition[]> ListPoliciesAsync(int tenantId, int offset, int limit,
        ClaimsPrincipal actor, CancellationToken ct)
    {
        await admission.RequireAsync(actor, tenantId, NetRatelPermissions.SensorTargetPolicyManage, ct).ConfigureAwait(false);
        return await store.ListPoliciesAsync(tenantId, offset, limit, ct).ConfigureAwait(false);
    }

    public async Task<SensorTargetReview> ReviewTargetAsync(int tenantId, SensorSettings settings,
        ImmutableArray<string> privateNetworks, ClaimsPrincipal actor,
        CancellationToken ct)
    {
        await admission.RequireAsync(actor, tenantId, NetRatelPermissions.SensorManage, ct).ConfigureAwait(false);
        return await admission.ReviewTargetAsync(actor, tenantId, settings, privateNetworks, ct).ConfigureAwait(false);
    }

    public async Task<SensorTargetPolicyDefinition> SavePolicyAsync(int tenantId, Guid policyId, SensorTargetPolicyWrite write,
        ClaimsPrincipal actor, CancellationToken ct)
    {
        await admission.RequireAsync(actor, tenantId, NetRatelPermissions.SensorTargetPolicyManage, ct).ConfigureAwait(false);
        var approval = await admission.AuthorizePolicyAsync(actor, tenantId, write.Approval, ct).ConfigureAwait(false);
        return await store.SavePolicyAsync(tenantId, policyId, write with { Approval = approval }, admission.Identity(actor), ct)
            .ConfigureAwait(false);
    }

    public async Task<bool> DeletePolicyAsync(int tenantId, Guid policyId, long revision, ClaimsPrincipal actor, CancellationToken ct)
    {
        await admission.RequireAsync(actor, tenantId, NetRatelPermissions.SensorTargetPolicyManage, ct).ConfigureAwait(false);
        await store.DeletePolicyAsync(tenantId, policyId, revision, admission.Identity(actor), ct).ConfigureAwait(false);
        return true;
    }
}
