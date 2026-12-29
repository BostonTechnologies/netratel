using System.Collections.Immutable;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using NetRatel.Shared.Contracts.Monitoring;
using NetRatel.Shared.Contracts.Sensors;
using NetRatel.Shared.Sensors;

namespace NetRatel.Infrastructure.Persistence;

public enum SensorStoreFailure { NotFound, Conflict, Capacity }

public sealed class SensorStoreException(SensorStoreFailure failure, string code) : Exception(code)
{
    public SensorStoreFailure Failure { get; } = failure;
    public string Code { get; } = code;
}

public sealed record SensorAuthority(string PrincipalId, string? IntegrationCredentialId, string? DelegatedPolicyJson = null);

public sealed partial class SensorStore(OrchestratorDbContext db, TimeProvider timeProvider,
    MonitoringStore? monitoring = null, ILogger<SensorStore>? logger = null)
{
    private const int TenantMutationLock = 0x53454e53;

    public async Task<SensorDefinition> GetAsync(int tenantId, Guid sensorId, CancellationToken ct) =>
        Definition(await GetRecordAsync(tenantId, sensorId, false, ct).ConfigureAwait(false));

    public async Task<SensorDefinition> GetDetailsAsync(int tenantId, Guid sensorId, CancellationToken ct)
    {
        var definition = await GetAsync(tenantId, sensorId, ct).ConfigureAwait(false);
        if (definition.Settings.Source.AgentId is not { } agentId) return definition;

        var clientName = await db.ClientNames(tenantId).Where(agent => agent.AgentId == agentId)
            .Select(agent => agent.FriendlyName ?? agent.Name ?? agent.HostName).SingleOrDefaultAsync(ct).ConfigureAwait(false);
        return definition with { ClientName = clientName };
    }

    public async Task<SensorDefinition> CreateAsync(int tenantId, SensorSettings settings, SensorAuthority authority,
        CancellationToken ct)
    {
        RequireTenant(tenantId);
        settings = SensorValidation.Normalize(settings);
        await using var transaction = await db.Database.BeginTransactionAsync(ct).ConfigureAwait(false);
        await LockTenantAsync(tenantId, ct).ConfigureAwait(false);
        var count = await ActiveDefinitions(tenantId).CountAsync(ct).ConfigureAwait(false);
        if (count >= SensorLimits.MaximumSensorsPerTenant)
            throw new SensorStoreException(SensorStoreFailure.Capacity, "sensor_capacity_exceeded");
        var now = await ScheduleTimeAsync(ct).ConfigureAwait(false);
        var row = new SensorDefinitionRecord { TenantId = tenantId, SensorId = Guid.NewGuid(), CreatedAtUtc = now };
        ApplySettings(row, settings, now);
        Bind(row, authority);
        db.Sensors.Add(row);
        Audit(tenantId, row.SensorId, row.Revision, "sensor.create", authority, now, row.Enabled);
        await SaveAsync(ct).ConfigureAwait(false);
        await transaction.CommitAsync(ct).ConfigureAwait(false);
        return Definition(row);
    }

    public async Task<SensorDefinition> UpdateAsync(int tenantId, Guid sensorId, SensorWrite write,
        SensorAuthority authority, CancellationToken ct)
    {
        var settings = SensorValidation.Normalize(write.Settings);
        await using var transaction = await db.Database.BeginTransactionAsync(ct).ConfigureAwait(false);
        var row = await GetRecordAsync(tenantId, sensorId, true, ct).ConfigureAwait(false);
        RequireRevision(row.Revision, write.ExpectedRevision);
        var now = await ScheduleTimeAsync(ct).ConfigureAwait(false);
        if (monitoring is not null)
            await monitoring.StageSensorChangeAsync(db, row, MonitoringClosureDisposition.ConfigurationChanged,
                "sensor configuration changed", ct, settings).ConfigureAwait(false);
        ApplySettings(row, settings, now);
        Audit(tenantId, sensorId, row.Revision, "sensor.update", authority, now, row.Enabled);
        await SaveAsync(ct).ConfigureAwait(false);
        await transaction.CommitAsync(ct).ConfigureAwait(false);
        return Definition(row);
    }

    public async Task<SensorDefinition> SetEnabledAsync(int tenantId, Guid sensorId, long expectedRevision, bool enabled,
        SensorAuthority authority, CancellationToken ct)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(ct).ConfigureAwait(false);
        var row = await GetRecordAsync(tenantId, sensorId, true, ct).ConfigureAwait(false);
        RequireRevision(row.Revision, expectedRevision);
        if (row.Enabled == enabled) return Definition(row);
        var now = await ScheduleTimeAsync(ct).ConfigureAwait(false);
        var settings = Settings(row) with { Enabled = enabled };
        if (!enabled && monitoring is not null)
            await monitoring.StageSensorChangeAsync(db, row, MonitoringClosureDisposition.RuleDisabled, "sensor paused", ct)
                .ConfigureAwait(false);
        ApplySettings(row, settings, now);
        Audit(tenantId, sensorId, row.Revision, enabled ? "sensor.resume" : "sensor.pause", authority, now, row.Enabled);
        await SaveAsync(ct).ConfigureAwait(false);
        await transaction.CommitAsync(ct).ConfigureAwait(false);
        return Definition(row);
    }

    // Original definitions used one owner for both purposes. Null Flow columns retain
    // that contract until a reviewed probe transfer requires independent owners.
    internal static SensorAuthority FlowOwner(SensorDefinitionRecord row) => row.FlowPrincipalId is { } principal
        ? new(principal, row.FlowCredentialId) : new(row.PrincipalId, row.IntegrationCredentialId);

    public async Task<(SensorDefinition Definition, SensorAuthority Execution, SensorAuthority Flow)> GetBindingsAsync(
        int tenantId, Guid sensorId, CancellationToken ct)
    {
        var row = await GetRecordAsync(tenantId, sensorId, false, ct).ConfigureAwait(false);
        return (Definition(row), new(row.PrincipalId, row.IntegrationCredentialId, row.DelegatedPolicyJson), FlowOwner(row));
    }

    public async Task<SensorDefinition> RebindAsync(int tenantId, Guid sensorId, long expectedRevision,
        SensorAuthority authority, bool transferFlow, CancellationToken ct)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(ct).ConfigureAwait(false);
        var row = await GetRecordAsync(tenantId, sensorId, true, ct).ConfigureAwait(false);
        RequireRevision(row.Revision, expectedRevision);
        var now = await ScheduleTimeAsync(ct).ConfigureAwait(false);
        var settings = Settings(row);
        if (monitoring is not null)
            await monitoring.StageSensorChangeAsync(db, row, MonitoringClosureDisposition.ConfigurationChanged,
                "sensor execution authority changed", ct, settings).ConfigureAwait(false);
        var flow = FlowOwner(row);
        ApplySettings(row, settings, now);
        Bind(row, authority);
        if (transferFlow)
        {
            row.FlowPrincipalId = null;
            row.FlowCredentialId = null;
        }
        else if (settings.Conditions.Any(condition => condition.PublishedFlowVersionId is not null))
        {
            row.FlowPrincipalId = flow.PrincipalId;
            row.FlowCredentialId = flow.IntegrationCredentialId;
        }
        Audit(tenantId, sensorId, row.Revision, transferFlow ? "sensor.rebind_with_flow" : "sensor.rebind",
            authority, now, row.Enabled);
        await SaveAsync(ct).ConfigureAwait(false);
        await transaction.CommitAsync(ct).ConfigureAwait(false);
        return Definition(row);
    }

    public async Task RetireAsync(int tenantId, Guid sensorId, long expectedRevision, SensorAuthority authority,
        CancellationToken ct)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(ct).ConfigureAwait(false);
        var row = await GetRecordAsync(tenantId, sensorId, true, ct).ConfigureAwait(false);
        RequireRevision(row.Revision, expectedRevision);
        var now = timeProvider.GetUtcNow();
        if (monitoring is not null)
            await monitoring.StageSensorChangeAsync(db, row, MonitoringClosureDisposition.TargetRemoved, "sensor retired", ct)
                .ConfigureAwait(false);
        row.Revision = checked(row.Revision + 1);
        row.RetiredAtUtc = row.UpdatedAtUtc = now;
        row.Enabled = false;
        row.NextSlotUtc = row.ManualRequestedAtUtc = null;
        row.SettingsJson = "{}";
        Audit(tenantId, sensorId, row.Revision, "sensor.delete", authority, now, row.Enabled);
        await SaveAsync(ct).ConfigureAwait(false);
        await transaction.CommitAsync(ct).ConfigureAwait(false);
    }

    private IQueryable<SensorDefinitionRecord> ActiveDefinitions(int tenantId) =>
        db.Sensors.Where(row => row.TenantId == tenantId && row.RetiredAtUtc == null);

    private async Task<SensorDefinitionRecord> GetRecordAsync(int tenantId, Guid sensorId, bool tracking,
        CancellationToken ct)
    {
        RequireTenant(tenantId);
        if (tracking)
        {
            var locked = await LockSensorAsync(tenantId, sensorId, ct).ConfigureAwait(false);
            return locked is { RetiredAtUtc: null } ? locked : throw NotFound();
        }
        var query = ActiveDefinitions(tenantId).Where(row => row.SensorId == sensorId);
        var row = await query.AsNoTracking().SingleOrDefaultAsync(ct).ConfigureAwait(false);
        return row ?? throw NotFound();
    }

    internal static SensorDefinition Definition(SensorDefinitionRecord row) =>
        new(row.TenantId, row.SensorId, row.Revision, row.SchemaVersion, Settings(row), row.TargetLabel,
            row.CreatedAtUtc, row.UpdatedAtUtc);

    internal static SensorSettings Settings(SensorDefinitionRecord row)
    {
        if (row.SchemaVersion != SensorLimits.SchemaVersion) throw new InvalidDataException("sensor_definition_schema_unsupported");
        return JsonSerializer.Deserialize(row.SettingsJson, SensorJsonContext.Default.SensorSettings)
            ?? throw new InvalidDataException("sensor_definition_empty");
    }

    private static void ApplySettings(SensorDefinitionRecord row, SensorSettings settings, DateTimeOffset now)
    {
        var endpoint = SensorValidation.Endpoint(settings.Target);
        row.Revision = checked(row.Revision + 1);
        row.SchemaVersion = SensorLimits.SchemaVersion;
        row.Name = settings.Name;
        row.Enabled = settings.Enabled;
        row.NextSlotUtc = settings.Enabled ? FirstSlot(row.SensorId, settings, now) : null;
        row.ManualRequestedAtUtc = null;
        row.Kind = endpoint.Kind;
        row.SourceKind = settings.Source.Kind;
        row.AgentId = settings.Source.AgentId;
        row.TargetLabel = endpoint.Label;
        row.Tags = settings.Tags.ToArray();
        row.SettingsJson = JsonSerializer.Serialize(settings, SensorJsonContext.Default.SensorSettings);
        row.UpdatedAtUtc = now;
    }

    private static void Bind(SensorDefinitionRecord row, SensorAuthority authority)
    {
        row.PrincipalId = authority.PrincipalId;
        row.IntegrationCredentialId = authority.IntegrationCredentialId;
        row.DelegatedPolicyJson = authority.DelegatedPolicyJson;
    }

    private Task LockTenantAsync(int tenantId, CancellationToken ct) =>
        db.Database.ExecuteSqlInterpolatedAsync($"SELECT pg_advisory_xact_lock({TenantMutationLock}, {tenantId})", ct);

    private void Audit(int tenantId, Guid resourceId, long revision, string operation, SensorAuthority authority, DateTimeOffset now,
        bool? enabled = null)
    {
        if (authority.PrincipalId is not { Length: > 0 and <= 256 } || authority.IntegrationCredentialId?.Length > 128)
            throw new SensorValidationException("sensor_invalid_authority");
        db.SensorAudits.Add(new()
        {
            AuditId = Guid.NewGuid(), TenantId = tenantId, ResourceId = resourceId, Revision = revision,
            Operation = operation, PrincipalId = authority.PrincipalId, OccurredAtUtc = now, Enabled = enabled
        });
    }

    private async Task SaveAsync(CancellationToken ct)
    {
        try { await db.SaveChangesAsync(ct).ConfigureAwait(false); }
        catch (DbUpdateConcurrencyException) { throw Conflict(); }
    }

    private static SensorStoreException NotFound() => new(SensorStoreFailure.NotFound, "sensor_not_found");
    private static SensorStoreException Conflict() => new(SensorStoreFailure.Conflict, "sensor_revision_conflict");

    private static void RequireRevision(long revision, long expectedRevision)
    {
        if (revision != expectedRevision) throw Conflict();
    }

    private static void RequireTenant(int tenantId)
    {
        if (tenantId <= 0) throw new SensorValidationException("sensor_invalid_tenant");
    }

    private static SensorProbeResult? ReadResult(string? json) =>
        json is null ? null : JsonSerializer.Deserialize(json, SensorJsonContext.Default.SensorProbeResult);
}
