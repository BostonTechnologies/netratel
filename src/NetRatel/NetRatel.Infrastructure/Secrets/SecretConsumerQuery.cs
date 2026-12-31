using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using NetRatel.Application.Secrets;
using NetRatel.Shared.Contracts.Jobs;
using NetRatel.Infrastructure.Persistence;
using static NetRatel.Infrastructure.Secrets.SecretProviderValidation;

namespace NetRatel.Infrastructure.Secrets;

internal static class SecretConsumerQuery
{
    public static async Task LockTenantAsync(OrchestratorDbContext db, int tenantId, CancellationToken ct, bool requireTenant = true)
    {
        var locked = await db.Database.SqlQuery<int>($"""
            SELECT "Id" AS "Value" FROM "Tenants" WHERE "Id" = {tenantId} FOR UPDATE
            """).SingleOrDefaultAsync(ct);
        if (locked == 0 && requireTenant)
            throw Missing();
    }

    public static async Task RequireUnusedProfileAsync(OrchestratorDbContext db, int tenantId, Guid profileId, CancellationToken ct)
    {
        // Definition reads respect retirement. A dormant Job or a fallback account
        // is still a consumer, even before its first run. Keep Job and client
        // identifiers out of errors returned to a vault-only administrator.
        var key = profileId.ToString("D");
        var policies = db.Jobs.AsNoTracking()
            .Where(job => job.TenantId == tenantId && job.ExecutionPolicyJson != null && job.ExecutionPolicyJson.Contains(key))
            .Select(job => job.ExecutionPolicyJson!).AsAsyncEnumerable();
        await foreach (var json in policies.WithCancellation(ct))
        {
            if (JsonSerializer.Deserialize(json, JobTargetJsonContext.Default.JobExecutionPolicy)?.RunAs?.CredentialProfileId == profileId)
                throw new SecretProviderException(SecretProviderFailure.InUse,
                    "A saved Job uses this profile. Change its Run as setting before removing the profile.");
        }

        if (await db.Agents.AsNoTracking().AnyAsync(agent => agent.TenantId == tenantId &&
                (agent.DefaultJobCredentialProfileId == profileId || agent.DefaultTerminalCredentialProfileId == profileId), ct))
            throw new SecretProviderException(SecretProviderFailure.InUse,
                "A client uses this profile as a Job or Terminal default. Change the default before removing the profile.");
    }

    public static async Task<bool> HasConsumersAsync(OrchestratorDbContext db, int tenantId, Guid connectionId, string? locator,
        CancellationToken ct) => await Profiles(db, tenantId, connectionId, locator).AnyAsync(ct) ||
        await Jobs(db, tenantId, connectionId, locator).AnyAsync(ct) ||
        await HasActiveRunsAsync(db, tenantId, connectionId, locator, ct);

    public static async Task<string[]> FindConsumersAsync(OrchestratorDbContext db, int tenantId, Guid connectionId, string locator,
        CancellationToken ct)
    {
        var known = await Profiles(db, tenantId, connectionId, locator).Select(x => x.DisplayName)
            .Union(Jobs(db, tenantId, connectionId, locator).Select(_ => "Job parameter")).OrderBy(x => x).Take(20).ToArrayAsync(ct);
        return await HasActiveRunsAsync(db, tenantId, connectionId, locator, ct) ? ["Active job run", .. known.Take(19)] : known;
    }

    private static Task<bool> HasActiveRunsAsync(OrchestratorDbContext db, int tenantId, Guid connectionId, string? locator, CancellationToken ct) =>
        db.Database.SqlQuery<bool>($"""
            SELECT EXISTS (
                SELECT 1 FROM "JobAggregateControls" control
                JOIN "JobRuns" run ON run."Id" = control."ParentRunId"
                CROSS JOIN LATERAL jsonb_array_elements(control."ProviderInputBindingsJson"::jsonb) binding
                WHERE run."TenantId" = {tenantId} AND control."TerminalReadyAtUtc" IS NULL
                  AND binding->'reference'->>'connectionId' = {connectionId.ToString("D")}
                  AND ({locator}::text IS NULL OR binding->'reference'->>'locator' = {locator})
            ) AS "Value"
            """).SingleAsync(ct);

    private static IQueryable<JobParameterDefinition> Jobs(OrchestratorDbContext db, int tenantId, Guid connectionId, string? locator) =>
        db.JobParameters.AsNoTracking().Where(parameter => parameter.Job.TenantId == tenantId &&
            parameter.ProviderDefaultConnectionId == connectionId && (locator == null || parameter.ProviderDefaultLocator == locator));

    private static IQueryable<CredentialProfileRecord> Profiles(OrchestratorDbContext db, int tenantId, Guid connectionId,
        string? locator) => db.CredentialProfiles.AsNoTracking().Where(profile => profile.TenantId == tenantId &&
            (profile.UsernameConnectionId == connectionId && (locator == null || profile.UsernameLocator == locator) ||
             profile.PasswordConnectionId == connectionId && (locator == null || profile.PasswordLocator == locator)));
}
