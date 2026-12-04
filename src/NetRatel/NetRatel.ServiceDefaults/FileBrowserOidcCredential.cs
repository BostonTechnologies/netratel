using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.DataProtection;

namespace NetRatel.ServiceDefaults;

/// <summary>
/// Binds a Web-issued browser session proof to the OIDC access token that the API validates.
/// </summary>
public sealed class FileBrowserOidcCredential(IDataProtectionProvider dataProtection)
{
    private const string Prefix = "netratel-web-file.";
    public const string AuthenticationType = "Oidc";

    private readonly ITimeLimitedDataProtector _protector = dataProtection
        .CreateProtector("NetRatel.FileBrowser.OidcSession.v1").ToTimeLimitedDataProtector();

    public static bool IsWrapped(string token) => token.StartsWith(Prefix, StringComparison.Ordinal);

    public static bool IsFileApiPath(string? path) =>
        path is not null && path.StartsWith("/api/v2/agents/", StringComparison.OrdinalIgnoreCase) &&
        (path.EndsWith("/filesystem", StringComparison.OrdinalIgnoreCase) ||
         path.Contains("/filesystem/", StringComparison.OrdinalIgnoreCase));

    public string Wrap(string accessToken)
    {
        var proof = _protector.Protect(Hash(accessToken), TimeSpan.FromMinutes(2));
        return $"{Prefix}{proof}.{accessToken}";
    }

    public bool TryUnwrap(string credential, out string accessToken)
    {
        accessToken = string.Empty;
        if (!IsWrapped(credential)) return false;
        var separator = credential.IndexOf('.', Prefix.Length);
        if (separator <= Prefix.Length || separator >= credential.Length - 1) return false;

        try
        {
            var token = credential[(separator + 1)..];
            var proof = _protector.Unprotect(credential[Prefix.Length..separator]);
            if (!string.Equals(proof, Hash(token), StringComparison.Ordinal)) return false;
            accessToken = token;
            return true;
        }
        catch (CryptographicException)
        {
            return false;
        }
    }

    private static string Hash(string token) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token)));
}
