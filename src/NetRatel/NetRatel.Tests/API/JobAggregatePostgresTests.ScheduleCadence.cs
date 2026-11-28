using System.Diagnostics;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NetRatel.API.Services.Jobs;
using NetRatel.Application.Jobs;
using NetRatel.Application.Presence;
using NetRatel.Infrastructure.Persistence;
using NetRatel.Shared.Contracts.Jobs;
using NetRatel.Shared.Contracts.Tasks;
using Xunit;

namespace NetRatel.Tests.API;

public sealed partial class JobAggregatePostgresTests
{
    [Fact]
    [Trait("category", "manual-integration")]
    public async Task Scheduled_health_check_measures_real_time_cadences_and_skips_a_slow_execution()
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromMinutes(18));
        var ct = deadline.Token;
        await using var h = await AggregateHarness.CreateAsync(await postgres.CreateOrchestratorDatabaseAsync(ct), 1, ct);
        var slow = 0;
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        await using var endpoint = builder.Build();
        endpoint.MapGet("/health", async (CancellationToken request) =>
        {
            // Hold the real synthetic HTTP response across the intervening
            // thirty-second boundary in this opt-in cadence fixture.
            if (Volatile.Read(ref slow) != 0) await Task.Delay(TimeSpan.FromSeconds(45), request);
            return "healthy";
        });
        await endpoint.StartAsync(ct);
        var uri = new Uri(new Uri(endpoint.Urls.Single()), "/health");
        var command = $"curl --fail --silent --show-error --max-time 55 {uri.AbsoluteUri}";

        await using (var setup = h.Services.CreateAsyncScope())
        {
            var db = setup.ServiceProvider.GetRequiredService<OrchestratorDbContext>();
            var job = await db.Jobs.SingleAsync(ct);
            job.Name = "Synthetic loopback HTTP health check";
            job.TargetJson = JsonSerializer.Serialize(new JobTargetDefinition
            {
                Source = JobTargetSource.ExplicitNodes, AgentIds = [h.AgentIds[0]]
            });
            var steps = await db.JobSteps.OrderBy(step => step.Ordinal).ToArrayAsync(ct);
            steps[0].Command = command;
            steps[1].Enabled = false;
            await db.SaveChangesAsync(ct);
        }

        var scopes = h.Services.GetRequiredService<IServiceScopeFactory>();
        using var first = new JobScheduleWorker(scopes, TimeProvider.System,
            Options.Create(new JobScheduleSettings()), NullLogger<JobScheduleWorker>.Instance);
        using var second = new JobScheduleWorker(scopes, TimeProvider.System,
            Options.Create(new JobScheduleSettings()), NullLogger<JobScheduleWorker>.Instance);
        using var restarted = new JobScheduleWorker(scopes, TimeProvider.System,
            Options.Create(new JobScheduleSettings()), NullLogger<JobScheduleWorker>.Instance);

        var baseline = await SaveHealthScheduleAsync(h, JobSchedulePresets.Every30Seconds, ct);
        var last = DateTimeOffset.UnixEpoch;
        var timings = new List<ScheduledJobRunDto>(20);
        var parents = new HashSet<ulong>();
        await first.StartAsync(ct);
        await second.StartAsync(ct);
        try
        {
            for (var sample = 0; sample < 20; sample++)
            {
                if (sample == 10) await first.StopAsync(ct);
                if (sample == 12) await restarted.StartAsync(ct);
                var occurrence = await WaitForScheduleOutcomeAsync(h, baseline.Revision, last, ct);
                Assert.Equal(JobScheduleOutcome.Admitted, occurrence.Outcome);
                Assert.True(parents.Add(occurrence.ParentRunId!.Value));
                if (sample != 0) Assert.Equal(last.AddSeconds(30), occurrence.ScheduledAtUtc);
                last = occurrence.ScheduledAtUtc;
                timings.Add(await RunHealthOccurrenceAsync(h, occurrence.ParentRunId.Value, command, ct));
            }

            var dispatch = timings.Select(timing => timing.DispatchLagSeconds).Order().ToArray();
            var starts = timings.Select(timing => timing.ExecutionStartLagSeconds!.Value).Order().ToArray();
            var p95 = dispatch[(int)Math.Ceiling(dispatch.Length * 0.95) - 1];
            var startP95 = starts[(int)Math.Ceiling(starts.Length * 0.95) - 1];
            TestContext.Current.TestOutputHelper?.WriteLine(FormattableString.Invariant(
                $"Healthy single-job workload, two worker instances, 20 occurrences: dispatch p95 {p95:F3}s max {dispatch[^1]:F3}s; execution-start p95 {startP95:F3}s max {starts[^1]:F3}s."));
            Assert.InRange(p95, 0, 5);
            Assert.InRange(dispatch[^1], 0, 10);

            var fiveMinute = await SaveHealthScheduleAsync(h, JobSchedulePresets.Every5Minutes, ct);
            var fiveMinuteOccurrence = await WaitForScheduleOutcomeAsync(h, fiveMinute.Revision, last, ct);
            Assert.Equal(JobScheduleOutcome.Admitted, fiveMinuteOccurrence.Outcome);
            Assert.Equal(fiveMinute.NextScheduledAtUtc, fiveMinuteOccurrence.ScheduledAtUtc);
            Assert.Equal(0, fiveMinuteOccurrence.ScheduledAtUtc.Minute % 5);
            await RunHealthOccurrenceAsync(h, fiveMinuteOccurrence.ParentRunId!.Value, command, ct);

            Volatile.Write(ref slow, 1);
            var slowSchedule = await SaveHealthScheduleAsync(h, JobSchedulePresets.Every30Seconds, ct);
            var slowOccurrence = await WaitForScheduleOutcomeAsync(h, slowSchedule.Revision, last, ct);
            Assert.Equal(JobScheduleOutcome.Admitted, slowOccurrence.Outcome);
            var running = RunHealthOccurrenceAsync(h, slowOccurrence.ParentRunId!.Value, command, ct);
            var overlap = await WaitForScheduleOutcomeAsync(h, slowSchedule.Revision, slowOccurrence.ScheduledAtUtc, ct);
            Assert.Equal(JobScheduleOutcome.OverlapSkipped, overlap.Outcome);
            Assert.Null(overlap.ParentRunId);
            await running;

            await using var proof = h.Services.CreateAsyncScope();
            var db = proof.ServiceProvider.GetRequiredService<OrchestratorDbContext>();
            var baselineRows = await db.JobScheduleOccurrences.AsNoTracking().Where(row => row.Revision == baseline.Revision).ToArrayAsync(ct);
            Assert.Equal(20, baselineRows.Length);
            Assert.All(baselineRows, row => Assert.Equal(JobScheduleOutcome.Admitted, row.Outcome));
            Assert.Equal(22, await db.JobRuns.CountAsync(row => row.IsAggregate, ct));
        }
        finally
        {
            await first.StopAsync(CancellationToken.None);
            await second.StopAsync(CancellationToken.None);
            await restarted.StopAsync(CancellationToken.None);
            await endpoint.StopAsync(CancellationToken.None);
        }
    }

    private static async Task<JobScheduleDto> SaveHealthScheduleAsync(AggregateHarness h, string cron, CancellationToken ct)
    {
        await using var scope = h.Services.CreateAsyncScope();
        return (await scope.ServiceProvider.GetRequiredService<JobScheduleConfiguration>().UpdateScheduleAsync(41, 7,
            ScheduleOwner, new(true, "UTC", CronExpression: cron), false, false, null, ct))!;
    }

    private static async Task<JobScheduleOccurrenceDto> WaitForScheduleOutcomeAsync(AggregateHarness h, long revision,
        DateTimeOffset after, CancellationToken ct)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
        do
        {
            await using var scope = h.Services.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<OrchestratorDbContext>();
            var row = await db.JobScheduleOccurrences.AsNoTracking()
                .Where(row => row.JobId == 41 && row.Revision == revision && row.ScheduledAtUtc > after &&
                    row.Outcome != JobScheduleOutcome.Claimed)
                .OrderBy(row => row.ScheduledAtUtc).FirstOrDefaultAsync(ct);
            if (row is not null) return row.ToDto();
        } while (await timer.WaitForNextTickAsync(ct));
        throw new InvalidOperationException("The cadence fixture stopped before receiving its outcome.");
    }

    private static async Task<ScheduledJobRunDto> RunHealthOccurrenceAsync(AggregateHarness h, ulong parent,
        string expectedCommand, CancellationToken ct)
    {
        await h.ConnectAgentAsync(h.AgentIds[0], ct);
        await h.FillAsync(parent, ct);
        var (child, dispatch) = Assert.Single(h.Gateway.Active);
        var command = JsonSerializer.Deserialize<ExecShellCommandPayload>(dispatch.PayloadJson, new JsonSerializerOptions(JsonSerializerDefaults.Web))!.Command;
        Assert.Equal(expectedCommand, command);
        var start = new ProcessStartInfo("bash") { RedirectStandardOutput = true, UseShellExecute = false };
        start.ArgumentList.Add("-c");
        start.ArgumentList.Add(expectedCommand);
        using var curl = Process.Start(start) ?? throw new InvalidOperationException("The synthetic HTTP command could not start.");
        try
        {
            h.Clock.Reset();
            await h.ReceiptAsync(child, JobGatewayLifecycleStatus.Started, "{}", ct);
            h.Gateway.Active[child] = dispatch with
            {
                NextVersion = dispatch.NextVersion + 1, NextSequence = dispatch.NextSequence + 1
            };
            await h.FillAsync(parent, ct);
            var outputTask = curl.StandardOutput.ReadToEndAsync(ct);
            var store = h.Services.GetRequiredService<IClientConnectionEpochStore>();
            var exit = curl.WaitForExitAsync(ct);
            using var heartbeat = new PeriodicTimer(TimeSpan.FromSeconds(15));
            var sequence = 1UL;
            while (!exit.IsCompleted)
            {
                var tick = heartbeat.WaitForNextTickAsync(ct).AsTask();
                if (await Task.WhenAny(exit, tick) == exit) break;
                if (!await tick) break;
                var renewal = await store.RecordHeartbeatAsync(new(dispatch.ExpectedOwner!.Value, ++sequence,
                    TimeProvider.System.GetUtcNow()), ct);
                Assert.Equal(OwnershipDisposition.Accepted, renewal.Disposition);
            }
            await exit;
            var output = await outputTask;
            Assert.Equal(0, curl.ExitCode);
            Assert.Equal("healthy", output);
            h.Clock.Reset();
            await h.SucceedNodeAsync(child, ct);
            await h.FillAsync(parent, ct);
            var run = await h.ReadAsync(parent, ct);
            Assert.Equal(JobRunState.Succeeded, run.Status);
            var timing = Assert.IsType<ScheduledJobRunDto>(run.Scheduling);
            Assert.NotNull(timing.ExecutionStartedAtUtc);
            return timing;
        }
        finally
        {
            if (!curl.HasExited) curl.Kill(entireProcessTree: true);
        }
    }
}
