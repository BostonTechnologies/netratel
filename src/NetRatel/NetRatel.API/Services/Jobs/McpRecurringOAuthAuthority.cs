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
    public Task ObserveAsync(McpOperatorDelegation delegation, CancellationToken ct) =>
        delegation.IngressCredentialId is null && delegation.Resource is { } resource && delegation.Instance is { } instance
            ? ObserveAsync(delegation.Identity, resource, instance, delegation.ServicePrincipal, false, ct)
            : Task.CompletedTask;

    internal async Task ObserveAsync(McpOperatorDelegationIdentity actor, string resource, string instance,
        string service, bool sensor, CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        if (!db.Database.IsNpgsql() || actor.ExternalIssuer is not { } issuer ||
            actor.ExternalIssuedAtUtc is not { } issued || actor.ExternalExpiresAtUtc is not { } expires ||
            issued > now || expires <= now || expires <= issued)
            return;

        var maxExpiry = issued.AddHours(1);
        // A sensor observation is a veto against an independently verified
        // directory grant, never a grant by itself. Keep it until even the
        // latest older directory grant must have expired. Transient tests
        // additionally check the verified request's own expiry.
        if (sensor || expires > maxExpiry) expires = maxExpiry;
        if (expires <= now) return;

        var key = IdentityKey(issuer, actor.Subject, actor.ClientId, actor.AuthorizedParty, resource, instance, service, sensor);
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

    internal sealed record Observation(DateTimeOffset IssuedAtUtc, McpOperatorPrincipal? Principal);

    internal async Task<Observation?> ReadSensorAsync(string issuer, string subject, string? client, string? party,
        string resource, string instance, string service, CancellationToken ct)
    {
        var key = IdentityKey(issuer, subject, client, party, resource, instance, service, sensor: true);
        var row = await db.Set<McpRecurringOAuthAuthorityRecord>().AsNoTracking()
            .SingleOrDefaultAsync(entry => entry.IdentityKey == key, ct).ConfigureAwait(false);
        if (row is null) return null;
        var now = clock.GetUtcNow();
        if (row.ExpiresAtUtc <= now || row.IssuedAtUtc > now ||
            JsonSerializer.Deserialize<AuthorityFacts>(row.ClaimsJson) is not { Groups: not null, Roles: not null, Scopes: not null } facts)
            return new(row.IssuedAtUtc, null);
        return new(row.IssuedAtUtc, new(subject, client, party, facts.Groups.ToHashSet(StringComparer.Ordinal),
            facts.Roles.ToHashSet(StringComparer.Ordinal), facts.Scopes.ToHashSet(StringComparer.Ordinal), service));
    }

    internal Task ClearExpiredClaimsAsync(CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        return db.Set<McpRecurringOAuthAuthorityRecord>().Where(row => row.ExpiresAtUtc <= now && row.ClaimsJson != "{}")
            .ExecuteUpdateAsync(update => update.SetProperty(row => row.ClaimsJson, "{}"), ct);
    }

    private static string IdentityKey(string issuer, string subject, string? client, string? party, string resource,
        string instance, string service, bool sensor = false)
    {
        // Sensor observations must never renew a job schedule or vice versa.
        string?[] key = [issuer, subject, client, party, resource, instance, service];
        if (sensor) key = [.. key, "sensor"];
        return Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(key)));
    }

    private sealed record AuthorityFacts(string[] Groups, string[] Roles, string[] Scopes);
}
