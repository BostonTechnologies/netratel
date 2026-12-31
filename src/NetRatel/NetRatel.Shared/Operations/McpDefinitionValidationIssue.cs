namespace NetRatel.Shared.Operations;

/// <summary>Public validation details are limited to fixed fields, codes and remediation.</summary>
public sealed record McpDefinitionValidationIssue(string Code, string Field, string Remediation)
{
    public static McpDefinitionValidationIssue? FromCode(string? code) => code switch
    {
        "script_name_invalid" => new(code, "name", "Supply a script name from 1 to 120 characters without control characters."),
        "script_description_invalid" => new(code, "description", "Use at most 512 characters without control characters."),
        "script_folder_invalid" => new(code, "folderPath", "Choose a valid library folder without relative path segments."),
        "script_shell_invalid" => new(code, "shellType", "Choose sh, bash, powershell or pwsh."),
        "script_source_type_invalid" => new(code, "scriptType", "Choose a supported script library type."),
        "script_shell_not_allowed" => new(code, "shellType", "Choose a shell allowed by the selected target policy."),
        "script_content_invalid" => new(code, "content", "Use non-empty UTF-8 text within the script size limit. Use named secret references for sensitive values."),
        "script_hash_mismatch" => new(code, "contentHash", "Calculate SHA-256 over the exact UTF-8 source bytes and send the 64 hexadecimal digits."),
        "script_timeout_invalid" => new(code, "timeoutSeconds", "Set a positive timeout within the selected target policy and the 3600-second limit."),
        "script_working_directory_invalid" => new(code, "workingDirectory", "Choose a working directory allowed by the selected target policy."),
        "script_parameters_invalid" => new(code, "parameters", "Use unique parameter names and supported types. Secret references require a name without an inline value."),
        "script_side_effects_invalid" => new(code, "declaredSideEffects", "Declare at least one supported side effect. Numeric value 1 denotes read-only."),
        "script_manifest_invalid" => new(code, "manifestJson", "Supply a JSON object within the manifest size limit."),
        "script_policy_size_required" => new(code, "policy.maxScriptBytes", "Use a reviewed script policy that defines a positive script byte limit."),
        "script_policy_duration_required" => new(code, "policy.maxCommandDurationSeconds", "Use a reviewed script policy that defines a positive command duration limit."),
        "job_parameter_name_invalid" => new(code, "parameter.name", "Use a non-blank name of at most 96 characters without control characters."),
        "job_parameter_type_invalid" => new(code, "parameter.type", "Choose string, int, bool, json, select or secret."),
        "job_parameter_options_invalid" => new(code, "parameter.optionsJson", "For select, supply a JSON array of non-blank choices."),
        "job_parameter_default_invalid" => new(code, "parameter.default", "Use a default matching the parameter type and any configured choices, or omit the default."),
        "job_parameter_reference_invalid" => new(code, "parameter.defaultSecretReference", "Use a reference only for a secret parameter without an inline default or a clear request."),
        "job_name_invalid" => new(code, "job.name", "Supply a job name from 1 to 120 characters without control characters."),
        "job_folder_invalid" => new(code, "job.folderPath", "Choose a folder within the current tenant namespace."),
        "job_description_invalid" => new(code, "job.description", "Use at most 512 characters without control characters."),
        "target_runtime_client_id_invalid" => new(code, "runtimeTarget.values", "Use a stable, non-empty client UUID for each ClientId value."),
        "target_runtime_required" => new(code, "runtimeTarget.values", "Supply literal target values matching the declared runtime input."),
        "target_runtime_cardinality" => new(code, "runtimeTarget.values", "Supply exactly one value for the declared runtime target."),
        "target_filter_required" => new(code, "target.filter", "Supply a non-empty node filter. Use all: true only to select all authorized nodes."),
        "job_target_invalid" => new(code, "job.target", "Supply exactly one supported target source and its matching selector fields."),
        "job_execution_policy_invalid" => new(code, "job.executionPolicy", "Use a supported failure policy and a thread count from 1 to 100. Set saved execution accounts through the job editor."),
        "job_options_invalid" => new(code, "job.optionsJson", "Supply a JSON object of at most 8192 UTF-8 bytes without sensitive options."),
        "job_policy_target_count_required" => new(code, "policy.maxJobTargetCount", "Use a reviewed job policy that defines a positive maximum job target count."),
        "job_policy_fan_out_required" => new(code, "policy.maxFanOut", "Use a reviewed job policy that defines a positive fan-out limit."),
        _ => null
    };
}
