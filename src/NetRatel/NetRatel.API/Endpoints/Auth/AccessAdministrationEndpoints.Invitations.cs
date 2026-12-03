using System.Net.Mail;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using NetRatel.API.Security;
using NetRatel.Infrastructure.Identity;
using NetRatel.Infrastructure.Identity.Authorization;
using NetRatel.Infrastructure.Persistence;

namespace NetRatel.API.Endpoints.Auth;

public static partial class AccessAdministrationEndpoints
{
    private static void MapMembershipInvitations(IEndpointRouteBuilder app, RouteGroupBuilder group)
    {
        group.MapPost("/tenants/{tenantId:int}/invitations", IssueMembershipInvitationAsync)
            .RequireAuthorization("InteractiveAccount").Produces<MembershipInvitationResponse>(StatusCodes.Status201Created);
        app.MapPost("/api/v2/access/self/tenant-invitations", RedeemMembershipInvitationAsync)
            .RequireAuthorization("InteractiveAccount").AddEndpointFilter(LocalCookieMutationFilter.InvokeAsync)
            .Produces<AccessTenantResponse>();
    }

    private static Task<IResult> IssueMembershipInvitationAsync(int tenantId, IssueMembershipInvitationRequest request,
        ClaimsPrincipal actor, NetRatelIdentityDbContext db, OrchestratorDbContext tenants, IEffectiveAccessService access,
        InstanceAdministratorInvariant invariant, ILookupNormalizer normalizer, HttpContext http, TimeProvider clock, CancellationToken ct) =>
        invariant.ExecuteDestructiveMutationAsync(async token =>
        {
            if (!await CanManageAssignmentsAsync(actor, null, tenantId, db, access, token).ConfigureAwait(false) ||
                actor.FindFirst("netratel_principal_id")?.Value is not { Length: > 0 } issuerId)
                return Results.Forbid();
            if (!await tenants.Tenants.AsNoTracking().AnyAsync(tenant => tenant.Id == tenantId && tenant.DeletedAtUtc == null, token)
                    .ConfigureAwait(false)) return Results.NotFound();
            var email = request.Email?.Trim();
            if (email is not { Length: > 0 and <= 256 } || !MailAddress.TryCreate(email, out var address) || address.Address != email ||
                normalizer.NormalizeEmail(email) is not { } normalizedEmail)
                return Results.ValidationProblem(new Dictionary<string, string[]> { ["email"] = ["Enter a valid email address."] });

            var inviteToken = WebEncoders.Base64UrlEncode(RandomNumberGenerator.GetBytes(32));
            var invite = new TenantMembershipInvitation
            {
                TenantId = tenantId, IssuerPrincipalId = issuerId, TokenDigest = InvitationDigest(inviteToken),
                RecipientDigest = InvitationDigest(inviteToken + "\n" + normalizedEmail), ExpiresAtUtc = clock.GetUtcNow().AddDays(3)
            };
            db.TenantMembershipInvitations.Add(invite);
            IdentityAccessAudit.Record(db, http, clock, invite.Id.ToString(), tenantId, "membership.invited", null,
                new { invite.ExpiresAtUtc }, 1);
            await db.SaveChangesAsync(token).ConfigureAwait(false);
            http.Response.Headers.CacheControl = "no-store";
            return Results.Json(new MembershipInvitationResponse(inviteToken, invite.ExpiresAtUtc), statusCode: StatusCodes.Status201Created);
        }, ct);

    private static Task<IResult> RedeemMembershipInvitationAsync(RedeemMembershipInvitationRequest request, ClaimsPrincipal actor,
        NetRatelIdentityDbContext db, OrchestratorDbContext tenants, InstanceAdministratorInvariant invariant, HttpContext http,
        TimeProvider clock, CancellationToken ct) => invariant.ExecuteDestructiveMutationAsync(async token =>
        {
            http.Response.Headers.CacheControl = "no-store";
            var recipientId = actor.FindFirst("netratel_principal_id")?.Value;
            var inviteToken = request.Token?.Trim();
            if (recipientId is not { Length: > 0 } || inviteToken is not { Length: 43 }) return InvalidInvitation();

            var digest = InvitationDigest(inviteToken);
            var invite = await db.TenantMembershipInvitations.SingleOrDefaultAsync(candidate => candidate.TokenDigest == digest, token)
                .ConfigureAwait(false);
            var now = clock.GetUtcNow();
            if (invite is null || invite.RedeemedAtUtc.HasValue || invite.ExpiresAtUtc <= now || invite.IssuerPrincipalId == recipientId)
                return InvalidInvitation();
            var localEmail = await db.Users.AsNoTracking().Where(user => user.PrincipalId == recipientId && user.IsEnabled &&
                    user.EmailConfirmed && user.ArchivedAtUtc == null).Select(user => user.NormalizedEmail).SingleOrDefaultAsync(token)
                .ConfigureAwait(false);
            if (localEmail is null || InvitationDigest(inviteToken + "\n" + localEmail) != invite.RecipientDigest) return InvalidInvitation();
            var tenant = await tenants.Tenants.AsNoTracking().Where(candidate => candidate.Id == invite.TenantId && candidate.DeletedAtUtc == null)
                .Select(candidate => new AccessTenantResponse(candidate.Id, candidate.Name)).SingleOrDefaultAsync(token).ConfigureAwait(false);
            if (tenant is null) return InvalidInvitation();
            if (!await db.TenantMemberships.AnyAsync(membership => membership.PrincipalId == recipientId && membership.TenantId == invite.TenantId,
                    token).ConfigureAwait(false))
            {
                db.TenantMemberships.Add(new TenantMembership { TenantId = invite.TenantId, PrincipalId = recipientId, CreatedAtUtc = now,
                    CreatedByPrincipalId = invite.IssuerPrincipalId });
            }
            invite.RedeemedAtUtc = now;
            IdentityAccessAudit.Record(db, http, clock, recipientId, invite.TenantId, "membership.invite-redeemed", null,
                new { InvitationId = invite.Id }, 2);
            await db.SaveChangesAsync(token).ConfigureAwait(false);
            return Results.Ok(tenant);
        }, ct);

    private static string InvitationDigest(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    private static IResult InvalidInvitation() => Results.ValidationProblem(new Dictionary<string, string[]>
        { ["token"] = ["This invitation is unavailable for your signed-in account. Check the account and request a fresh invitation if needed."] });

    public sealed record IssueMembershipInvitationRequest(string? Email);
    public sealed record RedeemMembershipInvitationRequest(string? Token)
    {
        public override string ToString() => nameof(RedeemMembershipInvitationRequest);
    }
    public sealed record MembershipInvitationResponse(string Token, DateTimeOffset ExpiresAtUtc)
    {
        public override string ToString() => nameof(MembershipInvitationResponse);
    }
}
