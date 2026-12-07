using System.Security.Cryptography;
using System.Text;
using NetRatel.Shared.Contracts.Execution;
using NetRatel.Shared.Contracts.Scripts;
using NetRatel.Shared.Operations;

namespace NetRatel.API.Endpoints;

public static partial class ScriptEndpoints
{
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    internal static IResult ValidateSource(ValidateScriptSourceRequest request, string correlationId)
    {
        var type = request.ScriptType?.Trim().ToLowerInvariant() switch
        {
            "sh" or "shell" => "Bash",
            "pwsh" => "PowerShell",
            _ => request.ScriptType
        };
        if (type is null || !Enum.GetNames<ScriptType>().Any(name => type.Equals(name, StringComparison.OrdinalIgnoreCase)) ||
            !Enum.TryParse<ScriptType>(type, ignoreCase: true, out var scriptType))
            return SourceValidationFailure("script_source_type_invalid", correlationId);
        if (string.IsNullOrEmpty(request.Content)) return SourceValidationFailure("script_content_invalid", correlationId);
        byte[] bytes;
        try { bytes = StrictUtf8.GetBytes(request.Content); }
        catch (EncoderFallbackException) { return SourceValidationFailure("script_content_invalid", correlationId); }
        if (bytes.Length > 64 * 1024) return SourceValidationFailure("script_content_invalid", correlationId);
        var hash = Convert.ToHexString(SHA256.HashData(bytes));
        if (request.ContentHash is { } expected && !hash.Equals(expected, StringComparison.OrdinalIgnoreCase))
            return SourceValidationFailure("script_hash_mismatch", correlationId);
        return Results.Ok(new ScriptSourceValidation(hash, bytes.Length, scriptType.ToString()));
    }

    private static IResult SourceValidationFailure(string code, string correlationId) =>
        Results.Problem(statusCode: StatusCodes.Status400BadRequest, title: "Script source validation failed.",
            extensions: new Dictionary<string, object?>
            {
                ["code"] = "script_invalid",
                ["validation"] = McpDefinitionValidationIssue.FromCode(code),
                ["correlationId"] = correlationId
            });
}
