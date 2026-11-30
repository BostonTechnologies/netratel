using System.Text.Json;
using System.Text.Json.Nodes;
using NetRatel.Application.Jobs;
using NetRatel.Infrastructure.Services;
using NetRatel.Shared.Contracts.Jobs;

namespace NetRatel.API.Services.Jobs;

internal static class JobInvocationInputs
{
    internal const string Required = "job_input_required";
    internal const string Invalid = "job_input_invalid";

    public static RunJobRequest Resolve(JobDefinitionDetails definition, RunJobRequest request)
    {
        if (definition.Params.Count == 0) return request;

        var inputs = ReadObject(request.InputsJson);
        var target = inputs["input"] as JsonObject ?? inputs;
        var supplied = JobTemplateHelper.ParseInputs(request.InputsJson);
        var changed = false;
        foreach (var parameter in definition.Params)
        {
            var provided = supplied.TryGetValue(parameter.Name, out var value);
            if (!provided && (parameter.HasProtectedDefault || parameter.ProviderDefault is not null ||
                request.ProviderInputs?.Any(binding => binding is not null &&
                    parameter.Name.Equals(binding.ParameterName, StringComparison.OrdinalIgnoreCase)) == true))
                continue;

            var text = provided ? JobTemplateHelper.ConvertValueToString(value) :
                JobParameterValue.DefaultForRun(parameter.Type, parameter.DefaultValue, parameter.Required);
            var error = JobParameterValue.Validate(parameter.Type, text, parameter.Required, parameter.OptionsJson);
            if (error is not null)
                throw new JobTargetValidationException(string.IsNullOrWhiteSpace(text) ? Required : Invalid,
                    $"Job input '{parameter.Name}': {error}");
            if (provided || string.IsNullOrWhiteSpace(text)) continue;

            target[parameter.Name] = parameter.Type.Equals("bool", StringComparison.OrdinalIgnoreCase)
                ? JsonValue.Create(bool.Parse(text)) : JsonValue.Create(text);
            changed = true;
        }
        return changed ? request with { InputsJson = inputs.ToJsonString() } : request;
    }

    public static string WithProtectedBindings(string? json, IReadOnlyList<JobProviderInput> bindings)
    {
        var inputs = ReadObject(json);
        var target = inputs["input"] as JsonObject ?? inputs;
        // Record the input name for history. Only the protected binding can supply its value.
        foreach (var binding in bindings) target[binding.ParameterName] = null;
        return inputs.ToJsonString();
    }

    private static JsonObject ReadObject(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return new();
        try
        {
            return JsonNode.Parse(json) as JsonObject ??
                throw new JobTargetValidationException(Invalid, "Job inputs must be a JSON object.");
        }
        catch (JsonException) { throw new JobTargetValidationException(Invalid, "Job inputs must be valid JSON."); }
    }
}
