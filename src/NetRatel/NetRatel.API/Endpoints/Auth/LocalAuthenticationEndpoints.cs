using System.Globalization;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;
using Microsoft.EntityFrameworkCore;
using NetRatel.API.Security;
using NetRatel.API.Security.Local;
using NetRatel.Infrastructure.Identity;
using NetRatel.Infrastructure.Identity.Authorization;

namespace NetRatel.API.Endpoints.Auth;

/// <summary>Local-account operations. There is intentionally no anonymous registration or reset route.</summary>
public static partial class LocalAuthenticationEndpoints
{
    private const string ChallengeCookie = "NetRatel.Local.LoginChallenge";
    private static readonly TimeSpan ChallengeLifetime = TimeSpan.FromMinutes(5);

    public static IEndpointRouteBuilder MapLocalAuthenticationEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/v2/local-auth").WithTags("Local authentication");

        group.MapPost("/login", async (
            [FromBody] LocalLoginRequest request,
            UserManager<LocalUser> users,
            IDataProtectionProvider protection,
            LocalAuthenticationOptions options,
            HttpContext context) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            if (!options.SupportsLocalAccounts || string.IsNullOrWhiteSpace(request.Email) || string.IsNullOrEmpty(request.Password))
            {
                return Results.Unauthorized();
            }

            var user = await users.FindByEmailAsync(request.Email.Trim()).ConfigureAwait(false);
            if (user is null || !user.IsEnabled || await users.IsLockedOutAsync(user).ConfigureAwait(false))
            {
                return Results.Unauthorized();
            }

            if (!await users.CheckPasswordAsync(user, request.Password).ConfigureAwait(false))
            {
                await users.AccessFailedAsync(user).ConfigureAwait(false);
                return Results.Unauthorized();
            }

            if (await users.GetTwoFactorEnabledAsync(user).ConfigureAwait(false))
            {
                var challenge = new LocalLoginChallenge(user.Id, user.SecurityStamp ?? string.Empty, user.AuthorizationRevision, request.RememberMe);
                var value = protection.CreateProtector(nameof(LocalLoginChallenge))
                    .ToTimeLimitedDataProtector()
                    .Protect(JsonSerializer.Serialize(challenge), ChallengeLifetime);
                context.Response.Cookies.Append(ChallengeCookie, value, ChallengeCookieOptions(options, ChallengeLifetime));
                return Results.Accepted(value: new { requiresTwoFactor = true });
            }

            await CompleteLoginAsync(context, users, user, request.RememberMe, options).ConfigureAwait(false);
            return Results.NoContent();
        }).AllowAnonymous().RequireRateLimiting("local-login");

        group.MapPost("/login/two-factor", async (
            [FromBody] CompleteTwoFactorLoginRequest request,
            UserManager<LocalUser> users,
            IDataProtectionProvider protection,
            LocalAuthenticationOptions options,
            HttpContext context) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            var challenge = ReadChallenge(context, protection);
            var user = challenge is null ? null : await users.FindByIdAsync(challenge.UserId).ConfigureAwait(false);
            if (!options.SupportsLocalAccounts || user is null || !user.IsEnabled || await users.IsLockedOutAsync(user).ConfigureAwait(false) ||
                !await users.GetTwoFactorEnabledAsync(user).ConfigureAwait(false) ||
                !string.Equals(challenge!.SecurityStamp, user.SecurityStamp, StringComparison.Ordinal) ||
                challenge.AuthorizationRevision != user.AuthorizationRevision ||
                !await IsSecondFactorValidAsync(users, user, request.Code).ConfigureAwait(false))
            {
                if (user is not null)
                {
                    await users.AccessFailedAsync(user).ConfigureAwait(false);
                }

                ClearChallenge(context, options);
                return Results.Unauthorized();
            }

            ClearChallenge(context, options);
            await CompleteLoginAsync(context, users, user, challenge.RememberMe, options).ConfigureAwait(false);
            return Results.NoContent();
        }).AllowAnonymous().RequireRateLimiting("local-login");

        group.MapPost("/logout", async (HttpContext context) =>
        {
            await context.SignOutAsync(LocalAuthenticationOptions.Scheme).ConfigureAwait(false);
            return Results.NoContent();
        }).RequireAuthorization(LocalAuthenticationOptions.LocalUserPolicy);

        group.MapGet("/me", (ClaimsPrincipal user) => Results.Ok(new LocalAccountResponse(
            user.FindFirstValue(ClaimTypes.NameIdentifier) ?? string.Empty,
            user.FindFirstValue(LocalPrincipalClaimsTransformation.PrincipalIdClaimType) ?? string.Empty,
            user.FindFirstValue(ClaimTypes.Name) ?? string.Empty,
            user.FindFirstValue(ClaimTypes.Email) ?? string.Empty)))
            .RequireAuthorization(LocalAuthenticationOptions.LocalUserPolicy);

        group.MapGet("/security/status", async (
            UserManager<LocalUser> users,
            IOptions<IdentityOptions> identityOptions,
            HttpContext context) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            var user = await CurrentLocalUserAsync(users, context.User).ConfigureAwait(false);
            if (user is null || !user.IsEnabled)
                return Results.Unauthorized();

            return Results.Ok(new LocalSecurityStatusResponse(
                await users.GetTwoFactorEnabledAsync(user).ConfigureAwait(false),
                identityOptions.Value.Password.RequiredLength));
        }).RequireAuthorization(LocalAuthenticationOptions.LocalUserPolicy);

        group.MapPost("/change-password", async (
            [FromBody] ChangePasswordRequest request,
            UserManager<LocalUser> users,
            HttpContext context) =>
        {
            var user = await CurrentLocalUserAsync(users, context.User).ConfigureAwait(false);
            if (user is null || !user.IsEnabled)
            {
                return Results.Unauthorized();
            }

            var result = await users.ChangePasswordAsync(user, request.CurrentPassword, request.NewPassword).ConfigureAwait(false);
            if (!result.Succeeded)
            {
                return Results.BadRequest(new { error = "password_change_failed" });
            }

            user.AuthorizationRevision++;
            await users.UpdateAsync(user).ConfigureAwait(false);
            await context.SignOutAsync(LocalAuthenticationOptions.Scheme).ConfigureAwait(false);
            return Results.NoContent();
        }).RequireAuthorization(LocalAuthenticationOptions.LocalUserPolicy).RequireRateLimiting("local-security");

        group.MapPost("/two-factor/setup", async (
            [FromBody] CurrentPasswordRequest request,
            UserManager<LocalUser> users,
            IUserStore<LocalUser> userStore,
            NetRatelIdentityDbContext db,
            HttpContext context) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            var user = await CurrentLocalUserAsync(users, context.User).ConfigureAwait(false);
            if (user is null || !user.IsEnabled || !await users.CheckPasswordAsync(user, request.CurrentPassword).ConfigureAwait(false))
            {
                return Results.BadRequest(new { error = "authenticator_setup_failed" });
            }

            // Replacing an enrolled factor must be an explicit recovery-safe
            // transition: disable it with the current factor first. Resetting
            // here would invalidate the existing authenticator before the new
            // one has been verified and persisted.
            if (await users.GetTwoFactorEnabledAsync(user).ConfigureAwait(false))
            {
                return Results.Conflict(new { error = "two_factor_already_enabled" });
            }

            // ResetAuthenticatorKeyAsync updates the security stamp. That would
            // invalidate the authenticated BFF request before it can submit the
            // code that confirms this newly staged factor. A factor is not active
            // until /two-factor/enable succeeds, which is where sessions are
            // deliberately invalidated.
            var key = GenerateAuthenticatorKey();
            if (userStore is not IUserAuthenticatorKeyStore<LocalUser> authenticatorKeys)
            {
                return Results.Problem("The configured identity store does not support authenticator keys.", statusCode: StatusCodes.Status409Conflict);
            }

            await authenticatorKeys.SetAuthenticatorKeyAsync(user, key, context.RequestAborted).ConfigureAwait(false);
            await db.SaveChangesAsync(context.RequestAborted).ConfigureAwait(false);

            var accountName = user.Email ?? user.UserName ?? user.Id;
            var issuer = "NetRatel";
            var uri = $"otpauth://totp/{Uri.EscapeDataString($"{issuer}:{accountName}")}?secret={Uri.EscapeDataString(key)}&issuer={Uri.EscapeDataString(issuer)}&digits=6";
            return Results.Ok(new AuthenticatorSetupResponse(key, uri));
        }).RequireAuthorization(LocalAuthenticationOptions.LocalUserPolicy).RequireRateLimiting("local-security");

        group.MapPost("/two-factor/enable", async (
            [FromBody] TwoFactorCodeRequest request,
            UserManager<LocalUser> users,
            HttpContext context) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            var user = await CurrentLocalUserAsync(users, context.User).ConfigureAwait(false);
            if (user is null || !user.IsEnabled ||
                !await users.VerifyTwoFactorTokenAsync(user, TokenOptions.DefaultAuthenticatorProvider, NormalizeAuthenticatorCode(request.Code)).ConfigureAwait(false))
            {
                return Results.BadRequest(new { error = "invalid_authenticator_code" });
            }

            await users.SetTwoFactorEnabledAsync(user, true).ConfigureAwait(false);
            var recoveryCodes = await users.GenerateNewTwoFactorRecoveryCodesAsync(user, 10).ConfigureAwait(false);
            await InvalidateSessionsAsync(users, user).ConfigureAwait(false);
            return Results.Ok(new RecoveryCodesResponse(recoveryCodes?.ToArray() ?? []));
        }).RequireAuthorization(LocalAuthenticationOptions.LocalUserPolicy).RequireRateLimiting("local-security");

        group.MapPost("/two-factor/disable", async (
            [FromBody] DisableTwoFactorRequest request,
            UserManager<LocalUser> users,
            HttpContext context) =>
        {
            var user = await CurrentLocalUserAsync(users, context.User).ConfigureAwait(false);
            if (user is null || !user.IsEnabled || !await users.CheckPasswordAsync(user, request.CurrentPassword).ConfigureAwait(false) ||
                !await users.VerifyTwoFactorTokenAsync(user, TokenOptions.DefaultAuthenticatorProvider, NormalizeAuthenticatorCode(request.Code)).ConfigureAwait(false))
            {
                return Results.BadRequest(new { error = "two_factor_disable_failed" });
            }

            await users.SetTwoFactorEnabledAsync(user, false).ConfigureAwait(false);
            await InvalidateSessionsAsync(users, user).ConfigureAwait(false);
            await context.SignOutAsync(LocalAuthenticationOptions.Scheme).ConfigureAwait(false);
            return Results.NoContent();
        }).RequireAuthorization(LocalAuthenticationOptions.LocalUserPolicy).RequireRateLimiting("local-security");

        group.MapPost("/reauthenticate", ReauthenticateAsync)
            .RequireAuthorization(LocalAuthenticationOptions.LocalUserPolicy)
            .AddEndpointFilter(LocalCookieMutationFilter.InvokeAsync)
            .RequireRateLimiting("local-login");

        MapLocalAccountAdministration(group);

        return app;
    }

    public sealed record LocalReauthenticationRequest(string ExpectedUserId, string Password, string? Code)
    {
        public override string ToString() => nameof(LocalReauthenticationRequest);
    }

    private static async Task<IResult> ReauthenticateAsync(
        [FromBody] LocalReauthenticationRequest request, UserManager<LocalUser> users,
        LocalAuthenticationOptions options, HttpContext context, ILoggerFactory logs)
    {
        context.Response.Headers.CacheControl = "no-store";
        if (!options.SupportsLocalAccounts)
            return Results.Forbid();

        // Never select a user from form input. Reject a cookie changed in another tab
        // before charging any failure to the newly signed-in account.
        var auth = await context.AuthenticateAsync(LocalAuthenticationOptions.Scheme).ConfigureAwait(false);
        if (!auth.Succeeded || auth.Principal is null) return Results.Unauthorized();
        var user = await CurrentLocalUserAsync(users, auth.Principal).ConfigureAwait(false);
        if (user is null || user.Id != request.ExpectedUserId || !user.IsEnabled ||
            await users.IsLockedOutAsync(user).ConfigureAwait(false))
            return Results.Unauthorized();

        var log = logs.CreateLogger(typeof(LocalAuthenticationEndpoints));
        if (string.IsNullOrEmpty(request.Password) || !await users.CheckPasswordAsync(user, request.Password).ConfigureAwait(false)
            || (await users.GetTwoFactorEnabledAsync(user).ConfigureAwait(false) &&
                (string.IsNullOrWhiteSpace(request.Code) || !await IsSecondFactorValidAsync(users, user, request.Code).ConfigureAwait(false))))
        {
            await users.AccessFailedAsync(user).ConfigureAwait(false);
            log.LogWarning("Local verification rejected for principal {PrincipalId}", user.PrincipalId);
            return Results.BadRequest();
        }

        await CompleteLoginAsync(context, users, user, auth.Properties?.IsPersistent == true, options).ConfigureAwait(false);
        log.LogInformation("Local verification succeeded for principal {PrincipalId}", user.PrincipalId);
        return Results.NoContent();
    }

    private static async Task CompleteLoginAsync(HttpContext context, UserManager<LocalUser> users, LocalUser user, bool rememberMe, LocalAuthenticationOptions options)
    {
        var now = context.RequestServices.GetRequiredService<TimeProvider>().GetUtcNow();
        user.LastSignInAtUtc = now;
        if (user.AccessFailedCount > 0)
            await users.ResetAccessFailedCountAsync(user).ConfigureAwait(false);
        else
            await users.UpdateAsync(user).ConfigureAwait(false);
        var claims = new[]
        {
            new Claim(ClaimTypes.NameIdentifier, user.Id),
            new Claim(ClaimTypes.Name, string.IsNullOrWhiteSpace(user.DisplayName) ? user.Email ?? user.Id : user.DisplayName),
            new Claim(ClaimTypes.Email, user.Email ?? string.Empty),
            new Claim("auth_mode", "local"),
            new Claim("netratel_explicit_access", user.RequiresExplicitAuthorization ? "true" : "false"),
            new Claim("security_stamp", user.SecurityStamp ?? string.Empty),
            new Claim("authorization_revision", user.AuthorizationRevision.ToString(CultureInfo.InvariantCulture)),
            new Claim(LocalPrincipalClaimsTransformation.PrincipalIdClaimType, user.PrincipalId)
        };
        var principal = new ClaimsPrincipal(new ClaimsIdentity(claims, LocalAuthenticationOptions.Scheme, ClaimTypes.Name, ClaimTypes.Role));
        await context.SignInAsync(LocalAuthenticationOptions.Scheme, principal, new AuthenticationProperties
        {
            IsPersistent = rememberMe,
            ExpiresUtc = now.AddHours(8),
            Items = { [LocalAuthenticationOptions.InteractiveSignInTime] = now.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture) }
        }).ConfigureAwait(false);
    }

    private static async Task<LocalUser?> CurrentLocalUserAsync(UserManager<LocalUser> users, ClaimsPrincipal principal) =>
        principal.FindFirstValue(ClaimTypes.NameIdentifier) is { Length: > 0 } userId
            ? await users.FindByIdAsync(userId).ConfigureAwait(false)
            : null;

    private static async Task InvalidateSessionsAsync(UserManager<LocalUser> users, LocalUser user)
    {
        user.AuthorizationRevision++;
        user.SecurityStamp = Guid.NewGuid().ToString("N");
        await users.UpdateAsync(user).ConfigureAwait(false);
    }

    private static async Task<bool> IsSecondFactorValidAsync(UserManager<LocalUser> users, LocalUser user, string code) =>
        await users.VerifyTwoFactorTokenAsync(user, TokenOptions.DefaultAuthenticatorProvider, NormalizeAuthenticatorCode(code)).ConfigureAwait(false)
        || (await users.RedeemTwoFactorRecoveryCodeAsync(user, code.Trim()).ConfigureAwait(false)).Succeeded;

    private static string GenerateAuthenticatorKey()
    {
        const string alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZ234567";
        var bytes = RandomNumberGenerator.GetBytes(20);
        var result = new char[32];
        var buffer = 0;
        var bits = 0;
        var index = 0;

        foreach (var value in bytes)
        {
            buffer = (buffer << 8) | value;
            bits += 8;
            while (bits >= 5)
            {
                result[index++] = alphabet[(buffer >> (bits - 5)) & 0x1f];
                bits -= 5;
            }
        }

        return new string(result);
    }

    private static string NormalizeAuthenticatorCode(string code) => code.Replace(" ", string.Empty, StringComparison.Ordinal).Replace("-", string.Empty, StringComparison.Ordinal);

    private static LocalLoginChallenge? ReadChallenge(HttpContext context, IDataProtectionProvider protection)
    {
        if (!context.Request.Cookies.TryGetValue(ChallengeCookie, out var value) || string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize<LocalLoginChallenge>(protection.CreateProtector(nameof(LocalLoginChallenge)).ToTimeLimitedDataProtector().Unprotect(value));
        }
        catch (Exception exception) when (exception is CryptographicException or JsonException)
        {
            return null;
        }
    }

    private static void ClearChallenge(HttpContext context, LocalAuthenticationOptions options) => context.Response.Cookies.Delete(ChallengeCookie, ChallengeCookieOptions(options, TimeSpan.Zero));

    private static CookieOptions ChallengeCookieOptions(LocalAuthenticationOptions options, TimeSpan lifetime) => new()
    {
        HttpOnly = true,
        Secure = !options.AllowInsecureLocalhost,
        SameSite = SameSiteMode.Lax,
        Path = "/",
        MaxAge = lifetime
    };

    public sealed record LocalLoginRequest(string Email, string Password, bool RememberMe = false);
    public sealed record CompleteTwoFactorLoginRequest(string Code);
    public sealed record ChangePasswordRequest(string CurrentPassword, string NewPassword);
    public sealed record CurrentPasswordRequest(string CurrentPassword);
    public sealed record TwoFactorCodeRequest(string Code);
    public sealed record DisableTwoFactorRequest(string CurrentPassword, string Code);
    public sealed record CreateLocalAccountRequest(string DisplayName, string Email)
    {
        public int? TenantId { get; init; }
        public bool RequireExplicitPermissions { get; init; }
    }
    public sealed record ActivateLocalAccountRequest(string Email, string ActivationToken, string NewPassword)
    {
        public override string ToString() => nameof(ActivateLocalAccountRequest);
    }
    public sealed record LocalAccountResponse(string UserId, string PrincipalId, string DisplayName, string Email);
    public sealed record ActivationResponse(string UserId, string Email, string ActivationToken)
    {
        public override string ToString() => nameof(ActivationResponse);
    }
    public sealed record AuthenticatorSetupResponse(string SharedKey, string AuthenticatorUri);
    public sealed record LocalSecurityStatusResponse(bool TwoFactorEnabled, int MinimumPassphraseLength);
    public sealed record RecoveryCodesResponse(IReadOnlyList<string> RecoveryCodes);
    private sealed record LocalLoginChallenge(string UserId, string SecurityStamp, long AuthorizationRevision, bool RememberMe);
}
