using System.Security.Cryptography;
using System.Text;

namespace NetRatel.API.Gateway;

internal static class GatewayReviewedPlan
{
    private const int RegistrationLength = 32;

    internal static string Wrap(string prefix, string token, Guid? registration) =>
        registration is { } id ? $"{prefix}{token}_{id:N}" : token;

    internal static bool IsWrapped(string prefix, string? token) => token is not null &&
        token.Length >= prefix.Length + RegistrationLength + 1 + 32 && token.StartsWith(prefix, StringComparison.Ordinal);

    internal static bool TryRead(string prefix, string token, out string planToken, out Guid? registration)
    {
        registration = null;
        planToken = token;
        if (!IsWrapped(prefix, token)) return true;

        var separator = token.Length - RegistrationLength - 1;
        planToken = token[prefix.Length..separator];
        if (token[separator] != '_' || !IsOpaqueCredential(planToken) ||
            !Guid.TryParseExact(token.AsSpan(separator + 1), "N", out var parsed) || parsed == Guid.Empty)
            return false;

        registration = parsed;
        return true;
    }

    internal static string Bind(string purpose, string payload, Guid? registration) => registration is { } id
        ? Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{purpose}\n{payload}\n{id:N}"))).ToLowerInvariant()
        : payload;

    internal static bool IsOpaqueCredential(string? value) => value is { Length: >= 32 and <= 128 } &&
        value.All(character => char.IsAsciiLetterOrDigit(character) || character is '-' or '_');
}
