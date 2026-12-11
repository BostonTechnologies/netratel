using System.Security.Claims;
using NetRatel.Application.Jobs;
using NetRatel.Infrastructure.Identity.Authorization;
using NetRatel.Infrastructure.Persistence;
using NetRatel.Infrastructure.Services;
using NetRatel.Shared.Contracts.Jobs;
using NetRatel.Shared.Security;

namespace NetRatel.API.Services.Jobs;

public sealed class JobScheduleConfiguration(JobScheduleCron cron, JobScheduleClock clock,
    IEffectiveAccessService access, OrchestratorDbContext db, IJobDefinitionService definitions,
    JobAggregateOrchestrator? aggregates = null, IJobExecutionSnapshotCapture? snapshots = null)
{
    internal async Task<JobScheduleDto?> UpdateScheduleAsync(ulong jobId, int tenantId, ClaimsPrincipal actor,
        JobScheduleDto? request, bool activate, bool reauthorize, long? expectedRevision, CancellationToken ct, JobScheduleMcpBinding? mcp = null)
    {
        await using var transaction = await JobDefinitionMutationFence.BeginAsync(db, ct);
        if (!await JobDefinitionMutationFence.LockActiveAsync(db, checked((long)jobId), ct)) return null;
        var job = await definitions.GetAsync(jobId, ct);
        if (job?.TenantId != tenantId || !await access.AuthorizeAsync(actor, NetRatelPermissions.JobManagement, tenantId, ct))
            return null;
        if (expectedRevision.HasValue && expectedRevision != (job.ScheduleState?.Revision ?? 0))
            throw new JobScheduleRevisionException();

        var change = await PrepareAsync(job, request, activate, reauthorize, tenantId, actor,
            job.OptionsJson ?? "{}", ct, mcp);
        if (change.State is not null)
            job = await definitions.UpdateAsync(new UpdateJobDefinitionCommand(jobId, null, null, null, null, null, change.OptionsJson)
                { ScheduleState = change.State }, ct);
        if (transaction is not null) await transaction.CommitAsync(ct);
        return job is null ? null : JobSchedulePolicy.FromJob(job)?.ToDto(job.ScheduleState);
    }

    internal async Task<JobScheduleChange> PrepareAsync(JobDefinitionInfo? current, JobScheduleDto? request,
        bool activate, bool reauthorize, int? tenantId, ClaimsPrincipal actor, string optionsJson, CancellationToken ct, JobScheduleMcpBinding? mcp = null)
    {
        var tenantChanged = current is not null && current.TenantId != tenantId;
        if (request is null && !activate && !reauthorize && !tenantChanged)
            return new(optionsJson, null);

        var saved = current is null ? null : JobSchedulePolicy.FromJob(current);
        var candidate = request is null ? saved : JobSchedulePolicy.FromInput(request, saved);
        if (candidate is null)
        {
            if (activate || reauthorize)
                throw new JobScheduleValidationException("cronExpression", "Save a schedule definition before activating it.");
            return new(optionsJson, null);
        }

        if (activate && !candidate.Enabled)
            throw new JobScheduleValidationException("enabled", "Enable the schedule before activating it.");
        if (reauthorize && !candidate.Enabled)
            throw new JobScheduleValidationException("enabled", "Enable the schedule before reauthorizing it.");

        var now = await clock.GetUtcNowAsync(ct);
        ValidatedJobSchedule? validated = null;
        if (candidate.Enabled || request?.CronExpression is not null || request?.TimeOfDay is not null ||
            request?.DaysOfWeek is not null)
        {
            validated = cron.Validate(candidate, now);
            candidate = validated.Policy;
        }

        if (validated is null && request?.TimeZoneId is not null)
            _ = JobScheduleCron.ResolveZone(candidate.TimeZoneId);

        if (!candidate.Enabled && saved is not null)
            candidate = saved with { Enabled = false };

        var previous = saved?.ToDto(current?.ScheduleState).Activation ?? JobScheduleActivation.None;
        if (saved == candidate && (!activate || previous == JobScheduleActivation.Active) && !reauthorize && !tenantChanged)
            return new(optionsJson, null);

        var revision = checked((current?.ScheduleState?.Revision ?? 0) + 1);
        optionsJson = JobSchedulePolicy.MergeOptionsJson(optionsJson, candidate);

        var unconfigured = saved is null || !saved.Enabled && saved.CronExpression is null;
        var definitionChanged = request is not null && saved != candidate;
        // Bind an enabled schedule to its execution identity. A disable uses the
        // current actor and preserves the saved identity for later reauthorization.
        var (configuredOptions, authority) = candidate.Enabled
            ? ResolveEnabledConfiguration(current?.OptionsJson, optionsJson, tenantId, actor, unconfigured, definitionChanged, reauthorize, mcp)
            : (optionsJson, actor);
        if (!await access.AuthorizeAsync(authority, NetRatelPermissions.JobManagement, tenantId, ct))
            throw new JobScheduleValidationException("authority", "The schedule needs current job management authority.");
        var activation = !candidate.Enabled ? JobScheduleActivation.Disabled :
            previous == JobScheduleActivation.PendingActivation && !activate
                ? JobScheduleActivation.PendingActivation : JobScheduleActivation.Active;
        if (candidate.Enabled && JobScheduleAuthority.ReadMcpBinding(configuredOptions) is { } binding)
        {
            if (current is null || snapshots is null || aggregates is null)
                throw new JobScheduleMcpDenial("schedule_review_unavailable", "jobId", "Save the tenant job before authorizing its schedule.");
            var snapshot = await snapshots.CaptureAsync(current.Id, tenantId!.Value, ct);
            var bindCurrent = mcp is not null && (reauthorize || unconfigured && JobScheduleAuthority.Read(current.OptionsJson) is null);
            var review = await aggregates.ReviewMcpScheduleAsync(binding, authority, snapshot, bindCurrent, ct);
            if (bindCurrent)
                configuredOptions = JobScheduleAuthority.Capture(configuredOptions, authority, binding with { ExecutionDigest = review.Digest });
        }
        if (activation == JobScheduleActivation.Active && (previous != JobScheduleActivation.Active || reauthorize) && snapshots is not null)
        {
            var sources = current is null ? [] : (await snapshots.CaptureAsync(current.Id, tenantId!.Value, ct)).Scripts;
            configuredOptions = JobScheduleSourcePin.Bind(configuredOptions, sources);
        }
        var due = activation == JobScheduleActivation.Active ? validated!.NextAfter(await clock.GetUtcNowAsync(ct)) : null;
        return new(configuredOptions, new(revision, activation, due));
    }

    private static (string OptionsJson, ClaimsPrincipal Principal) ResolveEnabledConfiguration(string? storedOptions,
        string optionsJson, int? tenantId, ClaimsPrincipal actor, bool unconfigured, bool definitionChanged,
        bool reauthorize, JobScheduleMcpBinding? mcp)
    {
        if (tenantId is not > 0)
            throw new JobScheduleValidationException("enabled", "Select a tenant before enabling a schedule.");

        var authority = JobScheduleAuthority.Read(storedOptions);
        if (mcp is not null && !reauthorize && authority is not null &&
            (!JobScheduleAuthority.Matches(authority, actor) || JobScheduleAuthority.ReadMcpBinding(storedOptions) is null))
            throw new JobScheduleValidationException("authority", "Explicitly reauthorize the schedule to bind it to the current MCP policy.");

        if (reauthorize || authority is null && unconfigured)
        {
            optionsJson = JobScheduleAuthority.Capture(optionsJson, actor, mcp);
            authority = JobScheduleAuthority.Read(optionsJson);
        }
        else if (definitionChanged && authority is not null && !JobScheduleAuthority.Matches(authority, actor))
            throw new JobScheduleValidationException("authority", "Explicitly reauthorize the schedule to change its configuration with your current identity.");

        if (authority is null)
            throw new JobScheduleValidationException("authority", "The schedule needs reauthorization by a current job operator.");
        return (optionsJson, authority);
    }
}

internal sealed record JobScheduleChange(string OptionsJson, JobDefinitionScheduleState? State);

internal sealed class JobScheduleRevisionException() : Exception("The schedule changed. Reload it before applying this update.");
