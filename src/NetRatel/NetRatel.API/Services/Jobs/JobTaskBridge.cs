using System;
using System.Collections.Generic;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using NetRatel.Shared.Contracts.Execution;
using NetRatel.Shared.Contracts.Jobs;
using NetRatel.Shared.Contracts.Tasks;
using NetRatel.Application.Jobs;
using NetRatel.Application.Scripts;

namespace NetRatel.API.Services.Jobs;

/// <summary>
/// Translates PostgreSQL job-definition steps into fenced gateway task payloads.
/// The gateway authority owns dispatch, lifecycle, and PostgreSQL persistence.
/// </summary>
public sealed class JobTaskBridge
{
    internal static readonly JsonSerializerOptions DeserializeOptions = new(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = true,
        Converters = { new JsonStringEnumConverter<ShellExecutor>(), new JsonStringEnumConverter<ScriptType>() }
    };
    private readonly ILogger<JobTaskBridge> _logger;
    private readonly IScriptService _scripts;

    public JobTaskBridge(
        IScriptService scripts,
        ILogger<JobTaskBridge> logger)
    {
        _scripts = scripts;
        _logger = logger;
    }

    /// <summary>
    /// Builds the exact client execution envelope for the fenced job gateway.
    /// </summary>
    public async Task<JobGatewayTaskInvocation> BuildGatewayInvocationAsync(
        JobRunInfo run,
        JobStepInfo step,
        IReadOnlyDictionary<string, object?> inputs,
        JobExecutionRuntimePolicy runtimePolicy,
        CancellationToken cancellationToken,
        TaskOutputPolicy? outputPolicy = null,
        McpOperatorJobExecutionSnapshot? mcpSnapshot = null)
    {
        McpOperatorScriptExecutionSnapshot? reviewedScript = null;
        if (mcpSnapshot is not null)
        {
            if (mcpSnapshot.Definition.Job.Id != run.JobId || mcpSnapshot.Definition.Job.TenantId != run.TenantId ||
                mcpSnapshot.Definition.Job.AgentId != run.AgentId || step.Type != JobStepKind.LibraryScript ||
                !mcpSnapshot.Definition.Steps.Contains(step))
                return new(false, null, null, "The reviewed job step does not match this run.");
            reviewedScript = mcpSnapshot.Scripts.SingleOrDefault(script => script.Script.Id == step.ScriptId);
            if (reviewedScript is null || (!mcpSnapshot.IsCanonical && string.IsNullOrWhiteSpace(reviewedScript.WorkingDirectory)) || reviewedScript.TimeoutSeconds <= 0 ||
                !string.Equals(ComputeContentHash(reviewedScript.Script.Content), reviewedScript.ContentHash, StringComparison.OrdinalIgnoreCase))
                return new(false, null, null, "The reviewed script snapshot is unavailable or invalid.");
        }
        var build = await TryBuildInvocationAsync(
                run,
                step,
                inputs,
                runtimePolicy,
                cancellationToken: cancellationToken,
                reviewedScript: reviewedScript)
            .ConfigureAwait(false);
        if (build.Success)
        {
            var policy = outputPolicy ?? TaskOutputPolicy.Create([]);
            var secretValues = inputs.Where(x => policy.SecretParameters.Contains(x.Key, StringComparer.OrdinalIgnoreCase))
                .ToDictionary(x => x.Key, x => JobTemplateHelper.ConvertValueToString(x.Value), StringComparer.OrdinalIgnoreCase);
            var references = inputs.Where(x => policy.SecretReferenceParameters.Contains(x.Key, StringComparer.OrdinalIgnoreCase))
                .Select(x => JobTemplateHelper.ConvertValueToString(x.Value)).ToArray();
            if (build.Invocation.TaskType == TaskKinds.ExecLibraryScript)
            {
                var payload = JsonSerializer.Deserialize<ExecLibraryScriptPayload>(build.Invocation.Payload, DeserializeOptions)!;
                var parameters = reviewedScript?.Parameters ?? await _scripts.GetParamsAsync((ulong)payload.ScriptId, cancellationToken);
                var script = reviewedScript?.Script ?? await _scripts.GetExecutionScriptAsync((ulong)payload.ScriptId, run.TenantId, cancellationToken);
                if (script is null || script.SourceRevision != build.Invocation.ScriptRevision ||
                    !string.Equals(ComputeContentHash(script.Content), build.Invocation.ScriptContentHash, StringComparison.Ordinal))
                    return new(false, null, null, "The script source changed while preparing its execution snapshot.");
                var scriptPolicy = TaskOutputPolicy.Create(parameters.Select(p => (p.Name, p.Type)), payload.ScriptId,
                    script.SourceRevision, build.Invocation.ScriptContentHash);
                policy = policy with
                {
                    SecretParameters = policy.SecretParameters.Concat(scriptPolicy.SecretParameters).Distinct(StringComparer.OrdinalIgnoreCase).ToArray(),
                    SecretReferenceParameters = scriptPolicy.SecretReferenceParameters,
                    EnvironmentReferences = policy.EnvironmentReferences.Concat(references).Distinct(StringComparer.Ordinal).ToArray(),
                    ScriptId = scriptPolicy.ScriptId, ScriptRevision = scriptPolicy.ScriptRevision, ScriptContentHash = scriptPolicy.ScriptContentHash
                };
                payload.OutputPolicy = policy;
                payload.OutputSecretValues = secretValues;
                return new(true, build.Invocation.TaskType, JsonSerializer.Serialize(payload), null,
                    build.Invocation.ScriptName, build.Invocation.ScriptType, build.Invocation.CommandLabel, build.Invocation.ScriptContentHash, policy);
            }
            var shell = JsonSerializer.Deserialize<ExecShellCommandPayload>(build.Invocation.Payload, DeserializeOptions)!;
            policy = policy with
            {
                SecretReferenceParameters = [],
                EnvironmentReferences = policy.EnvironmentReferences.Concat(references).Concat(shell.EnvironmentReferences ?? []).Distinct(StringComparer.Ordinal).ToArray()
            };
            shell.OutputPolicy = policy;
            shell.OutputSecretValues = secretValues;
            return new(true, build.Invocation.TaskType, JsonSerializer.Serialize(shell), null,
                build.Invocation.ScriptName, build.Invocation.ScriptType, build.Invocation.CommandLabel, build.Invocation.ScriptContentHash, policy);
        }
        return build.Success
            ? new(true, build.Invocation.TaskType, build.Invocation.Payload, null, build.Invocation.ScriptName, build.Invocation.ScriptType, build.Invocation.CommandLabel, build.Invocation.ScriptContentHash)
            : new(false, null, null, build.Error);
    }

    /// <summary>Uses the existing task translation with only the admitted immutable source set.</summary>
    public async Task<JobGatewayTaskInvocation> BuildPinnedGatewayInvocationAsync(JobRunInfo run, JobStepInfo step,
        IReadOnlyDictionary<string, object?> inputs, JobExecutionRuntimePolicy runtimePolicy,
        PinnedJobExecutionSnapshot snapshot, CancellationToken cancellationToken, TaskOutputPolicy? outputPolicy = null)
    {
        snapshot.Validate(run.TenantId ?? 0);
        if (snapshot.Definition.Job.Id != run.JobId || snapshot.Definition.Job.AgentId != run.AgentId ||
            !snapshot.Definition.Steps.Contains(step))
            return new JobGatewayTaskInvocation(false, null, null, "The pinned job step does not match this run.");
        var limits = McpScheduledJobLimits.ForNode(snapshot, run.AgentId);
        var invocation = await new JobTaskBridge(new PinnedScripts(snapshot.Scripts), _logger)
            .BuildGatewayInvocationAsync(run, step, inputs, McpScheduledJobLimits.ApplyTimeout(runtimePolicy, limits), cancellationToken, outputPolicy);
        return limits is null ? invocation : McpScheduledJobLimits.Apply(invocation, limits);
    }

    private sealed class PinnedScripts(IReadOnlyList<PinnedJobScriptSnapshot> snapshots) : IScriptService
    {
        public Task<ScriptInfo?> GetAsync(ulong scriptId, CancellationToken ct = default)
            => Task.FromResult(snapshots.SingleOrDefault(snapshot => snapshot.Script.Id == scriptId)?.Script);
        public Task<IReadOnlyList<ScriptParamInfo>> GetParamsAsync(ulong scriptId, CancellationToken ct = default)
            => Task.FromResult<IReadOnlyList<ScriptParamInfo>>(snapshots.SingleOrDefault(snapshot => snapshot.Script.Id == scriptId)?.Parameters ?? []);
        public Task<IReadOnlyList<ScriptInfo>> ListAsync(CancellationToken ct = default)
            => Task.FromResult<IReadOnlyList<ScriptInfo>>(snapshots.Select(snapshot => snapshot.Script).ToArray());
        public Task<ScriptInfo> CreateAsync(CreateScriptCommand command, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<ScriptInfo?> UpdateAsync(UpdateScriptCommand command, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<ScriptInfo?> DeleteAsync(ulong scriptId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<ScriptInfo?> ParseManifestAsync(ulong scriptId, string? manifestRaw, CancellationToken ct = default) => throw new NotSupportedException();
    }

    public static bool ResultPayloadHasSuccessfulExitCode(string? resultPayloadJson)
    {
        if (string.IsNullOrWhiteSpace(resultPayloadJson))
        {
            return false;
        }

        try
        {
            using var doc = JsonDocument.Parse(resultPayloadJson);
            return doc.RootElement.ValueKind == JsonValueKind.Object
                && doc.RootElement.TryGetProperty("exitCode", out var exitCode)
                && exitCode.ValueKind == JsonValueKind.Number
                && exitCode.TryGetInt32(out var code)
                && code == 0;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private async Task<(bool Success, TaskInvocation Invocation, string? Error)> TryBuildInvocationAsync(
        JobRunInfo run,
        JobStepInfo step,
        IReadOnlyDictionary<string, object?> inputs,
        JobExecutionRuntimePolicy runtimePolicy,
        CancellationToken cancellationToken,
        McpOperatorScriptExecutionSnapshot? reviewedScript)
    {
        switch (step.Type)
        {
            case JobStepKind.RunCommand:
                {
                    var ok = TryBuildShellInvocation(run, step, inputs, runtimePolicy, out var invocation, out var error);
                    return (ok, invocation, error);
                }

            case JobStepKind.LibraryScript:
                return await TryBuildLibraryScriptInvocationAsync(run, step, inputs, runtimePolicy, cancellationToken, reviewedScript).ConfigureAwait(false);

            default:
                return (false, default, $"Unsupported step type {step.Type}.");
        }
    }

    private ExecShellCommandPayload? TryDeserializeShellPayload(string payloadJson)
    {
        if (string.IsNullOrWhiteSpace(payloadJson))
        {
            return null;
        }

        try
        {
            var payload = JsonSerializer.Deserialize<ExecShellCommandPayload>(payloadJson, DeserializeOptions);
            if (payload is not null && !string.IsNullOrWhiteSpace(payload.Command))
            {
                return payload;
            }
        }
        catch (JsonException)
        {
            _logger.LogDebug("Failed to deserialize shell payload json.");
        }

        return null;
    }

    private ExecLibraryScriptPayload? TryDeserializeLibraryPayload(string payloadJson, out Dictionary<string, string>? parameters)
    {
        parameters = null;

        if (string.IsNullOrWhiteSpace(payloadJson))
        {
            return null;
        }

        try
        {
            var payload = JsonSerializer.Deserialize<ExecLibraryScriptPayload>(payloadJson, DeserializeOptions);
            if (payload is not null)
            {
                parameters = null;
                return payload;
            }
        }
        catch (JsonException)
        {
            _logger.LogDebug("Failed to deserialize library payload json into ExecLibraryScriptPayload.");
        }

        try
        {
            var rawMap = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(payloadJson, DeserializeOptions);
            if (rawMap is not null)
            {
                parameters = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                foreach (var kvp in rawMap)
                {
                    parameters[kvp.Key] = JobTemplateHelper.ConvertValueToString(kvp.Value);
                }
            }
        }
        catch (JsonException)
        {
            _logger.LogDebug("Failed to deserialize library payload json into parameter map.");
        }

        return null;
    }

    private int? ResolveScriptId(JobStepInfo step, ExecLibraryScriptPayload payload, out string? error)
    {
        error = null;

        var candidate = payload.ScriptId;
        if (candidate <= 0 && step.ScriptId.HasValue)
        {
            if (step.ScriptId.Value > int.MaxValue)
            {
                error = "ScriptId exceeds supported range.";
                return null;
            }

            candidate = Convert.ToInt32(step.ScriptId.Value);
        }

        if (candidate <= 0)
        {
            error = "ScriptId is required for LibraryScript steps.";
            return null;
        }

        return candidate;
    }

    private bool TryBuildShellInvocation(
        JobRunInfo run,
        JobStepInfo step,
        IReadOnlyDictionary<string, object?> inputs,
        JobExecutionRuntimePolicy runtimePolicy,
        out TaskInvocation invocation,
        out string? error)
    {
        invocation = default;
        error = null;

        ExecShellCommandPayload? payload = null;
        if (!string.IsNullOrWhiteSpace(step.PayloadJson))
        {
            var resolvedPayload = JobTemplateHelper.ResolvePlaceholders(step.PayloadJson!, inputs) ?? string.Empty;
            payload = TryDeserializeShellPayload(resolvedPayload);

            if (payload is null && !string.IsNullOrWhiteSpace(resolvedPayload))
            {
                if (HasExecutorMetadata(resolvedPayload))
                {
                    error = "The step payload has an invalid executor preference.";
                    return false;
                }
                payload = new ExecShellCommandPayload
                {
                    Command = resolvedPayload
                };
            }
        }

        if (payload is null)
        {
            var resolvedCommand = JobTemplateHelper.ResolvePlaceholders(step.Command, inputs)?.Trim() ?? string.Empty;
            if (string.IsNullOrWhiteSpace(resolvedCommand))
            {
                error = "Command text is required for RunCommand steps.";
                return false;
            }

            payload = new ExecShellCommandPayload
            {
                Command = resolvedCommand
            };
        }

        if (!JobStepExecutor.TryResolve(step.Runner, payload.Preferred, out var executor))
        {
            error = "The step runner and payload executor must specify the same supported engine.";
            return false;
        }
        payload.Preferred = executor;

        try
        {
            payload.Command = JobNodeTemplateContext.ResolveCommand(payload.Command, payload.Preferred, inputs);
            payload.WorkingDirectory = JobNodeTemplateContext.ResolveLiteral(payload.WorkingDirectory, inputs);
        }
        catch (ArgumentException exception)
        {
            error = exception.Message;
            return false;
        }

        if (string.IsNullOrWhiteSpace(payload.Command))
        {
            error = "Command text is required for RunCommand steps.";
            return false;
        }

        payload.TimeoutSeconds = runtimePolicy.HardTimeoutSeconds;

        invocation = new TaskInvocation(TaskKinds.ExecShellCommand, JsonSerializer.Serialize(payload), CommandLabel: $"{payload.Preferred} command");

        _logger.LogDebug(
            "JobRun {RunId} step {Ordinal}: shell dispatch prepared with executor {Executor}.",
            run.Id,
            step.Ordinal,
            payload.Preferred);

        return true;
    }

    private async Task<(bool Success, TaskInvocation Invocation, string? Error)> TryBuildLibraryScriptInvocationAsync(
        JobRunInfo run,
        JobStepInfo step,
        IReadOnlyDictionary<string, object?> inputs,
        JobExecutionRuntimePolicy runtimePolicy,
        CancellationToken cancellationToken,
        McpOperatorScriptExecutionSnapshot? reviewedScript)
    {
        ExecLibraryScriptPayload payload;
        Dictionary<string, string>? payloadParameters = null;
        if (!string.IsNullOrWhiteSpace(step.PayloadJson))
        {
            var resolvedPayload = JobTemplateHelper.ResolvePlaceholders(step.PayloadJson!, inputs) ?? string.Empty;
            var parsed = TryDeserializeLibraryPayload(resolvedPayload, out payloadParameters);
            if (parsed is null && HasExecutorMetadata(resolvedPayload))
                return (false, default, "The library payload has an invalid executor preference.");
            payload = parsed ?? new ExecLibraryScriptPayload();
        }
        else
        {
            payload = new ExecLibraryScriptPayload();
        }

        var scriptId = ResolveScriptId(step, payload, out var idError);
        if (!scriptId.HasValue)
        {
            return (false, default, idError);
        }

        payload.ScriptId = scriptId.Value;
        if (reviewedScript is not null && reviewedScript.Script.Id != (ulong)payload.ScriptId)
            return (false, default, "The job payload cannot select a different reviewed script.");
        var script = reviewedScript?.Script ?? await _scripts.GetExecutionScriptAsync((ulong)payload.ScriptId, run.TenantId, cancellationToken).ConfigureAwait(false);
        if (script is null)
        {
            return (false, default, $"Script {payload.ScriptId} not found.");
        }

        if (!JobStepExecutor.TryResolve(step.Runner, payload.Preferred, out var executor))
            return (false, default, "The step runner and payload executor must specify the same supported engine.");

        if (payload.ScriptType == default)
            payload.ScriptType = Enum.TryParse<ScriptType>(script.ScriptType, true, out var scriptType) ? scriptType : ParseScriptType(step.Runner);

        if (payload.ScriptType == ScriptType.PowerShell && executor is not (ShellExecutor.Auto or ShellExecutor.WindowsPowerShell or ShellExecutor.Pwsh) ||
            payload.ScriptType == ScriptType.Bash && executor is not (ShellExecutor.Auto or ShellExecutor.Bash))
            return (false, default, "The selected executor is incompatible with the library script language.");

        payload.ScriptContent = script.Content;
        payload.Preferred = executor;
        if (reviewedScript is not null)
            payload.WorkingDirectory = string.IsNullOrEmpty(reviewedScript.WorkingDirectory) ? null : reviewedScript.WorkingDirectory;
        _logger.LogInformation(
            "JobRun {RunId} step {Ordinal}: library script snapshot scriptId={ScriptId} scriptType={ScriptType} updated={UpdatedAtUtc} contentHash={ContentHash}",
            run.Id,
            step.Ordinal,
            payload.ScriptId,
            payload.ScriptType,
            script.UpdatedAtUtc,
            ComputeContentHash(script.Content));

        var parameters = BuildLibraryScriptParameters(inputs, payloadParameters, payload.Parameters);
        try
        {
            foreach (var key in parameters.Keys.ToArray())
                parameters[key] = JobNodeTemplateContext.ResolveLiteral(parameters[key], inputs)!;
            payload.WorkingDirectory = JobNodeTemplateContext.ResolveLiteral(payload.WorkingDirectory, inputs);
        }
        catch (ArgumentException exception) { return (false, default, exception.Message); }

        payload.Parameters = parameters.Count > 0 ? parameters : new Dictionary<string, string>();
        payload.TimeoutSeconds = reviewedScript is null
            ? runtimePolicy.HardTimeoutSeconds
            : Math.Min(runtimePolicy.HardTimeoutSeconds, reviewedScript.TimeoutSeconds);

        _logger.LogInformation(
            "Prepared library script dispatch. RunId={RunId} StepOrdinal={StepOrdinal} TaskRequestPending=true InputKeyCount={InputKeyCount} ExecutableParameterKeyCount={ExecutableParameterKeyCount} ExpectedRuntimeSeconds={ExpectedRuntimeSeconds} GraceSeconds={GraceSeconds} HardTimeoutSeconds={HardTimeoutSeconds}",
            run.Id,
            step.Ordinal,
            inputs.Count,
            payload.Parameters.Count,
            runtimePolicy.ExpectedRuntimeSeconds,
            runtimePolicy.GraceSeconds,
            runtimePolicy.HardTimeoutSeconds);

        var invocation = new TaskInvocation(TaskKinds.ExecLibraryScript, JsonSerializer.Serialize(payload), script.Name,
            payload.ScriptType.ToString(), script.Name, ComputeContentHash(script.Content), script.SourceRevision);

        _logger.LogDebug(
            "JobRun {RunId} step {Ordinal}: library dispatch prepared for script {ScriptId} with {ParameterCount} parameters.",
            run.Id,
            step.Ordinal,
            payload.ScriptId,
            payload.Parameters.Count);

        return (true, invocation, null);
    }

    public static Dictionary<string, string> BuildLibraryScriptParameters(
        IReadOnlyDictionary<string, object?> inputs,
        IReadOnlyDictionary<string, string>? payloadParameters,
        IReadOnlyDictionary<string, string>? stepParameters)
    {
        var parameters = ExtractInputs(inputs);
        if (payloadParameters is not null)
        {
            foreach (var kvp in payloadParameters)
            {
                parameters[kvp.Key] = kvp.Value;
            }
        }

        if (stepParameters is not null)
        {
            foreach (var kvp in stepParameters)
            {
                parameters[kvp.Key] = kvp.Value;
            }
        }

        return parameters;
    }

    private static Dictionary<string, string> ExtractInputs(IReadOnlyDictionary<string, object?> inputs)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in inputs)
        {
            if (IsEnvelopeContainerKey(entry.Key) || !IsScalarParameterValue(entry.Value))
            {
                continue;
            }

            result[entry.Key] = JobTemplateHelper.ConvertValueToString(entry.Value);
        }

        return result;
    }

    private static bool IsEnvelopeContainerKey(string key)
        => string.Equals(key, "meta", StringComparison.OrdinalIgnoreCase)
           || string.Equals(key, "input", StringComparison.OrdinalIgnoreCase)
           || string.Equals(key, "expectedRuntimeSeconds", StringComparison.OrdinalIgnoreCase)
           || string.Equals(key, "graceSeconds", StringComparison.OrdinalIgnoreCase)
           || string.Equals(key, "hardTimeoutSeconds", StringComparison.OrdinalIgnoreCase);

    private static bool IsScalarParameterValue(object? value)
    {
        if (value is null)
        {
            return true;
        }

        if (value is JsonElement element)
        {
            return element.ValueKind is JsonValueKind.String
                or JsonValueKind.Number
                or JsonValueKind.True
                or JsonValueKind.False
                or JsonValueKind.Null;
        }

        return value is string
            or bool
            or byte
            or sbyte
            or short
            or ushort
            or int
            or uint
            or long
            or ulong
            or float
            or double
            or decimal
            or DateTime
            or DateTimeOffset
            or Guid;
    }

    private static string ComputeContentHash(string content)
    {
        var bytes = System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(content));
        return Convert.ToHexString(bytes).ToLowerInvariant();
    }

    internal static bool HasExecutorMetadata(string json)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            return document.RootElement.ValueKind == JsonValueKind.Object && document.RootElement.EnumerateObject()
                .Any(property => property.Name.Equals("preferred", StringComparison.OrdinalIgnoreCase));
        }
        catch (JsonException) { return false; }
    }

    private static ScriptType ParseScriptType(string? runner)
    {
        if (string.IsNullOrWhiteSpace(runner))
        {
            return ScriptType.PowerShell;
        }

        var normalized = runner.Trim().ToLowerInvariant();
        return normalized switch
        {
            "powershell" or "pwsh" => ScriptType.PowerShell,
            "bash" => ScriptType.Bash,
            "python" or "py" => ScriptType.Python,
            "javascript" or "js" => ScriptType.JavaScript,
            "typescript" or "ts" => ScriptType.TypeScript,
            "sql" => ScriptType.Sql,
            "json" => ScriptType.Json,
            _ when Enum.TryParse<ScriptType>(runner, true, out var parsed) => parsed,
            _ => ScriptType.PowerShell
        };
    }

    private readonly record struct TaskInvocation(string TaskType, string Payload, string? ScriptName = null, string? ScriptType = null,
        string? CommandLabel = null, string? ScriptContentHash = null, long? ScriptRevision = null);
}

public sealed record JobGatewayTaskInvocation(
    bool Success,
    string? TaskType,
    string? PayloadJson,
    string? Error,
    string? ScriptName = null,
    string? ScriptType = null,
    string? CommandLabel = null,
    string? ScriptContentHash = null,
    TaskOutputPolicy? OutputPolicy = null);
