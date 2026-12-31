using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using NetRatel.Application.Jobs;
using NetRatel.Application.Secrets;
using NetRatel.Infrastructure.Persistence;
using NetRatel.Infrastructure.Services;
using NetRatel.Shared.Contracts.Jobs;
using NetRatel.Shared.Contracts.Secrets;
using Xunit;

namespace NetRatel.Tests.Infrastructure;

public sealed partial class TenantSecretVaultPostgresTests
{
    [Fact]
    public async Task Saved_job_and_client_defaults_block_profile_removal_until_detached()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var services = await CreateServicesAsync(ct);
        await using var scope = services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<OrchestratorDbContext>();
        var vault = scope.ServiceProvider.GetRequiredService<ITenantSecretService>();
        var jobs = new JobDefinitionService(db);
        var tenant = new Tenant { Name = "Profile consumers" };
        db.Tenants.Add(tenant);
        await db.SaveChangesAsync(ct);
        var agent = new Agent { Id = Guid.NewGuid(), TenantId = tenant.Id };
        db.Agents.Add(agent);
        await db.SaveChangesAsync(ct);
        var profile = await vault.SaveProfileAsync(tenant.Id, null,
            new("Saved account", ExecutionIdentityMode.UnixPrivilegedLocal, "fixture", null, null, null,
                new([agent.Id], "1001", true, true), null), ct);

        var command = new CreateJobDefinitionCommand("Dormant fixture", "/", null, tenant.Id, "", AgentId: agent.Id)
        {
            ExecutionPolicy = new JobExecutionPolicy { RunAs = new(profile.Mode, profile.Id) }
        };
        var job = await jobs.CreateAsync(command, ct);
        await RequireInUseAsync("Job");
        Assert.Empty(await db.JobRuns.AsNoTracking().Where(run => run.JobId == (long)job.Id).ToArrayAsync(ct));
        Assert.NotNull(await jobs.DeleteAsync(job.Id, ct));
        agent.DefaultJobCredentialProfileId = profile.Id;
        await db.SaveChangesAsync(ct);
        await RequireInUseAsync("client");
        agent.DefaultJobCredentialProfileId = null;
        agent.DefaultTerminalCredentialProfileId = profile.Id;
        await db.SaveChangesAsync(ct);
        await RequireInUseAsync("client");
        agent.DefaultTerminalCredentialProfileId = null;
        await db.SaveChangesAsync(ct);
        await vault.DeleteProfileAsync(tenant.Id, profile.Id, profile.Revision, ct);
        Assert.Empty(await vault.ListProfilesAsync(tenant.Id, ct));
        Assert.NotNull((await db.Jobs.IgnoreQueryFilters().SingleAsync(x => x.Id == (long)job.Id, ct)).DeletedAtUtc);

        var stale = await Assert.ThrowsAsync<JobTargetValidationException>(() => jobs.CreateAsync(command, ct));
        Assert.Equal(409, stale.StatusCode);
        var plain = await jobs.CreateAsync(command with { ExecutionPolicy = null }, ct);
        var update = new UpdateJobDefinitionCommand(plain.Id, null, null, null, null, null) { ExecutionPolicy = command.ExecutionPolicy };
        await Assert.ThrowsAsync<JobTargetValidationException>(() => jobs.UpdateAsync(update, ct));
        Assert.Null((await jobs.GetAsync(plain.Id, ct))!.ExecutionPolicy);

        async Task RequireInUseAsync(string kind)
        {
            var error = await Assert.ThrowsAsync<SecretProviderException>(() =>
                vault.DeleteProfileAsync(tenant.Id, profile.Id, profile.Revision, ct));
            Assert.Equal(SecretProviderFailure.InUse, error.Reason);
            Assert.Contains(kind, error.Message, StringComparison.OrdinalIgnoreCase);
            Assert.Equal(profile.Revision, (await vault.GetProfileAsync(tenant.Id, profile.Id, ct)).Revision);
        }
    }
}
