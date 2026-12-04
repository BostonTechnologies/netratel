using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using NetRatel.Shared.Contracts.Sensors;
using NetRatel.Shared.Sensors;

namespace NetRatel.Infrastructure.Persistence;

public sealed partial class SensorStore
{
    public async Task<SensorTargetPolicyDefinition?> FindApprovalAsync(int tenantId, SensorSource source,
        SensorTarget target, CancellationToken ct)
    {
        var definition = await FindEndpointPolicyAsync(tenantId, source, SensorValidation.Endpoint(target), ct).ConfigureAwait(false);
        return definition is not null && SensorTargetPolicy.Grants(definition.Approval, source, target) ? definition : null;
    }

    public async Task<SensorTargetPolicyDefinition?> FindEndpointPolicyAsync(int tenantId, SensorSource source,
        SensorEndpoint endpoint, CancellationToken ct)
    {
        RequireTenant(tenantId);
        var row = await Policies(tenantId).AsNoTracking().SingleOrDefaultAsync(item =>
            item.SourceKind == source.Kind && item.AgentId == source.AgentId &&
            item.Protocol == endpoint.Protocol && item.Host == endpoint.Host && item.Port == endpoint.Port, ct).ConfigureAwait(false);
        return row is null ? null : Policy(row);
    }

    public async Task<SensorTargetPolicyDefinition[]> ListPoliciesAsync(int tenantId, int offset, int limit, CancellationToken ct)
    {
        RequireTenant(tenantId);
        if (offset is < 0 or > SensorLimits.MaximumApprovalsPerTenant || limit is < 1 or > SensorLimits.MaximumListSize)
            throw new SensorValidationException("sensor_invalid_page");
        var rows = await Policies(tenantId).AsNoTracking().OrderBy(row => row.Host).ThenBy(row => row.PolicyId)
            .Skip(offset).Take(limit).ToArrayAsync(ct).ConfigureAwait(false);
        return rows.Select(Policy).ToArray();
    }

    public async Task<SensorTargetPolicyDefinition> SavePolicyAsync(int tenantId, Guid policyId, SensorTargetPolicyWrite write,
        SensorAuthority authority, CancellationToken ct)
    {
        RequireTenant(tenantId);
        if (policyId == Guid.Empty) throw new SensorValidationException("sensor_invalid_policy_id");
        var approval = SensorTargetPolicy.Normalize(write.Approval);
        await using var transaction = await db.Database.BeginTransactionAsync(ct).ConfigureAwait(false);
        await LockTenantAsync(tenantId, ct).ConfigureAwait(false);
        var policies = Policies(tenantId);
        var row = await policies.AsTracking().SingleOrDefaultAsync(item => item.PolicyId == policyId, ct).ConfigureAwait(false);
        RequireRevision(row?.Revision ?? 0, write.ExpectedRevision);
        if (await policies.AnyAsync(item => item.PolicyId != policyId && item.SourceKind == approval.Source.Kind &&
            item.AgentId == approval.Source.AgentId && item.Protocol == approval.Protocol && item.Host == approval.Host &&
            item.Port == approval.Port, ct).ConfigureAwait(false))
            throw new SensorStoreException(SensorStoreFailure.Conflict, "sensor_policy_target_exists");
        if (row is null)
        {
            if (await policies.CountAsync(ct).ConfigureAwait(false) >= SensorLimits.MaximumApprovalsPerTenant)
                throw new SensorStoreException(SensorStoreFailure.Capacity, "sensor_policy_capacity_exceeded");
            row = new() { TenantId = tenantId, PolicyId = policyId };
            db.SensorTargetPolicies.Add(row);
        }
        row.Revision = checked(row.Revision + 1);
        row.SourceKind = approval.Source.Kind;
        row.AgentId = approval.Source.AgentId;
        row.Protocol = approval.Protocol;
        row.Host = approval.Host;
        row.Port = approval.Port;
        row.ApprovalJson = JsonSerializer.Serialize(approval, SensorJsonContext.Default.SensorTargetApproval);
        Audit(tenantId, policyId, row.Revision, "sensor.policy.save", authority, timeProvider.GetUtcNow());
        await SaveAsync(ct).ConfigureAwait(false);
        await transaction.CommitAsync(ct).ConfigureAwait(false);
        return Policy(row);
    }

    public async Task DeletePolicyAsync(int tenantId, Guid policyId, long expectedRevision, SensorAuthority authority,
        CancellationToken ct)
    {
        RequireTenant(tenantId);
        await using var transaction = await db.Database.BeginTransactionAsync(ct).ConfigureAwait(false);
        await LockTenantAsync(tenantId, ct).ConfigureAwait(false);
        var row = await Policies(tenantId).AsTracking().SingleOrDefaultAsync(item => item.PolicyId == policyId, ct).ConfigureAwait(false)
            ?? throw NotFound();
        RequireRevision(row.Revision, expectedRevision);
        db.SensorTargetPolicies.Remove(row);
        Audit(tenantId, policyId, row.Revision, "sensor.policy.delete", authority, timeProvider.GetUtcNow());
        await SaveAsync(ct).ConfigureAwait(false);
        await transaction.CommitAsync(ct).ConfigureAwait(false);
    }

    private IQueryable<SensorTargetPolicyRecord> Policies(int tenantId) =>
        db.SensorTargetPolicies.Where(item => item.TenantId == tenantId);

    private static SensorTargetPolicyDefinition Policy(SensorTargetPolicyRecord row) =>
        new(row.PolicyId, row.Revision, JsonSerializer.Deserialize(row.ApprovalJson, SensorJsonContext.Default.SensorTargetApproval)
            ?? throw new InvalidDataException("sensor_policy_definition_empty"));
}
