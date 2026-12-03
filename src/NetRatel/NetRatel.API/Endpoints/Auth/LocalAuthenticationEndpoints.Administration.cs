using System.ComponentModel.DataAnnotations;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using NetRatel.API.Security;
using NetRatel.API.Security.Local;
using NetRatel.Infrastructure.Identity;
using NetRatel.Infrastructure.Identity.Authorization;
using NetRatel.Infrastructure.Persistence;

namespace NetRatel.API.Endpoints.Auth;

public static partial class LocalAuthenticationEndpoints
{
    private const string ActivationPurpose = "NetRatel.LocalAccount.Activation";
    private const string RecoveryPurpose = "NetRatel.LocalAccount.PasswordRecovery";

    private static void MapLocalAccountAdministration(RouteGroupBuilder group)
    {
        var administration = group.MapGroup("").RequireAuthorization("InstanceAdministrator");
        administration.AddEndpointFilter(LocalCookieMutationFilter.InvokeAsync);
        administration.MapPost("/users", CreateAccountAsync).Produces<ActivationResponse>(StatusCodes.Status201Created);
        administration.MapPut("/users/{userId}", UpdateProfileAsync);
        administration.MapPost("/users/{userId}/enable", EnableAccountAsync);
        administration.MapPost("/users/{userId}/disable", DisableAccountAsync);
        administration.MapPost("/users/{userId}/archive", ArchiveAccountAsync);
        administration.MapPost("/users/{userId}/revoke-sessions", RevokeSessionsAsync);
        administration.MapPost("/users/{userId}/activation", ReissueActivationAsync).Produces<ActivationResponse>();
        administration.MapPost("/users/{userId}/password-recovery", IssuePasswordRecoveryAsync)
            .RequireRateLimiting("local-security").Produces<ActivationResponse>();
        administration.MapPost("/users/{userId}/mfa-recovery", RecoverMfaAsync).RequireRateLimiting("local-security");

        group.MapPost("/activate", (ActivateLocalAccountRequest request, NetRatelIdentityDbContext db, UserManager<LocalUser> users,
            InstanceAdministratorInvariant invariant, HttpContext http, TimeProvider clock, CancellationToken ct) =>
            RedeemHandoffAsync(request, recovery: false, db, users, invariant, http, clock, ct))
            .AllowAnonymous().RequireRateLimiting("local-login");
        group.MapPost("/recover", (ActivateLocalAccountRequest request, NetRatelIdentityDbContext db, UserManager<LocalUser> users,
            InstanceAdministratorInvariant invariant, HttpContext http, TimeProvider clock, CancellationToken ct) =>
            RedeemHandoffAsync(request, recovery: true, db, users, invariant, http, clock, ct))
            .AllowAnonymous().RequireRateLimiting("local-login");
    }

    private static async Task<IResult> CreateAccountAsync(CreateLocalAccountRequest request, UserManager<LocalUser> users,
        NetRatelIdentityDbContext db, OrchestratorDbContext appDb, InstanceAdministratorInvariant invariant,
        HttpContext http, TimeProvider clock, CancellationToken ct)
    {
        if (!ValidProfile(request.DisplayName, request.Email)) return AccountProblem("A valid email and display name are required.");
        if (request.TenantId is { } tenantId && !await appDb.Tenants.AsNoTracking()
                .AnyAsync(tenant => tenant.Id == tenantId && tenant.DeletedAtUtc == null, ct).ConfigureAwait(false))
            return AccountProblem("Select an active tenant.");

        return await invariant.ExecuteDestructiveMutationAsync(async token =>
        {
            var principal = new ApplicationPrincipal();
            var email = request.Email.Trim();
            var user = new LocalUser
            {
                UserName = email,
                Email = email,
                DisplayName = request.DisplayName.Trim(),
                PrincipalId = principal.Id,
                IsEnabled = false,
                ActivationPending = true,
                RequiresExplicitAuthorization = request.RequireExplicitPermissions
            };
            // Identity creates the user and saves its tracked principal in the same transaction.
            principal.LocalUserId = user.Id;
            db.ApplicationPrincipals.Add(principal);
            if (!(await users.CreateAsync(user).ConfigureAwait(false)).Succeeded) return AccountProblem("The account could not be created. Check that the email address is unique.");
            if (request.TenantId is { } scope)
                db.TenantMemberships.Add(new() { PrincipalId = principal.Id, TenantId = scope,
                    CreatedByPrincipalId = http.User.FindFirst("netratel_principal_id")?.Value, CreatedAtUtc = clock.GetUtcNow() });
            IdentityAccessAudit.Record(db, http, clock, principal.Id, request.TenantId, "user.created", null, AccountState(user), user.AuthorizationRevision);
            await db.SaveChangesAsync(token).ConfigureAwait(false);
            var handoff = await HandoffAsync(users, user, ActivationPurpose, http).ConfigureAwait(false);
            return Results.Created($"/api/v2/local-auth/users/{user.Id}", handoff);
        }, ct).ConfigureAwait(false);
    }

    private static async Task<IResult> RedeemHandoffAsync(ActivateLocalAccountRequest request, bool recovery,
        NetRatelIdentityDbContext db, UserManager<LocalUser> users, InstanceAdministratorInvariant invariant,
        HttpContext http, TimeProvider clock, CancellationToken ct)
    {
        http.Response.Headers.CacheControl = "no-store";
        var invalid = Results.BadRequest(new { error = recovery ? "recovery_failed" : "activation_failed" });
        if (string.IsNullOrWhiteSpace(request.Email) || string.IsNullOrWhiteSpace(request.ActivationToken) ||
            string.IsNullOrEmpty(request.NewPassword)) return invalid;

        return await invariant.ExecuteDestructiveMutationAsync(async token =>
        {
            var user = await users.FindByEmailAsync(request.Email.Trim()).ConfigureAwait(false);
            if (user is null || user.ArchivedAtUtc is not null) return invalid;
            var legacyActivation = !recovery && user.IsEnabled && !user.EmailConfirmed && user.PasswordHash is null;
            if (recovery ? !user.IsEnabled || user.ActivationPending : !user.ActivationPending && !legacyActivation) return invalid;
            var reset = request.ActivationToken;
            if (!legacyActivation)
            {
                var purpose = recovery ? RecoveryPurpose : ActivationPurpose;
                if (!await users.VerifyUserTokenAsync(user, TokenOptions.DefaultProvider, purpose, request.ActivationToken).ConfigureAwait(false))
                    return invalid;
                reset = await users.GeneratePasswordResetTokenAsync(user).ConfigureAwait(false);
            }

            var before = AccountState(user);
            user.IsEnabled = true;
            user.ActivationPending = false;
            user.EmailConfirmed = true;
            user.AuthorizationRevision++;
            if (!(await users.ResetPasswordAsync(user, reset, request.NewPassword).ConfigureAwait(false)).Succeeded) return invalid;
            IdentityAccessAudit.Record(db, http, clock, user.PrincipalId, null, recovery ? "user.password-recovered" : "user.activated",
                before, AccountState(user), user.AuthorizationRevision, actorPrincipalId: user.PrincipalId);
            await db.SaveChangesAsync(token).ConfigureAwait(false);
            return Results.NoContent();
        }, ct).ConfigureAwait(false);
    }

    private static Task<IResult> UpdateProfileAsync(string userId, LocalProfileRequest request, NetRatelIdentityDbContext db,
        UserManager<LocalUser> users, InstanceAdministratorInvariant invariant, HttpContext http, TimeProvider clock, CancellationToken ct)
    {
        if (!ValidProfile(request.DisplayName, request.Email)) return Task.FromResult(AccountProblem("A valid email and display name are required."));
        return UpdateAccountAsync(userId, new(request.ExpectedRevision), "user.profile-updated", db, users, invariant, http, clock, user =>
        {
            if (IsGuardAccount(http, user.PrincipalId) && !string.Equals(user.Email, request.Email.Trim(), StringComparison.OrdinalIgnoreCase))
                return Task.FromResult<IResult?>(Results.Conflict(new { error = "protected_guard_account" }));
            user.Email = request.Email.Trim();
            user.UserName = user.Email;
            user.DisplayName = request.DisplayName.Trim();
            return Task.FromResult<IResult?>(null);
        }, ct);
    }

    private static Task<IResult> EnableAccountAsync(string userId, [FromBody] LocalAccountChangeRequest? request, NetRatelIdentityDbContext db,
        UserManager<LocalUser> users, InstanceAdministratorInvariant invariant, HttpContext http, TimeProvider clock, CancellationToken ct) =>
        UpdateAccountAsync(userId, request, "user.enabled", db, users, invariant, http, clock, user =>
        {
            if (user.ActivationPending) return Task.FromResult<IResult?>(Results.Conflict(new { error = "activation_pending" }));
            user.IsEnabled = true;
            user.DisabledAtUtc = null;
            return Task.FromResult<IResult?>(null);
        }, ct);

    private static Task<IResult> DisableAccountAsync(string userId, [FromBody] LocalAccountChangeRequest? request, NetRatelIdentityDbContext db,
        UserManager<LocalUser> users, InstanceAdministratorInvariant invariant, HttpContext http, TimeProvider clock, CancellationToken ct) =>
        DeactivateAccountAsync(userId, request, archive: false, db, users, invariant, http, clock, ct);

    private static Task<IResult> ArchiveAccountAsync(string userId, LocalAccountChangeRequest request, NetRatelIdentityDbContext db,
        UserManager<LocalUser> users, InstanceAdministratorInvariant invariant, HttpContext http, TimeProvider clock, CancellationToken ct) =>
        DeactivateAccountAsync(userId, request, archive: true, db, users, invariant, http, clock, ct);

    private static Task<IResult> DeactivateAccountAsync(string userId, LocalAccountChangeRequest? request, bool archive,
        NetRatelIdentityDbContext db, UserManager<LocalUser> users, InstanceAdministratorInvariant invariant,
        HttpContext http, TimeProvider clock, CancellationToken ct) =>
        UpdateAccountAsync(userId, request, archive ? "user.archived" : "user.disabled", db, users, invariant, http, clock, async user =>
        {
            if (IsGuardAccount(http, user.PrincipalId)) return Results.Conflict(new { error = "protected_guard_account" });
            var hasAdminRole = user.IsInstanceAdministrator || await db.PrincipalRoleAssignments.AnyAsync(assignment =>
                assignment.PrincipalId == user.PrincipalId && assignment.TenantId == null && assignment.Role!.IsInstanceAdministratorRole, ct)
                .ConfigureAwait(false);
            if (user.IsEnabled && hasAdminRole &&
                !await invariant.HasAdministratorAfterRemovalAsync(user.PrincipalId, null, ct).ConfigureAwait(false))
                return Results.Conflict(new { error = "last_instance_administrator" });

            user.IsEnabled = false;
            user.ActivationPending = false;
            user.DisabledAtUtc ??= clock.GetUtcNow();
            if (archive) user.ArchivedAtUtc = clock.GetUtcNow();
            return null;
        }, ct);

    private static Task<IResult> RevokeSessionsAsync(string userId, LocalAccountChangeRequest request, NetRatelIdentityDbContext db,
        UserManager<LocalUser> users, InstanceAdministratorInvariant invariant, HttpContext http, TimeProvider clock, CancellationToken ct) =>
        UpdateAccountAsync(userId, request, "user.sessions-revoked", db, users, invariant, http, clock,
            user => Task.FromResult<IResult?>(IsGuardAccount(http, user.PrincipalId) ? Results.Conflict(new { error = "protected_guard_account" }) : null), ct);

    private static Task<IResult> ReissueActivationAsync(string userId, LocalAccountChangeRequest request, NetRatelIdentityDbContext db,
        UserManager<LocalUser> users, InstanceAdministratorInvariant invariant, HttpContext http, TimeProvider clock, CancellationToken ct) =>
        UpdateAccountAsync(userId, request, "user.activation-reissued", db, users, invariant, http, clock, user =>
        {
            if (user.PasswordHash is not null || user.EmailConfirmed) return Task.FromResult<IResult?>(Results.Conflict(new { error = "already_activated" }));
            user.ActivationPending = true;
            user.IsEnabled = false;
            return Task.FromResult<IResult?>(null);
        }, ct, ActivationPurpose);

    private static Task<IResult> IssuePasswordRecoveryAsync(string userId, LocalRecoveryRequest request, NetRatelIdentityDbContext db,
        UserManager<LocalUser> users, InstanceAdministratorInvariant invariant, HttpContext http, TimeProvider clock, CancellationToken ct) =>
        UpdateAccountAsync(userId, request, "user.password-recovery-issued", db, users, invariant, http, clock, async user =>
        {
            if (IsGuardAccount(http, user.PrincipalId)) return Results.Conflict(new { error = "protected_guard_account" });
            if (!user.IsEnabled || user.ActivationPending) return Results.Conflict(new { error = "account_inactive" });
            return await PassedRecoveryStepUpAsync(request, http, users, clock).ConfigureAwait(false) ? null : Results.Forbid();
        }, ct, RecoveryPurpose);

    private static Task<IResult> RecoverMfaAsync(string userId, LocalRecoveryRequest request, NetRatelIdentityDbContext db,
        UserManager<LocalUser> users, IUserStore<LocalUser> store, InstanceAdministratorInvariant invariant,
        HttpContext http, TimeProvider clock, CancellationToken ct) =>
        UpdateAccountAsync(userId, request, "user.mfa-recovered", db, users, invariant, http, clock, async user =>
        {
            if (IsGuardAccount(http, user.PrincipalId)) return Results.Conflict(new { error = "protected_guard_account" });
            if (!user.IsEnabled || user.ActivationPending) return Results.Conflict(new { error = "account_inactive" });
            if (!await PassedRecoveryStepUpAsync(request, http, users, clock).ConfigureAwait(false)) return Results.Forbid();
            user.TwoFactorEnabled = false;
            await ((IUserAuthenticatorKeyStore<LocalUser>)store).SetAuthenticatorKeyAsync(user, GenerateAuthenticatorKey(), ct).ConfigureAwait(false);
            await ((IUserTwoFactorRecoveryCodeStore<LocalUser>)store).ReplaceCodesAsync(user, [], ct).ConfigureAwait(false);
            return null;
        }, ct);

    private static async Task<IResult> UpdateAccountAsync(string userId, LocalAccountChangeRequest? request, string action,
        NetRatelIdentityDbContext db, UserManager<LocalUser> users, InstanceAdministratorInvariant invariant, HttpContext http,
        TimeProvider clock, Func<LocalUser, Task<IResult?>> change, CancellationToken ct, string? handoffPurpose = null)
    {
        if (request?.Reason?.Trim().Length > 512) return AccountProblem("Use a reason of up to 512 characters.");
        return await invariant.ExecuteDestructiveMutationAsync(async token =>
        {
            var user = await users.FindByIdAsync(userId).ConfigureAwait(false);
            if (user is null) return Results.NotFound();
            if (user.ArchivedAtUtc is not null) return Results.Conflict(new { error = "account_archived" });
            if (request?.ExpectedRevision is long revision && user.AuthorizationRevision != revision)
                return Results.Conflict(new { error = "account_changed" });

            var before = AccountState(user);
            if (await change(user).ConfigureAwait(false) is { } rejection) return rejection;
            user.AuthorizationRevision++;
            user.SecurityStamp = Guid.NewGuid().ToString("N");
            if (!(await users.UpdateAsync(user).ConfigureAwait(false)).Succeeded) return AccountProblem("The account could not be updated. Refresh and try again.");
            IdentityAccessAudit.Record(db, http, clock, user.PrincipalId, null, action, before, AccountState(user), user.AuthorizationRevision, request?.Reason);
            await db.SaveChangesAsync(token).ConfigureAwait(false);
            return handoffPurpose is null ? Results.NoContent() : Results.Ok(await HandoffAsync(users, user, handoffPurpose, http).ConfigureAwait(false));
        }, ct).ConfigureAwait(false);
    }

    private static async Task<bool> PassedRecoveryStepUpAsync(LocalRecoveryRequest request, HttpContext http,
        UserManager<LocalUser> users, TimeProvider clock)
    {
        if (string.IsNullOrWhiteSpace(request.Reason)) return false;
        if (http.User.HasClaim("auth_mode", "local"))
        {
            var current = await CurrentLocalUserAsync(users, http.User).ConfigureAwait(false);
            if (current is null || !LocalSessionValidator.IsValid(http.User, current) || string.IsNullOrEmpty(request.CurrentPassword) ||
                !await users.CheckPasswordAsync(current, request.CurrentPassword).ConfigureAwait(false)) return false;
            return !current.TwoFactorEnabled || (!string.IsNullOrWhiteSpace(request.AuthenticatorCode) &&
                await users.VerifyTwoFactorTokenAsync(current, TokenOptions.DefaultAuthenticatorProvider,
                    NormalizeAuthenticatorCode(request.AuthenticatorCode)).ConfigureAwait(false));
        }

        var oidc = http.User.Identities.FirstOrDefault(identity => identity.IsAuthenticated && identity.AuthenticationType == "Oidc");
        var now = clock.GetUtcNow().ToUnixTimeSeconds();
        return oidc?.HasClaim("amr", "mfa") == true && long.TryParse(oidc.FindFirst("auth_time")?.Value, out var issued) &&
            issued <= now && issued >= now - 300;
    }

    private static async Task<ActivationResponse> HandoffAsync(UserManager<LocalUser> users, LocalUser user, string purpose, HttpContext http)
    {
        http.Response.Headers.CacheControl = "no-store";
        var token = await users.GenerateUserTokenAsync(user, TokenOptions.DefaultProvider, purpose).ConfigureAwait(false);
        return new(user.Id, user.Email!, token);
    }

    internal static bool IsGuardAccount(HttpContext http, string principalId) =>
        string.Equals(http.RequestServices.GetRequiredService<IConfiguration>()["Authorization:LocalGuardPrincipalId"], principalId, StringComparison.Ordinal);

    private static bool ValidProfile(string? name, string? email) => name?.Trim().Length is > 0 and <= 256 &&
        email?.Trim().Length is > 0 and <= 256 && new EmailAddressAttribute().IsValid(email.Trim());

    private static IResult AccountProblem(string message) => Results.ValidationProblem(new Dictionary<string, string[]> { ["account"] = [message] });

    private static object AccountState(LocalUser user) => new
    {
        user.DisplayName, user.Email, user.IsEnabled, user.ActivationPending, user.ArchivedAtUtc, user.TwoFactorEnabled
    };

    public record LocalAccountChangeRequest(long? ExpectedRevision = null, string? Reason = null);
    public sealed record LocalProfileRequest(string DisplayName, string Email, long ExpectedRevision);
    public sealed record LocalRecoveryRequest(long? ExpectedRevision, string? Reason, string? CurrentPassword, string? AuthenticatorCode)
        : LocalAccountChangeRequest(ExpectedRevision, Reason)
    {
        public override string ToString() => nameof(LocalRecoveryRequest);
    }
}
