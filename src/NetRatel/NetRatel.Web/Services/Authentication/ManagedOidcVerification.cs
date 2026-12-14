using System.Globalization;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Authentication;
using NetRatel.ServiceDefaults;

namespace NetRatel.Web.Services.Authentication;

// These items travel in the OIDC handler's protected state. The handler still
// owns correlation, nonce, issuer, authorization code and PKCE validation.
internal static class ManagedOidcVerification
{
    private const string Binding = "netratel.managed.subject";
    private const string Started = "netratel.managed.started";

    internal static bool Bind(AuthenticationProperties properties, ClaimsPrincipal user, DateTimeOffset now)
    {
        if (Fingerprint(user) is not { } fingerprint) return false;
        properties.Items[Binding] = fingerprint;
        properties.Items[Started] = now.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture);
        return true;
    }

    internal static bool Accept(AuthenticationProperties? properties, ClaimsPrincipal? principal, DateTimeOffset now)
    {
        if (properties is null) return false;
        if (!properties.Items.ContainsKey(Binding) && !properties.Items.ContainsKey(Started))
            return true; // Ordinary login.
        if (!properties.Items.TryGetValue(Binding, out var expected) || expected is null ||
            !properties.Items.TryGetValue(Started, out var started) ||
            !long.TryParse(started, NumberStyles.None, CultureInfo.InvariantCulture, out var seconds) ||
            seconds < now.ToUnixTimeSeconds() - 300 || seconds > now.ToUnixTimeSeconds() ||
            !string.Equals(expected, Fingerprint(principal), StringComparison.Ordinal))
            return false;

        properties.Items.Remove(Binding);
        properties.Items.Remove(Started);
        return true;
    }

    // Runs after provider validation, before the remote handler writes a
    // replacement Web cookie. Never turn an account switch into step-up.
    internal static Task TicketReceivedAsync(TicketReceivedContext context)
    {
        if (Accept(context.Properties, context.Principal, DateTimeOffset.UtcNow)) return Task.CompletedTask;
        context.HandleResponse();
        context.Response.Headers.CacheControl = "no-store";
        return Results.LocalRedirect(context.ReturnUri ?? "/clients").ExecuteAsync(context.HttpContext);
    }

    private static string? Fingerprint(ClaimsPrincipal? principal)
    {
        var identity = principal?.Identities.FirstOrDefault(i => i.IsAuthenticated &&
            i.AuthenticationType == FileBrowserOidcCredential.AuthenticationType);
        var subject = identity?.FindFirst("sub") ?? identity?.FindFirst(ClaimTypes.NameIdentifier);
        if (identity is null || subject is null || string.IsNullOrWhiteSpace(subject.Value)) return null;
        var issuer = identity.FindFirst("iss")?.Value ?? subject.Issuer;
        if (string.IsNullOrWhiteSpace(issuer) || issuer == ClaimsIdentity.DefaultIssuer) return null;
        var material = FormattableString.Invariant($"{issuer.Length}:{issuer}{subject.Value}");
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(material)));
    }
}
