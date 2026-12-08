using Microsoft.EntityFrameworkCore;
using NetRatel.API.Services.Jobs;
using NetRatel.Application.Jobs;
using NetRatel.Application.Operations;
using NetRatel.Application.Scripts;
using NetRatel.Infrastructure.Persistence;
using NetRatel.Infrastructure.Services;
using NetRatel.Shared.Contracts.Jobs;

namespace NetRatel.API.Endpoints.Client;

public static partial class McpOperatorJobEndpoints
{
    private static async Task<McpOperatorJobExecutionSnapshot?> CaptureCanonicalExecutionAsync(long jobId,
        McpOperatorDecision decision, IServiceProvider services, CancellationToken ct)
    {
        var capture = services.GetService<IJobExecutionSnapshotCapture>();
        if (jobId <= 0 || capture is null) return null;
        var db = services.GetRequiredService<OrchestratorDbContext>();
        var route = decision.Request;
        if (!await JobEndpoints.CanonicalJobs(db).AnyAsync(job => job.Id == jobId && job.TenantId == route.TenantId, ct))
            return null;

        await using var transaction = await JobDefinitionMutationFence.BeginAsync(db, ct);
        PinnedJobExecutionSnapshot pinned;
        try { pinned = await capture.CaptureAsync((ulong)jobId, route.TenantId, ct); }
        catch (Exception error) when (error is KeyNotFoundException or InvalidOperationException or ArgumentException)
        { throw new McpOperatorAdmissionRejectedException("job_source_unavailable"); }

        var details = pinned.Definition;
        var steps = details.Steps.Where(step => step.Enabled).ToArray();
        if (steps.Length is 0 or > 64 || details.Params.Count > 32 || steps.Any(step => step.Type != JobStepKind.LibraryScript))
            throw new McpOperatorAdmissionRejectedException("job_reviewed_steps_unsupported");
        var ids = pinned.Scripts.Select(source => checked((long)source.Script.Id)).ToArray();
        if (await db.CanonicalScripts(ScriptLibraryQuery.ForTenant(route.TenantId)).CountAsync(source => ids.Contains(source.Id), ct) != ids.Length)
            throw new McpOperatorAdmissionRejectedException("job_source_unavailable");
        if (pinned.SecretDefaults is { Count: > 0 } || details.Params.Any(parameter => parameter.HasProtectedDefault ||
                parameter.ProviderDefault is not null || parameter.Type.Equals("secret", StringComparison.OrdinalIgnoreCase)))
            throw new McpOperatorAdmissionRejectedException("job_provider_input_denied");

        var timeout = Math.Min(JobExecutionRuntimePolicy.FromJob(details.Job).HardTimeoutSeconds,
            decision.EffectiveConstraints!.MaxCommandDurationSeconds ?? int.MaxValue);
        var scripts = pinned.Scripts.Select(source => new McpOperatorScriptExecutionSnapshot(source.Script, source.Parameters,
            source.Script.SourceRevision, source.ContentHash, string.Empty, timeout)).ToArray();
        var inputs = details.Params.Select(parameter => new McpOperatorJobParameter(parameter.Name, parameter.Type,
            parameter.Required, parameter.Description, JobParameterValue.DefaultForRun(parameter.Type, parameter.DefaultValue, parameter.Required),
            JobParameterValue.SelectOptions(parameter.OptionsJson))).ToArray();
        if (transaction is not null) await transaction.CommitAsync(ct);
        return new McpOperatorJobExecutionSnapshot(details, details.Job.DefinitionRevision, route.Principal.Subject,
            route.Principal.ClientId ?? string.Empty, route.McpResource!, route.McpInstance!, route.TargetSetDigest!, inputs, scripts)
        { IsCanonical = true };
    }
}
