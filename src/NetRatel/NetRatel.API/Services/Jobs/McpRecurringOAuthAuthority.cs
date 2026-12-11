using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using NetRatel.Application.Operations;
using NetRatel.Infrastructure.Persistence;
using NetRatel.Shared.Operations;

namespace NetRatel.API.Services.Jobs;

/// <summary>Replaces the provider's bounded authority facts on authenticated OAuth ingress.</summary>
public sealed class McpRecurringOAuthAuthority(OrchestratorDbContext db, TimeProvider clock)
{
    public async Task ObserveAsync(McpOperatorDelegation delegation, CancellationToken ct)
    {
        var actor = delegation.Identity;
        var now = clock.GetUtcNow();
        if (!db.Database.IsNpgsql() || delegation.IngressCredentialId is not null || actor.ExternalIssuer is not { } issuer ||
            delegation.Resource is not { } resource || delegation.Instance is not { } instance ||
            actor.ExternalIssuedAtUtc is not { } issued || actor.ExternalExpiresAtUtc is not { } expires ||
            issued > now || expires <= now || expires <= issued)
            return;

        var maxExpiry = issued.AddHours(1);
        if (expires > maxExpiry) expires = maxExpiry;
        if (expires <= now) return;

        var key = IdentityKey(issuer, actor.Subject, actor.ClientId, actor.AuthorizedParty, resource, instance, delegation.ServicePrincipal);
        var claims = new AuthorityFacts(actor.Groups.ToArray(), actor.Roles.ToArray(), actor.Scopes.ToArray());
        var json = JsonSerializer.Serialize(claims);
        // On equal issuance times retain only facts common to both tokens.
        // A replay of an older still-valid token cannot restore a withdrawn grant.
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO "McpRecurringOAuthAuthorities" ("IdentityKey", "IssuedAtUtc", "ExpiresAtUtc", "ClaimsJson")
                VALUES ({key}, {issued}, {expires}, {json})
            ON CONFLICT ("IdentityKey") DO UPDATE SET
                "IssuedAtUtc" = EXCLUDED."IssuedAtUtc",
                "ExpiresAtUtc" = CASE WHEN EXCLUDED."IssuedAtUtc" = "McpRecurringOAuthAuthorities"."IssuedAtUtc"
                    THEN LEAST(EXCLUDED."ExpiresAtUtc", "McpRecurringOAuthAuthorities"."ExpiresAtUtc")
                    ELSE EXCLUDED."ExpiresAtUtc" END,
                "ClaimsJson" = CASE WHEN EXCLUDED."IssuedAtUtc" = "McpRecurringOAuthAuthorities"."IssuedAtUtc"
                    THEN (SELECT jsonb_object_agg(fact.key,
                        (SELECT COALESCE(jsonb_agg(value ORDER BY value), '[]'::jsonb)
                         FROM jsonb_array_elements(fact.value) val(value)
                         WHERE ("McpRecurringOAuthAuthorities"."ClaimsJson"::jsonb -> fact.key) @> jsonb_build_array(val.value)))
                        FROM jsonb_each(EXCLUDED."ClaimsJson"::jsonb) fact)::text
                    ELSE EXCLUDED."ClaimsJson" END
            WHERE EXCLUDED."IssuedAtUtc" >= "McpRecurringOAuthAuthorities"."IssuedAtUtc"
            """, ct);
    }

    internal async Task<McpOperatorPrincipal?> ReadAsync(JobScheduleMcpBinding binding, CancellationToken ct)
    {
        var key = IdentityKey(binding.ExternalIssuer!, binding.Subject, binding.ClientId, binding.AuthorizedParty,
            binding.Resource, binding.Instance, binding.ServicePrincipal);
        var now = clock.GetUtcNow();
        var json = await db.Set<McpRecurringOAuthAuthorityRecord>().AsNoTracking()
            .Where(row => row.IdentityKey == key && row.ExpiresAtUtc > now && row.IssuedAtUtc <= now)
            .Select(row => row.ClaimsJson).SingleOrDefaultAsync(ct);
        if (json is null || JsonSerializer.Deserialize<AuthorityFacts>(json) is not { } facts) return null;
        return new(binding.Subject, binding.ClientId, binding.AuthorizedParty, facts.Groups.ToHashSet(StringComparer.Ordinal),
            facts.Roles.ToHashSet(StringComparer.Ordinal), facts.Scopes.ToHashSet(StringComparer.Ordinal), binding.ServicePrincipal);
    }

    internal Task ClearExpiredClaimsAsync(CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        return db.Set<McpRecurringOAuthAuthorityRecord>().Where(row => row.ExpiresAtUtc <= now && row.ClaimsJson != "{}")
            .ExecuteUpdateAsync(update => update.SetProperty(row => row.ClaimsJson, "{}"), ct);
    }

    private static string IdentityKey(string issuer, string subject, string? client, string? party, string resource,
        string instance, string service) => Convert.ToHexString(SHA256.HashData(
        JsonSerializer.SerializeToUtf8Bytes(new[] { issuer, subject, client, party, resource, instance, service })));

    private sealed record AuthorityFacts(string[] Groups, string[] Roles, string[] Scopes);
}
