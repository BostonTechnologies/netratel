using System.Globalization;
using NetRatel.Application.Operations;

namespace NetRatel.Web.Services.OperatorPolicy;

public enum PolicyLimitGroup { Jobs, Commands, Content, Onboarding, Confirmation, Targets }

public sealed record PolicyLimitUnit(string Label, int Scale);
public sealed record PolicyLimitField(string Key, PolicyLimitGroup Group, string Label, string Help,
    Func<McpOperatorConstraints, int?> Read, Func<McpOperatorConstraints, int?, McpOperatorConstraints> Write,
    IReadOnlyList<PolicyLimitUnit> Units, Func<PolicyLimitSelection, bool>? Required = null)
{
    public PolicyLimitUnit ExactUnit(int? value) => Units.First(unit => value.HasValue && value.Value % unit.Scale == 0 || unit.Scale == 1);

    public string Format(int value)
    {
        var unit = Units.First(unit => value >= unit.Scale || unit.Scale == 1);
        if (unit.Scale == 1) return $"{value.ToString(CultureInfo.CurrentCulture)} {unit.Label}".TrimEnd();
        var formatted = ((decimal)value / unit.Scale).ToString("0.##", CultureInfo.CurrentCulture);
        return $"{formatted} {unit.Label} ({value.ToString(CultureInfo.CurrentCulture)} {Units[^1].Label})";
    }
}

public sealed record PolicyLimitSelection(int TenantId, McpOperatorPolicyEffect Effect, McpOperatorOperationFamily Families,
    IReadOnlyList<string>? Operations, string? Operation = null, bool HasParent = false, bool IntegrationBase = false)
{
    public bool AllOperations { get; init; }

    private bool Includes(string tool, string operation)
    {
        if (Effect != McpOperatorPolicyEffect.Allow || McpOperatorOperationCatalog.Find(tool, operation) is not { } descriptor)
            return false;
        if (AllOperations && !HasParent) return true;
        var id = $"{tool}/{operation}";
        return Families.HasFlag(descriptor.OperationFamily) && (Operations is null || Operations.Contains(id)) &&
            (string.IsNullOrEmpty(Operation) || Operation == id);
    }

    internal bool ReviewedJob => TenantId > 0 && Includes("netratel_job_runs", "start");
    internal bool TaskExecution => TenantId > 0 && (Includes("netratel_commands", "execute") ||
        Includes("netratel_scripts", "run") || Includes("netratel_tasks", "create_command") ||
        Includes("netratel_tasks", "run_library_script"));
    internal bool TerminalOpen => TenantId > 0 && Includes("netratel_terminal", "open");
    internal bool BaseOnboarding => IntegrationBase && Effect == McpOperatorPolicyEffect.Allow &&
        Families.HasFlag(McpOperatorOperationFamily.Onboarding);
    internal bool BaseCommandOrOutput => IntegrationBase && Effect == McpOperatorPolicyEffect.Allow &&
        (Families.HasFlag(McpOperatorOperationFamily.TerminalExecute) || Families.HasFlag(McpOperatorOperationFamily.TaskExecution));
}

internal static class OperatorPolicyLimitFields
{
    private static readonly PolicyLimitUnit[] Counts = [new("", 1)];
    private static readonly PolicyLimitUnit[] Duration = [new("h", 3600), new("min", 60), new("s", 1)];
    private static readonly PolicyLimitUnit[] Size = [new("GiB", 1 << 30), new("MiB", 1 << 20), new("KiB", 1 << 10), new("bytes", 1)];

    public static IReadOnlyList<PolicyLimitField> All { get; } =
    [
        new("maxJobTargetCount", PolicyLimitGroup.Jobs, "Maximum nodes per job",
            "Caps the reviewed target set for a single job. The fan-out limit also applies.",
            c => c.MaxJobTargetCount, (c, value) => c with { MaxJobTargetCount = value }, Counts, s => s.ReviewedJob),
        new("maxTaskTargetCount", PolicyLimitGroup.Jobs, "Maximum nodes per task",
            "Caps the target set for an individual task, such as a command or script execution.",
            c => c.MaxTaskTargetCount, (c, value) => c with { MaxTaskTargetCount = value }, Counts, s => s.TaskExecution),
        new("maxFanOut", PolicyLimitGroup.Jobs, "Maximum targets per fan-out operation",
            "Caps an operation that expands to several targets. A reviewed job must fit both the per-job and fan-out limits.",
            c => c.MaxFanOut, (c, value) => c with { MaxFanOut = value }, Counts, s => s.ReviewedJob || s.TaskExecution),
        new("maxConcurrentJobTargets", PolicyLimitGroup.Jobs, "Shared concurrent job target capacity",
            "Unfinished reviewed manual jobs and recurring jobs reserve their target sets against the same policy quota.",
            c => c.MaxConcurrentJobTargets, (c, value) => c with { MaxConcurrentJobTargets = value }, Counts),
        new("maxCommandDurationSeconds", PolicyLimitGroup.Commands, "Maximum command duration",
            "Caps execution time for one command or script, including a scheduled job step.",
            c => c.MaxCommandDurationSeconds, (c, value) => c with { MaxCommandDurationSeconds = value }, Duration,
            s => s.TaskExecution || s.BaseCommandOrOutput),
        new("maxConcurrentCommands", PolicyLimitGroup.Commands, "Concurrent commands",
            "Caps active command and script executions. Reviewed job admissions reserve command slots against the policy quota.",
            c => c.MaxConcurrentCommands, (c, value) => c with { MaxConcurrentCommands = value }, Counts, s => s.TaskExecution || s.ReviewedJob),
        new("maxTerminalIdleSeconds", PolicyLimitGroup.Commands, "Terminal idle timeout",
            "Closes a terminal session after this time without activity.",
            c => c.MaxTerminalIdleSeconds, (c, value) => c with { MaxTerminalIdleSeconds = value }, Duration, s => s.TerminalOpen),
        new("maxTerminalLifetimeSeconds", PolicyLimitGroup.Commands, "Maximum terminal lifetime",
            "Caps the total time a terminal session can stay open.",
            c => c.MaxTerminalLifetimeSeconds, (c, value) => c with { MaxTerminalLifetimeSeconds = value }, Duration, s => s.TerminalOpen),
        new("maxConcurrentTerminalSessions", PolicyLimitGroup.Commands, "Concurrent terminal sessions",
            "Caps sessions open under this policy.",
            c => c.MaxConcurrentTerminalSessions, (c, value) => c with { MaxConcurrentTerminalSessions = value }, Counts, s => s.TerminalOpen),
        new("maxOutputBytes", PolicyLimitGroup.Content, "Maximum output size",
            "Caps retained command, script or terminal output where the operation applies this limit.",
            c => c.MaxOutputBytes, (c, value) => c with { MaxOutputBytes = value }, Size,
            s => s.TaskExecution || s.TerminalOpen || s.BaseCommandOrOutput),
        new("maxArtifactBytes", PolicyLimitGroup.Content, "Maximum artifact size",
            "Caps the bytes allowed for an applicable artifact or file transfer.",
            c => c.MaxArtifactBytes, (c, value) => c with { MaxArtifactBytes = value }, Size),
        new("maxScriptBytes", PolicyLimitGroup.Content, "Maximum script size",
            "Caps script content size where the operation applies this limit.",
            c => c.MaxScriptBytes, (c, value) => c with { MaxScriptBytes = value }, Size),
        new("maxOnboardingCodeLifetimeSeconds", PolicyLimitGroup.Onboarding, "Onboarding code lifetime",
            "Caps how long a new client enrollment code is valid. Enrollment also applies its own limits.",
            c => c.MaxOnboardingCodeLifetimeSeconds, (c, value) => c with { MaxOnboardingCodeLifetimeSeconds = value }, Duration, s => s.BaseOnboarding),
        new("maxOnboardingCodeUses", PolicyLimitGroup.Onboarding, "Maximum onboarding code uses",
            "Caps successful enrollments using one new code.",
            c => c.MaxOnboardingCodeUses, (c, value) => c with { MaxOnboardingCodeUses = value }, Counts, s => s.BaseOnboarding)
    ];

    public static string Unset(PolicyLimitField field, PolicyLimitSelection? selection)
    {
        var required = selection is not null && field.Required?.Invoke(selection) == true;
        if (selection?.HasParent == true) return required ? "Check the required bound in the parent policy" : "Parent constraints apply";
        return required ? "Required bound missing" : "No additional bound configured";
    }

    public static string Label(string key) => All.FirstOrDefault(field => field.Key == key)?.Label ?? key switch
    {
        "requiredConfirmationClass" => "Required confirmation",
        "destructiveOperationsAllowed" => "Destructive operations",
        "allowActiveTenantDeletion" => "Active tenant deletion",
        "allowedTargetClassifications" => "Allowed target classifications",
        "workingDirectories" => "Exact working directories",
        "allowedShells" => "Allowed shells",
        "readRoots" => "Read roots",
        "writeRoots" => "Write roots",
        "unrestricted" => "Unrestricted policy limits",
        "allOperations" => "Follow current operation catalogue",
        "fullPermissionCatalog" => "Full permission catalogue",
        "permissionCatalogSnapshot" => "Permission catalogue snapshot",
        _ => key
    };

    public static string Flag(bool? value, string defaultText) => value switch
    {
        true => "Explicit allow",
        false => "Explicit deny",
        null => defaultText
    };

    public static string Confirmation(McpOperatorConfirmationClass? value) => value switch
    {
        null => "Operation default",
        McpOperatorConfirmationClass.None => "No additional confirmation",
        McpOperatorConfirmationClass.StandardMutation => "Standard change",
        McpOperatorConfirmationClass.RemoteExecution => "Remote execution",
        McpOperatorConfirmationClass.FleetWide => "Fleet-wide operation",
        McpOperatorConfirmationClass.CredentialIssuance => "Credential issuance",
        McpOperatorConfirmationClass.PolicyAdministration => "Policy administration",
        _ => value.ToString()!
    };

    public static string Classification(McpOperatorTargetClassification value) => value switch
    {
        McpOperatorTargetClassification.DedicatedQa => "Dedicated QA",
        McpOperatorTargetClassification.DevelopmentSafe => "Development-safe",
        McpOperatorTargetClassification.ManagedStandard => "Managed standard",
        McpOperatorTargetClassification.CriticalInfrastructure => "Critical infrastructure",
        _ => value.ToString()
    };
}
