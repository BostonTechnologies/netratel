using System.Text;
using System.Text.Json;
using NetRatel.Application.Jobs;
using NetRatel.Application.Operations;
using NetRatel.Shared.Contracts.Execution;
using NetRatel.Shared.Contracts.FileSystem;
using NetRatel.Shared.Contracts.Tasks;

namespace NetRatel.API.Services.Jobs;

internal static class McpScheduledJobLimits
{
    public static ReviewedJobNodeLimits? ForNode(PinnedJobExecutionSnapshot? snapshot, Guid? agentId)
    {
        if (snapshot?.ReviewedLimits is not { } limits) return null;
        return limits.SingleOrDefault(node => node.AgentId == agentId) ??
            throw new JobScheduleMcpDenial("schedule_target_denied", "targets", "Review the exact client execution grant.");
    }

    public static int? MaximumOutputBytes(ReviewedJobNodeLimits? limits) =>
        limits?.Policies.Select(policy => policy.MaxOutputBytes).Min();

    public static JobExecutionRuntimePolicy ApplyTimeout(JobExecutionRuntimePolicy runtime, ReviewedJobNodeLimits? limits)
    {
        if (limits?.Policies.Select(policy => policy.MaxCommandDurationSeconds).Min() is not { } maximum)
            return runtime;
        var hard = Math.Min(runtime.HardTimeoutSeconds, maximum);
        var expected = Math.Min(runtime.ExpectedRuntimeSeconds, hard);
        return new(expected, Math.Min(runtime.GraceSeconds, hard - expected), hard);
    }

    public static JobGatewayTaskInvocation Apply(JobGatewayTaskInvocation invocation, ReviewedJobNodeLimits limits)
    {
        if (!invocation.Success) return invocation;
        if (invocation.TaskType != TaskKinds.ExecLibraryScript ||
            JsonSerializer.Deserialize<ExecLibraryScriptPayload>(invocation.PayloadJson!, JobTaskBridge.DeserializeOptions) is not
                { ScriptContent: not null, OutputPolicy: not null } payload)
            throw new JobScheduleMcpDenial("schedule_step_unsupported", "steps", "Use a reviewed library-script step.", 422);

        var shells = PossibleShells(payload, limits.Windows);
        var directory = payload.WorkingDirectory;
        if (directory is null && limits.Policies.Any(policy => policy.WorkingDirectories is { Count: > 0 }))
            directory = limits.Windows ? @"C:\Windows\Temp" : "/tmp";
        var sourceBytes = Encoding.UTF8.GetByteCount(payload.ScriptContent);
        foreach (var policy in limits.Policies)
        {
            if (shells.Length == 0 || policy.AllowedShells is { Count: > 0 } allowed && !shells.All(allowed.AllowsShell))
                throw new JobScheduleMcpDenial("schedule_shell_denied", "allowedShells",
                    "Use a job step whose executor is permitted by each selected policy.", 422);
            if (policy.WorkingDirectories is { Count: > 0 } folders &&
                (!RemoteFilePath.TryNormalizeDirectory(directory, out var normalized) || !folders.AllowsWorkingDirectory(normalized)))
                throw new JobScheduleMcpDenial("schedule_working_directory_denied", "workingDirectories",
                    "Set an absolute working directory allowed on the target, then review the job.", 422);
            if (policy.MaxScriptBytes is { } bytes && sourceBytes > bytes)
                throw new JobScheduleMcpDenial("schedule_script_too_large", "maxScriptBytes",
                    "Review a script that fits the policy's UTF-8 size limit.", 422);
        }
        payload.WorkingDirectory = directory;
        payload.OutputPolicy = payload.OutputPolicy with { MaximumOutputBytes = MaximumOutputBytes(limits) };
        return invocation with { PayloadJson = JsonSerializer.Serialize(payload), OutputPolicy = payload.OutputPolicy };
    }

    private static string[] PossibleShells(ExecLibraryScriptPayload payload, bool windows) => payload.Preferred switch
    {
        ShellExecutor.Bash => ["bash"],
        ShellExecutor.WindowsPowerShell => ["powershell"],
        ShellExecutor.Pwsh => ["pwsh"],
        ShellExecutor.Auto when payload.ScriptType == ScriptType.Bash => ["bash", "sh"],
        ShellExecutor.Auto when payload.ScriptType == ScriptType.PowerShell => windows ? ["powershell", "pwsh"] : ["pwsh"],
        _ => []
    };
}
