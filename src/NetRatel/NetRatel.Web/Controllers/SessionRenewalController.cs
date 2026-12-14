using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using NetRatel.Web.Services.Authentication;

namespace NetRatel.Web.Controllers;

[AllowAnonymous]
[Route("auth/session")]
public sealed class SessionRenewalController(ITokenService tokens, BrowserSessionRenewalBroker broker) : Controller
{
    [HttpPost("local")]
    public async Task<IActionResult> Local([FromServices] Microsoft.Extensions.Options.IOptionsMonitor<CookieAuthenticationOptions> options)
    {
        Response.Headers.CacheControl = "no-store";
        const string scheme = "NetRatelLocal";
        var id = Request.Headers["X-NetRatel-Session-Renewal"].ToString();
        if (id.Length != 64 || id.Any(character => !Uri.IsHexDigit(character))) return BadRequest();
        var auth = await HttpContext.AuthenticateAsync(scheme);
        var name = options.Get(scheme).Cookie.Name;
        if (!auth.Succeeded || auth.Principal is null || !OperatorApiCredentialState.IsLocal(auth.Principal)
            || auth.Properties?.ExpiresUtc is not { } expiry
            || !auth.Properties.Items.TryGetValue("netratel.local.interactive_sign_in_time", out var stamp)
            || !long.TryParse(stamp, out var seconds)
            || seconds < DateTimeOffset.UtcNow.AddMinutes(-1).ToUnixTimeSeconds()
            || seconds > DateTimeOffset.UtcNow.AddSeconds(5).ToUnixTimeSeconds()
            || string.IsNullOrEmpty(name) || !Request.Cookies.TryGetValue(name, out var cookie)
            || !broker.Complete(id, auth.Principal, cookie, expiry, name))
            return Unauthorized();
        return NoContent();
    }

    [HttpPost("renew")]
    public async Task<IActionResult> Renew(CancellationToken cancellationToken)
    {
        Response.Headers.CacheControl = "no-store";
        Response.Headers.Pragma = "no-cache";
        var id = Request.Headers["X-NetRatel-Session-Renewal"].ToString();
        if (id.Length != 64 || id.Any(character => !Uri.IsHexDigit(character)))
        {
            return BadRequest();
        }

        // Authenticate explicitly to return a bounded 401 instead of following
        // an OIDC challenge inside fetch. Cookie validation persists rotation
        // before this response is sent; no tokens are returned to browser JS.
        var authentication = await HttpContext.AuthenticateAsync(CookieAuthenticationDefaults.AuthenticationScheme);
        if (!authentication.Succeeded || authentication.Principal?.Identity?.IsAuthenticated != true)
        {
            return Unauthorized();
        }

        try
        {
            var accessToken = await tokens.GetValidAccessTokenAsync(cancellationToken);
            var expiresAt = OperatorApiCredentialState.ReadBearerExpiration(accessToken);
            return expiresAt is { } expiration
                   && broker.Complete(id, authentication.Principal, accessToken, expiration)
                ? NoContent()
                : Unauthorized();
        }
        catch (ReauthRequiredException)
        {
            return Unauthorized();
        }
    }
}
