using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.DataProtection;

namespace NetRatel.ServiceDefaults;

/// <summary>Web's short-lived confirmation of a same-account OIDC challenge for tenant policy only.</summary>
public sealed class ManagedPolicyProof(IDataProtectionProvider provider)
{
    public const string Header = "X-NetRatel-Policy-Verification";

    private readonly ITimeLimitedDataProtector _protector = provider
        .CreateProtector("NetRatel.ManagedAccess.PolicyVerification.v1").ToTimeLimitedDataProtector();

    public string Issue(string accessToken, DateTimeOffset expiresAt) =>
        _protector.Protect(Hash(accessToken), expiresAt);

    public bool Matches(string? proof, string authorization)
    {
        const string prefix = "Bearer ";
        if (proof is not { Length: > 0 and < 1024 } || authorization.Length <= prefix.Length ||
            !authorization.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return false;
        try
        {
            return _protector.Unprotect(proof) == Hash(authorization[prefix.Length..]);
        }
        catch (CryptographicException) { return false; }
    }

    private static string Hash(string token) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token)));
}
