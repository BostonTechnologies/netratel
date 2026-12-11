using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using NetRatel.Application.Jobs;

namespace NetRatel.API.Services.Jobs;

internal static class JobScheduleSourcePin
{
    private const string Property = "scheduleSourceFingerprint";

    public static string Bind(string optionsJson, IReadOnlyList<PinnedJobScriptSnapshot> scripts)
    {
        var options = JsonNode.Parse(optionsJson)!.AsObject();
        options[Property] = Fingerprint(scripts);
        return options.ToJsonString();
    }

    public static void RequireMatches(PinnedJobExecutionSnapshot snapshot)
    {
        if (snapshot.Definition.Job.OptionsJson is not { } json) return;
        using var options = JsonDocument.Parse(json);
        if (options.RootElement.ValueKind == JsonValueKind.Object && options.RootElement.TryGetProperty(Property, out var bound) &&
            (bound.ValueKind != JsonValueKind.String || bound.GetString() != Fingerprint(snapshot.Scripts)))
            throw new JobTargetValidationException("schedule_script_review_required", "Review the updated script sources and reauthorize the schedule.");
    }

    internal static string ExecutionDigest(PinnedJobExecutionSnapshot snapshot)
    {
        var job = snapshot.Definition.Job;
        return Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new
        {
            job.Id, job.TenantId, job.AgentId, job.Target, job.ExecutionPolicy,
            Runtime = JobExecutionRuntimePolicy.FromJob(job),
            Environment = JobExecutionContextPolicy.FromJob(job),
            snapshot.Definition.Steps, snapshot.Definition.Params, snapshot.SecretDefaults,
            Scripts = Fingerprint(snapshot.Scripts),
            ScriptRevisions = snapshot.Scripts.OrderBy(source => source.Script.Id).Select(source => source.Script.SourceRevision)
        })));
    }

    private static string Fingerprint(IReadOnlyList<PinnedJobScriptSnapshot> scripts) => Convert.ToHexString(SHA256.HashData(
        JsonSerializer.SerializeToUtf8Bytes(scripts.OrderBy(source => source.Script.Id).Select(source => new
        {
            source.Script.Id,
            source.ContentHash,
            source.Script.ScriptType,
            source.Script.ManifestJson,
            Parameters = source.Parameters.OrderBy(parameter => parameter.Name, StringComparer.Ordinal).Select(parameter => new
            { parameter.Name, parameter.Type, parameter.Required, parameter.Default, parameter.OptionsJson })
        }))));
}
