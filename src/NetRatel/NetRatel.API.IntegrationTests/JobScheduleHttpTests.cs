using System.Net;
using System.Net.Http.Json;
using Microsoft.Extensions.DependencyInjection;
using NetRatel.Infrastructure.Identity.Authorization;
using NetRatel.Infrastructure.Persistence;
using NetRatel.Shared.Contracts.Jobs;
using Xunit;

[Trait("category", "integration")]
[Collection(ApiIntegrationCollection.Name)]
public sealed class JobScheduleHttpTests(ApiFactory factory)
{
    [Fact]
    public async Task Canonical_schedule_round_trips_between_replicas_and_invalid_updates_leave_the_job_unchanged()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var authority = await CurrentPermissionApiFixture.CreateAsync(factory,
            [NetRatelPermissions.JobManagement], [NetRatelPermissions.JobManagement], ct: ct);
        using var first = authority.CredentialClient();
        var agentId = Guid.NewGuid();
        await using (var setup = authority.Host.Services.CreateAsyncScope())
        {
            var db = setup.ServiceProvider.GetRequiredService<OrchestratorDbContext>();
            db.Agents.Add(new() { Id = agentId, TenantId = authority.TenantId, Name = "Synthetic scheduler agent",
                CreatedAtUtc = DateTimeOffset.UtcNow });
            await db.SaveChangesAsync(ct);
        }
        var draft = new JobScheduleDto(true, "Africa/Johannesburg", CronExpression: "  */5   * * * * ");
        using var preview = await first.PostAsJsonAsync("/api/v1/jobs/schedule/preview", new JobSchedulePreviewRequest(
            draft, authority.TenantId), ct);
        preview.EnsureSuccessStatusCode();
        var timing = (await preview.Content.ReadFromJsonAsync<JobSchedulePreviewDto>(ct))!;
        Assert.Equal(JobSchedulePresets.Every5Minutes, timing.CronExpression);
        Assert.Equal(5, timing.NextOccurrences.Count);
        Assert.All(timing.NextOccurrences, time => Assert.Equal(TimeSpan.FromHours(2), time.Local.Offset));

        using var crossTenant = await first.PostAsJsonAsync("/api/v1/jobs/schedule/preview",
            new JobSchedulePreviewRequest(draft, authority.ForeignTenantId), ct);
        Assert.Equal(HttpStatusCode.Forbidden, crossTenant.StatusCode);

        var editor = authority.LocalAccount;
        using var createdResponse = await editor.PostAsJsonAsync("/api/v1/jobs/", new CreateJobRequest(
            "Synthetic scheduled job", "/", "Original", authority.TenantId, "", ExpectedRuntimeSeconds: 120,
            GraceSeconds: 10, HardTimeoutSeconds: 130, Schedule: draft with { CronExpression = "0 8 29 FEB *" },
            AgentId: agentId), ct);
        createdResponse.EnsureSuccessStatusCode();
        var created = (await createdResponse.Content.ReadFromJsonAsync<JobDto>(ct))!;
        Assert.Equal(JobScheduleActivation.Active, created.Schedule!.Activation);

        await using var replica = authority.CreateReplica();
        using var second = authority.CredentialClient(replica);
        var path = $"/api/v1/jobs/{created.Id}";
        using var invalid = await editor.PutAsJsonAsync(path, new UpdateJobRequest(null, null, "Invalid replacement",
            null, null, ExpectedRuntimeSeconds: 600, Schedule: draft with { CronExpression = "0,59 * * * * *" }), ct);
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
        var problem = (await invalid.Content.ReadFromJsonAsync<Microsoft.AspNetCore.Mvc.ValidationProblemDetails>(ct))!;
        Assert.Contains("schedule.cronExpression", problem.Errors.Keys);

        var saved = (await editor.GetFromJsonAsync<JobDto>(path, ct))!;
        Assert.Equal("Original", saved.Description);
        Assert.Equal(120, saved.ExpectedRuntimeSeconds);
        Assert.Equal(created.Schedule.Revision, saved.Schedule!.Revision);
        Assert.Equal("0 8 29 FEB *", saved.Schedule.CronExpression);

        using var disabledResponse = await second.PutAsJsonAsync(path + "/schedule",
            new JobScheduleUpdateRequest(new(false), saved.Schedule.Revision), ct);
        disabledResponse.EnsureSuccessStatusCode();
        var disabled = (await first.GetFromJsonAsync<JobScheduleDto>(path + "/schedule", ct))!;
        Assert.False(disabled.Enabled);
        Assert.Equal(JobScheduleActivation.Disabled, disabled.Activation);
        Assert.Equal(saved.Schedule.CronExpression, disabled.CronExpression);
        Assert.Equal(saved.Schedule.TimeZoneId, disabled.TimeZoneId);
        Assert.Null(disabled.NextScheduledAtUtc);

        using var enabledResponse = await editor.PutAsJsonAsync(path + "/schedule",
            new JobScheduleUpdateRequest(new(true), disabled.Revision), ct);
        enabledResponse.EnsureSuccessStatusCode();
        var enabled = (await enabledResponse.Content.ReadFromJsonAsync<JobScheduleDto>(ct))!;
        Assert.Equal(JobScheduleActivation.Active, enabled.Activation);

        await authority.ChangeCurrentAuthorityAsync("grant", NetRatelPermissions.JobManagement, ct);
        using var deniedDisable = await second.PutAsJsonAsync(path + "/schedule",
            new JobScheduleUpdateRequest(new(false), enabled.Revision), ct);
        Assert.Equal(HttpStatusCode.Forbidden, deniedDisable.StatusCode);
        var stillActive = (await editor.GetFromJsonAsync<JobScheduleDto>(path + "/schedule", ct))!;
        Assert.Equal(JobScheduleActivation.Active, stillActive.Activation);
        Assert.Equal(enabled.Revision, stillActive.Revision);

        var original = (await editor.GetFromJsonAsync<JobDto>(path, ct))!;
        Assert.Equal("Original", original.Description);
        using var edited = await editor.PutAsJsonAsync(path, new UpdateJobRequest(null, null, "Edited short description", null, null)
            { ExpectedDefinitionRevision = original.DefinitionRevision }, ct);
        edited.EnsureSuccessStatusCode();
        var reopened = await editor.GetFromJsonAsync<JobDto>(path, ct);
        Assert.Equal("Edited short description", reopened!.Description);

        using var retired = await editor.DeleteAsync(path, ct);
        Assert.Equal(HttpStatusCode.NoContent, retired.StatusCode);
    }
}
