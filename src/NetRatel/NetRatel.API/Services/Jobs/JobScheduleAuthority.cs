using System.Security.Claims;
using System.Text.Json;
using System.Text.Json.Nodes;
using NetRatel.Application.Jobs;

namespace NetRatel.API.Services.Jobs;

/// <summary>Stores the configuring identity and credential reference without bearer tokens or role claims.</summary>
public static class JobScheduleAuthority
{
    private const string PrincipalClaim = "netratel_principal_id";
    private const string CredentialClaim = "netratel_integration_credential_id";

    public static string Capture(string optionsJson, ClaimsPrincipal principal) => Capture(optionsJson, principal, null);

    internal static string Capture(string optionsJson, ClaimsPrincipal principal, JobScheduleMcpBinding? binding)
    {
        var id = principal.FindFirstValue(PrincipalClaim);
        if (string.IsNullOrWhiteSpace(id))
            throw new ExecutionAdmissionDeniedException("A current configuring principal is required.");

        var root = JobSchedulePolicy.ReadOptions(optionsJson);
        root["scheduleAuthority"] = new JsonObject
        {
            ["principalId"] = id,
            ["integrationCredentialId"] = principal.FindFirstValue(CredentialClaim),
            ["mcp"] = binding is null ? null : JsonSerializer.SerializeToNode(binding)
        };
        return root.ToJsonString();
    }

    public static ClaimsPrincipal? Read(string? optionsJson)
    {
        var root = JobSchedulePolicy.ReadOptions(optionsJson);
        if (root["scheduleAuthority"] is not JsonObject authority ||
            ReadString(authority, "principalId") is not { Length: > 0 } principal) return null;
        return CreateSavedPrincipal(principal, ReadString(authority, "integrationCredentialId"));
    }

    internal static ClaimsPrincipal CreateSavedPrincipal(string principal, string? credential)
    {
        var claims = new List<Claim> { new(PrincipalClaim, principal) };
        if (!string.IsNullOrWhiteSpace(credential)) claims.Add(new(CredentialClaim, credential));
        return new(new ClaimsIdentity(claims, "NetclawSavedAuthority"));
    }

    internal static JobScheduleMcpBinding? ReadMcpBinding(string? optionsJson)
    {
        var root = JobSchedulePolicy.ReadOptions(optionsJson);
        if (root["scheduleAuthority"] is not JsonObject authority || authority["mcp"] is not { } binding) return null;
        try { return binding.Deserialize<JobScheduleMcpBinding>() ?? throw new JsonException(); }
        catch (JsonException) { throw new ExecutionAdmissionDeniedException("The configuring MCP policy binding is unavailable."); }
    }

    internal static bool Matches(ClaimsPrincipal saved, ClaimsPrincipal actor) =>
        saved.FindFirstValue(PrincipalClaim) == actor.FindFirstValue(PrincipalClaim) &&
        saved.FindFirstValue(CredentialClaim) == actor.FindFirstValue(CredentialClaim);

    private static string? ReadString(JsonObject node, string name) =>
        node[name] is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;
}
