using System.Diagnostics;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using NetRatel.API.Services.Jobs;
using NetRatel.Application.Jobs;
using NetRatel.Application.Scripts;
using NetRatel.Infrastructure.Persistence;
using NetRatel.Infrastructure.Services;
using NetRatel.Shared.Contracts.Jobs;
using NetRatel.Shared.Contracts.Tasks;
using Xunit;

namespace NetRatel.Tests.API;

public sealed partial class JobAggregatePostgresTests
{
    [Fact]
    [Trait("category", "manual-integration")]
    public async Task Scoped_library_revision_requires_review_before_rerun_and_scheduled_dispatch()
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromMinutes(2));
        var ct = deadline.Token;
        await using var h = await AggregateHarness.CreateAsync(await postgres.CreateOrchestratorDatabaseAsync(ct), 1, ct, providerInputs: true);
        await using var setup = h.Services.CreateAsyncScope();
        var db = setup.ServiceProvider.GetRequiredService<OrchestratorDbContext>();
        var scripts = new ScriptService(db);
        var jobs = setup.ServiceProvider.GetRequiredService<IJobDefinitionService>();
        const string failure = "printf fixture-output; printf fixture-error >&2; exit 1";
        const string repaired = "printf fixture-repaired";
        const string scheduledContent = "printf fixture-scheduled";
        var shared = await scripts.CreateAsync(new("Shared fixture", "/Linux/", null, failure, "Bash", null), ct);
        var source = (await scripts.CopySharedAsync(shared.Id, 7, shared.SourceRevision, null, null, ct))!;
        var job = await jobs.CreateAsync(new CreateJobDefinitionCommand("Scoped fixture", "/Ops/", null, 7, ""), ct);
        await jobs.AddStepAsync(new(job.Id, null, JobStepKind.LibraryScript, null, null, source.Id, null, true), ct);
        await jobs.UpdateAsync(new UpdateJobDefinitionCommand(job.Id, null, null, null, null, null)
        {
            Target = JobTargetDefinition.FromLegacy(h.AgentIds[0]), ExecutionPolicy = new JobExecutionPolicy(1)
        }, ct);

        var request = new RunJobRequest("synthetic-manager", null, null);
        var oldReview = await ReviewScopedRunAsync(h, job.Id, request, ct);
        Assert.Equal(h.AgentIds[0], Assert.Single(oldReview.Nodes).AgentId);
        var confirmed = request with { ExpectedTargetPlanDigest = oldReview.ComputeDigest() };
        var oldRun = await StartScopedRunAsync(h, job.Id, confirmed, ct);
        await ExecuteScopedFixtureAsync(h, oldRun.Id, failure, 1, "fixture-output", "fixture-error", ct);

        source = (await scripts.UpdateAsync(new(source.Id, null, null, null, repaired, null, null, source.SourceRevision), ct))!;
        Assert.Equal(failure, (await scripts.GetLibraryScriptAsync(shared.Id, ScriptLibraryQuery.Shared, ct))!.Content);
        await Assert.ThrowsAsync<JobTargetValidationException>(() => StartScopedRunAsync(h, job.Id, confirmed, ct));
        var updatedReview = await ReviewScopedRunAsync(h, job.Id, request, ct);
        Assert.NotEqual(oldReview.DefinitionDigest, updatedReview.DefinitionDigest);
        var newRun = await StartScopedRunAsync(h, job.Id, request with { ExpectedTargetPlanDigest = updatedReview.ComputeDigest() }, ct);
        await ExecuteScopedFixtureAsync(h, newRun.Id, repaired, 0, "fixture-repaired", "", ct);

        var approvedSchedule = await MakeScopedScheduleDueAsync(h, job.Id, false, ct);
        await scripts.UpdateAsync(new(source.Id, null, null, null, scheduledContent, null, null, source.SourceRevision), ct);
        await DispatchScheduleAsync(h, Assert.Single(await ClaimAsync(h, ct)), ct);
        var rejected = await db.JobScheduleOccurrences.AsNoTracking().SingleAsync(row => row.Revision == approvedSchedule.Revision, ct);
        Assert.Equal("schedule_script_review_required", rejected.Reason);
        Assert.Null(rejected.ParentRunId);

        var reauthorized = await MakeScopedScheduleDueAsync(h, job.Id, true, ct);
        await DispatchScheduleAsync(h, Assert.Single(await ClaimAsync(h, ct)), ct);
        var occurrence = await db.JobScheduleOccurrences.AsNoTracking().SingleAsync(row => row.Revision == reauthorized.Revision, ct);
        Assert.Equal(JobScheduleOutcome.Admitted, occurrence.Outcome);
        await ExecuteScopedFixtureAsync(h, checked((ulong)occurrence.ParentRunId!.Value), scheduledContent, 0, "fixture-scheduled", "", ct);

        var schedules = setup.ServiceProvider.GetRequiredService<JobScheduleConfiguration>();
        var daily = await schedules.UpdateScheduleAsync(job.Id, 7, ScheduleOwner,
            new(true, "Africa/Johannesburg", CronExpression: "0 6 * * *"), false, true, reauthorized.Revision, ct);
        Assert.Equal("Africa/Johannesburg", daily!.TimeZoneId);
        Assert.Equal(TimeSpan.FromHours(4), daily.NextScheduledAtUtc!.Value.UtcDateTime.TimeOfDay);
        var disabled = await schedules.UpdateScheduleAsync(job.Id, 7, ScheduleOwner, new(false), false, false, daily.Revision, ct);
        Assert.Equal(JobScheduleActivation.Disabled, disabled!.Activation);
        Assert.Null(disabled.NextScheduledAtUtc);
        Assert.Empty(await ClaimAsync(h, ct));
    }

    private static async Task<JobResolvedTargetPlan> ReviewScopedRunAsync(AggregateHarness h, ulong jobId, RunJobRequest request, CancellationToken ct)
    {
        await using var scope = h.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<JobAggregateOrchestrator>().PlanAsync(jobId, request, ct);
    }

    private static async Task<JobRunInfo> StartScopedRunAsync(AggregateHarness h, ulong jobId, RunJobRequest request, CancellationToken ct)
    {
        await using var scope = h.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<IAkkaJobAuthorityService>().StartAsync(jobId, request, ct);
    }

    private static async Task<JobScheduleDto> MakeScopedScheduleDueAsync(AggregateHarness h, ulong jobId, bool reauthorize, CancellationToken ct)
    {
        await using var scope = h.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<OrchestratorDbContext>();
        var schedules = scope.ServiceProvider.GetRequiredService<JobScheduleConfiguration>();
        var clock = scope.ServiceProvider.GetRequiredService<JobScheduleClock>();
        var due = DateTimeOffset.FromUnixTimeSeconds((await clock.GetUtcNowAsync(ct)).ToUnixTimeSeconds());
        var seconds = due.Second % 30;
        var schedule = await schedules.UpdateScheduleAsync(jobId, 7, ScheduleOwner,
            new(true, "UTC", CronExpression: FormattableString.Invariant($"{seconds},{seconds + 30} * * * * *")), false, reauthorize, null, ct);
        Assert.Equal(JobScheduleActivation.Active, schedule!.Activation);
        await db.Jobs.Where(job => job.Id == (long)jobId).ExecuteUpdateAsync(set => set.SetProperty(job => job.NextScheduledAtUtc, due), ct);
        return schedule;
    }

    private static async Task ExecuteScopedFixtureAsync(AggregateHarness h, ulong parentId, string expectedScript,
        int exitCode, string stdout, string stderr, CancellationToken ct)
    {
        await h.ConnectAgentAsync(h.AgentIds[0], ct);
        await h.FillAsync(parentId, ct);
        var (child, dispatch) = Assert.Single(h.Gateway.Active);
        var payload = JsonSerializer.Deserialize<ExecLibraryScriptPayload>(dispatch.PayloadJson!);
        Assert.Equal(expectedScript, payload!.ScriptContent);
        var start = new ProcessStartInfo("bash") { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        start.ArgumentList.Add("-c");
        start.ArgumentList.Add(expectedScript);
        using var process = Process.Start(start) ?? throw new InvalidOperationException("The disposable fixture could not start.");
        var output = process.StandardOutput.ReadToEndAsync(ct);
        var errors = process.StandardError.ReadToEndAsync(ct);
        try { await process.WaitForExitAsync(ct); }
        finally { if (!process.HasExited) process.Kill(entireProcessTree: true); }
        Assert.Equal(exitCode, process.ExitCode);
        var receivedOutput = await output;
        var receivedErrors = await errors;
        Assert.Equal(stdout, receivedOutput);
        Assert.Equal(stderr, receivedErrors);

        await h.ReceiptAsync(child, exitCode == 0 ? JobGatewayLifecycleStatus.Completed : JobGatewayLifecycleStatus.Failed,
            JsonSerializer.Serialize(new { stdout = receivedOutput, stderr = receivedErrors, exitCode = process.ExitCode }), ct);
        await h.FillAsync(parentId, ct);
        Assert.Equal(exitCode == 0 ? JobRunState.Succeeded : JobRunState.Failed, (await h.ReadAsync(parentId, ct)).Status);
        await using var scope = h.Services.CreateAsyncScope();
        var run = await scope.ServiceProvider.GetRequiredService<IJobRunService>().GetDetailsAsync(child, ct);
        var activity = Assert.Single(run!.Activities);
        Assert.Equal(exitCode, activity.ExitCode);
        using var result = JsonDocument.Parse(activity.ResultJson!);
        Assert.Equal(stdout, result.RootElement.GetProperty("stdout").GetString());
        Assert.Equal(stderr, result.RootElement.GetProperty("stderr").GetString());
    }
}
