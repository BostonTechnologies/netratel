using System.Security.Claims;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;

namespace NetRatel.Infrastructure.Identity;

public interface IApplicationPrincipalResolver
{
    Task<string?> ResolveExternalAsync(ClaimsPrincipal principal, CancellationToken cancellationToken = default);

    Task<string?> FindExternalAsync(string issuer, string subject, CancellationToken cancellationToken = default) =>
        Task.FromResult<string?>(null);
}

/// <summary>
/// Creates the durable identity link and bounded authority facts for a token that the configured
/// OIDC handler has already validated. Email and display-name claims are never
/// consulted when resolving the link.
/// </summary>
public sealed class ApplicationPrincipalResolver(NetRatelIdentityDbContext db) : IApplicationPrincipalResolver
{
    public static async Task<IntegrationCredentialOwner?> DescribeAsync(NetRatelIdentityDbContext db, string id, CancellationToken ct)
    {
        var local = await db.Users.AsNoTracking().Where(user => user.PrincipalId == id)
            .Select(user => new IntegrationCredentialOwner(id, user.DisplayName, user.Email, null, null))
            .SingleOrDefaultAsync(ct).ConfigureAwait(false);
        return local ?? await db.ApplicationPrincipals.AsNoTracking().Where(principal => principal.Id == id)
            .Select(principal => new IntegrationCredentialOwner(principal.Id, principal.ExternalDisplayName ?? principal.ExternalPreferredUsername,
                principal.ExternalEmail, principal.ExternalIssuer, principal.ExternalSubject))
            .SingleOrDefaultAsync(ct).ConfigureAwait(false);
    }

    public Task<string?> FindExternalAsync(string issuer, string subject, CancellationToken cancellationToken = default) =>
        db.ApplicationPrincipals.AsNoTracking().Where(principal => principal.ExternalIssuer == issuer && principal.ExternalSubject == subject)
            .Select(principal => principal.Id).SingleOrDefaultAsync(cancellationToken);

    public async Task<string?> ResolveExternalAsync(ClaimsPrincipal principal, CancellationToken cancellationToken = default)
    {
        if (principal.HasClaim("token_use", "netratel_service") || principal.HasClaim("auth_mode", "service")) return null;
        var issuer = principal.FindFirst("iss")?.Value?.Trim();
        var subject = principal.FindFirst("sub")?.Value?.Trim();
        if (string.IsNullOrWhiteSpace(issuer) || string.IsNullOrWhiteSpace(subject))
        {
            return null;
        }

        var existing = await db.ApplicationPrincipals.SingleOrDefaultAsync(
            candidate => candidate.ExternalIssuer == issuer && candidate.ExternalSubject == subject,
            cancellationToken).ConfigureAwait(false);
        if (existing is not null)
        {
            await RefreshAuthorityAsync(existing.Id, principal, cancellationToken).ConfigureAwait(false);
            return existing.Id;
        }

        var created = new ApplicationPrincipal
        {
            ExternalIssuer = issuer,
            ExternalSubject = subject
        };
        db.ApplicationPrincipals.Add(created);
        try
        {
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (DbUpdateException)
        {
            db.Entry(created).State = EntityState.Detached;
            var racedId = await db.ApplicationPrincipals
                .Where(candidate => candidate.ExternalIssuer == issuer && candidate.ExternalSubject == subject)
                .Select(candidate => candidate.Id)
                .SingleOrDefaultAsync(cancellationToken)
                .ConfigureAwait(false);
            if (racedId is not null) await RefreshAuthorityAsync(racedId, principal, cancellationToken).ConfigureAwait(false);
            return racedId;
        }
        await RefreshAuthorityAsync(created.Id, principal, cancellationToken).ConfigureAwait(false);
        return created.Id;
    }

    private async Task RefreshAuthorityAsync(string id, ClaimsPrincipal principal, CancellationToken ct)
    {
        // Never persist forwarded/M2M claims or infer authority from email or a saved role name.
        var oidc = principal.Identities.FirstOrDefault(x => x.IsAuthenticated && x.AuthenticationType == "Oidc");
        if (oidc is null) return;
        var issuedAt = UnixTimeClaim(oidc, "iat");
        var expiresAt = UnixTimeClaim(oidc, "exp");
        var facts = oidc.Claims.Where(x => x.Type is "roles" or ClaimTypes.Role or "groups")
            .Select(x => new ExternalAuthorityClaim(x.Type, x.Value)).Distinct().Take(129).ToArray();
        // Oversized facts fail closed rather than retaining a partially selected role set.
        if (facts.Length > 128 || facts.Any(x => x.Value.Length > 512)) facts = [];
        var json = JsonSerializer.Serialize(facts);
        if (json.Length > 131072) { facts = []; json = "[]"; }
        await using var transaction = db.Database.IsRelational() && db.Database.CurrentTransaction is null
            ? await db.Database.BeginTransactionAsync(ct).ConfigureAwait(false) : null;
        var row = db.Database.IsNpgsql()
            ? await db.ApplicationPrincipals.FromSqlInterpolated($"SELECT * FROM \"ApplicationPrincipals\" WHERE \"Id\" = {id} FOR UPDATE").SingleAsync(ct).ConfigureAwait(false)
            : await db.ApplicationPrincipals.SingleAsync(x => x.Id == id, ct).ConfigureAwait(false);
        // Refresh tracked values after acquiring the lock, so an older concurrent token cannot undo revocation.
        await db.Entry(row).ReloadAsync(ct).ConfigureAwait(false);
        if (row.ExternalIssuer != oidc.FindFirst("iss")?.Value?.Trim() ||
            row.ExternalSubject != oidc.FindFirst("sub")?.Value?.Trim()) return;
        if (issuedAt.HasValue && expiresAt > issuedAt &&
            (row.ExternalAuthorityIssuedAtUtc is null || issuedAt >= row.ExternalAuthorityIssuedAtUtc))
        {
            RefreshProfile(row, oidc, replace: issuedAt != row.ExternalAuthorityIssuedAtUtc);
            if (issuedAt == row.ExternalAuthorityIssuedAtUtc && row.ExternalAuthorityClaimsJson is { } prior)
            {
                var previous = JsonSerializer.Deserialize<ExternalAuthorityClaim[]>(prior) ?? [];
                json = JsonSerializer.Serialize(facts.Intersect(previous).ToArray());
                if (row.ExternalAuthorityExpiresAtUtc is { } priorExpiry && priorExpiry < expiresAt) expiresAt = priorExpiry;
            }
            row.ExternalAuthorityClaimsJson = json;
            row.ExternalAuthorityIssuedAtUtc = issuedAt;
            row.ExternalAuthorityExpiresAtUtc = expiresAt;
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
        }
        else if (!issuedAt.HasValue)
        {
            RefreshProfile(row, oidc, replace: false);
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
        }
        if (transaction is not null) await transaction.CommitAsync(ct).ConfigureAwait(false);
    }

    private static void RefreshProfile(ApplicationPrincipal row, ClaimsIdentity oidc, bool replace)
    {
        var displayName = ProfileClaim(oidc, 256, "name", ClaimTypes.Name);
        if (displayName is null)
        {
            var parts = string.Join(' ', new[] { ProfileClaim(oidc, 128, "given_name"), ProfileClaim(oidc, 128, "family_name") }.Where(part => part is not null));
            displayName = parts is { Length: > 0 and <= 256 } ? parts : null;
        }
        if (replace || row.ExternalDisplayName is null) row.ExternalDisplayName = displayName;
        if (replace || row.ExternalPreferredUsername is null)
            row.ExternalPreferredUsername = ProfileClaim(oidc, 256, "preferred_username", "upn");
        if (replace || row.ExternalEmail is null) row.ExternalEmail = ProfileClaim(oidc, 320, "email", ClaimTypes.Email);
        var signedIn = UnixTimeClaim(oidc, "auth_time");
        if (signedIn <= UnixTimeClaim(oidc, "iat") && (row.ExternalLastSignInAtUtc is null || signedIn > row.ExternalLastSignInAtUtc))
            row.ExternalLastSignInAtUtc = signedIn;
    }

    private static DateTimeOffset? UnixTimeClaim(ClaimsIdentity oidc, string type) =>
        long.TryParse(oidc.FindFirst(type)?.Value, out var timestamp) && timestamp >= 0 && timestamp <= DateTimeOffset.MaxValue.ToUnixTimeSeconds()
            ? DateTimeOffset.FromUnixTimeSeconds(timestamp) : null;

    private static string? ProfileClaim(ClaimsIdentity oidc, int limit, params string[] types) => types
        .Select(type => oidc.FindFirst(type)?.Value.Trim())
        .FirstOrDefault(value => value is { Length: > 0 } && value.Length <= limit && !value.Any(char.IsControl));
}

public sealed record ExternalAuthorityClaim(string Type, string Value);
