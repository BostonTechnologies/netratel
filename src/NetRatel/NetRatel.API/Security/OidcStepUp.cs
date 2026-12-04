using System.Security.Claims;

namespace NetRatel.API.Security;

internal static class OidcStepUp
{
    internal static bool HasRecentMfa(ClaimsPrincipal principal, TimeProvider clock)
    {
        var identity = principal.Identities.FirstOrDefault(oidc => oidc.IsAuthenticated && oidc.AuthenticationType == "Oidc");
        var now = clock.GetUtcNow().ToUnixTimeSeconds();
        return identity?.HasClaim("amr", "mfa") == true &&
            long.TryParse(identity.FindFirst("auth_time")?.Value, out var timestamp) &&
            timestamp >= now - 300 && timestamp <= now;
    }
}
