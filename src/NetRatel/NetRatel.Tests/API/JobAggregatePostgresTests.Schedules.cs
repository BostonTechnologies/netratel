using System.Collections.Concurrent;
using System.Security.Claims;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NetRatel.API.Services.Jobs;
using NetRatel.Application.Jobs;
using NetRatel.Infrastructure.Persistence;
using NetRatel.Shared.Contracts.Jobs;
using NetRatel.Shared.Contracts.Tasks;
using Xunit;

namespace NetRatel.Tests.API;

public sealed partial class JobAggregatePostgresTests
{
    private static readonly ClaimsPrincipal ScheduleOwner = new(new ClaimsIdentity(
        [new("netratel_principal_id", "synthetic-manager")], "fixture"));

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Scheduled_and_manual_workers_use_frozen_defaults_and_keep_protected_inputs_redacted(bool ha)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var h = await AggregateHarness.CreateAsync(await postgres.CreateOrchestratorDatabaseAsync(ct), 1, ct);
        if (ha) await UseHaGroupAsync(h, 2, ct);
        await using var setup = h.Services.CreateAsyncScope();
        var db = setup.ServiceProvider.GetRequiredService<OrchestratorDbContext>();
        if (!ha)
            await db.Jobs.ExecuteUpdateAsync(edit => edit.SetProperty(job => job.TargetJson, (string?)null)
                .SetProperty(job => job.AgentId, h.AgentIds[0]).SetProperty(job => job.ExecutionPolicyJson, (string?)null), ct);
        await db.JobSteps.Where(step => step.Ordinal == 1).ExecuteUpdateAsync(edit =>
            edit.SetProperty(step => step.Command, "printf '%s' '@option.uri@'"), ct);
        await db.JobSteps.Where(step => step.Ordinal == 2).ExecuteUpdateAsync(edit => edit.SetProperty(step => step.Enabled, false), ct);
        var jobs = setup.ServiceProvider.GetRequiredService<IJobDefinitionService>();
        const string original = "https://health.example.test/original";
        const string changed = "https://health.example.test/changed";
        const string manualOverride = "https://health.example.test/manual";
        const string protectedDefault = "synthetic-redaction-canary-381";
        var uri = await jobs.AddParamAsync(new(41, "uri", "string", true, original, null, null), ct);
        await jobs.AddParamAsync(new(41, "protected", "secret", true, protectedDefault, null, null), ct);
        await jobs.AddParamAsync(new(41, "optional", "string", false, null, null, null), ct);

        await FixtureDueScheduleAsync(h, ct);
        var claim = Assert.Single(await ClaimAsync(h, ct));
        await DispatchScheduleAsync(h, claim, ct);
        var scheduled = await h.Wakeups.First.Task.WaitAsync(ct);
        var manual = await h.StartAsync(ct);
        await jobs.UpdateParamAsync(new(uri!.Id, null, null, null, changed, null, null), ct);
        await DispatchScheduleAsync(h, claim, ct);
        Assert.Equal(2, await db.JobRuns.CountAsync(ct));

        await AssertWorkerInputsAsync(h, manual.Id, original, ct);
        await AssertWorkerInputsAsync(h, scheduled, original, ct);
        var overridden = await h.StartAsync(ct, new("synthetic-manager", JsonSerializer.Serialize(new { uri = manualOverride }), null));
        await AssertWorkerInputsAsync(h, overridden.Id, manualOverride, ct);
        var saved = await h.ReadAsync(scheduled, ct);
        Assert.Equal(claim.Admission.ScheduledAtUtc, saved.Scheduling!.ScheduledAtUtc);
        Assert.Equal(claim.Admission.Revision, saved.Scheduling.Revision);
    }

    private static async Task AssertWorkerInputsAsync(AggregateHarness h, ulong runId, string expected, CancellationToken ct)
    {
        var aggregate = (await h.ReadAsync(runId, ct)).IsAggregate;
        if (aggregate) await h.FillAsync(runId, ct);
        var (worker, dispatch) = Assert.Single(h.Gateway.Active);
        var command = JsonSerializer.Deserialize<ExecShellCommandPayload>(dispatch.PayloadJson,
            new JsonSerializerOptions(JsonSerializerDefaults.Web))!.Command;
        Assert.Equal($"printf '%s' '{expected}'", command);
        await h.SucceedNodeAsync(worker, ct);
        if (aggregate) await h.FillAsync(runId, ct);
        var recorded = await h.ReadAsync(runId, ct);
        Assert.Equal(JobRunState.Succeeded, recorded.Status);
        var inputs = JobTemplateHelper.BuildOptions(recorded.OptionsJson, recorded.InputsJson);
        Assert.Collection(inputs,
            input => Assert.Equal(new JobRunOptionDto("protected", "[REDACTED]", "@option.protected@"), input),
            input => Assert.Equal(new JobRunOptionDto("uri", expected, "@option.uri@"), input));
    }

    [Fact]
    public async Task Cron_rejects_missing_required_input_and_invalid_typed_default_before_creating_a_run()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var h = await AggregateHarness.CreateAsync(await postgres.CreateOrchestratorDatabaseAsync(ct), 1, ct);
        await using var setup = h.Services.CreateAsyncScope();
        var jobs = setup.ServiceProvider.GetRequiredService<IJobDefinitionService>();
        var db = setup.ServiceProvider.GetRequiredService<OrchestratorDbContext>();
        var input = await jobs.AddParamAsync(new(41, "count", "int", true, null, null, null), ct);

        foreach (var reason in new[] { "job_input_required", "job_input_invalid" })
        {
            await FixtureDueScheduleAsync(h, ct, reauthorize: true);
            var claim = Assert.Single(await ClaimAsync(h, ct));
            await DispatchScheduleAsync(h, claim, ct);
            var occurrence = await db.JobScheduleOccurrences.AsNoTracking().SingleAsync(row => row.Revision == claim.Admission.Revision, ct);
            Assert.Equal(JobScheduleOutcome.ValidationRejected, occurrence.Outcome);
            Assert.Equal(reason, occurrence.Reason);
            Assert.Null(occurrence.ParentRunId);
            if (reason == "job_input_required") await jobs.UpdateParamAsync(new(input!.Id, null, null, null, "not-a-number", null, null), ct);
        }
        Assert.False(await db.JobRuns.AnyAsync(ct));
        Assert.Empty(h.Gateway.Dispatches);
    }

    [Fact]
    public async Task Schedule_claims_are_exclusive_and_an_expired_lease_recovers_before_admission()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var h = await AggregateHarness.CreateAsync(await postgres.CreateOrchestratorDatabaseAsync(ct), 1, ct);
        await FixtureDueScheduleAsync(h, ct);
        var first = Assert.Single((await Task.WhenAll(ClaimAsync(h, ct), ClaimAsync(h, ct))).SelectMany(claims => claims));

        await using (var crash = h.Services.CreateAsyncScope())
        {
            var db = crash.ServiceProvider.GetRequiredService<OrchestratorDbContext>();
            Assert.False(await db.JobRuns.AnyAsync(ct));
            var ledger = await db.JobScheduleOccurrences.SingleAsync(ct);
            ledger.LeaseUntilUtc = DateTimeOffset.UnixEpoch;
            await db.SaveChangesAsync(ct);
        }
        var recovered = Assert.Single(await ClaimAsync(h, ct));
        Assert.Equal(first.Admission, recovered.Admission);
        Assert.NotEqual(first.Token, recovered.Token);

        // The obsolete worker cannot admit after the newer lease was committed.
        await DispatchScheduleAsync(h, first, ct);
        h.ClaimCrash.ArmParentAdmission();
        await Assert.ThrowsAsync<IOException>(() => DispatchScheduleAsync(h, recovered, ct));
        await DispatchScheduleAsync(h, recovered, ct);

        await using var proof = h.Services.CreateAsyncScope();
        var database = proof.ServiceProvider.GetRequiredService<OrchestratorDbContext>();
        var run = Assert.Single(await database.JobRuns.AsNoTracking().ToArrayAsync(ct));
        var occurrence = await database.JobScheduleOccurrences.AsNoTracking().SingleAsync(ct);
        Assert.Equal(JobScheduleOutcome.Admitted, occurrence.Outcome);
        Assert.Equal(run.Id, occurrence.ParentRunId);
        Assert.Equal(JobScheduleAdmission.Source, run.StartedBy);
        Assert.Equal(recovered.Admission.ScheduledAtUtc, run.ScheduledForUtc);
        Assert.Empty(h.Wakeups.Parents);
        using var recovery = new JobAggregateRecoveryWorker(h.Services.GetRequiredService<IServiceScopeFactory>(),
            TimeProvider.System, NullLogger<JobAggregateRecoveryWorker>.Instance);
        await recovery.StartAsync(ct);
        try { Assert.Equal((ulong)run.Id, await h.Wakeups.First.Task.WaitAsync(ct)); }
        finally { await recovery.StopAsync(ct); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Scheduled_native_intent_hands_off_to_the_gateway_replica_only_before_its_dispatch_boundary(bool elapsed)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var h = await AggregateHarness.CreateAsync(await postgres.CreateOrchestratorDatabaseAsync(ct), 1, ct);
        await FixtureDueScheduleAsync(h, ct);
        var claim = Assert.Single(await ClaimAsync(h, ct));
        await DispatchScheduleAsync(h, claim, ct);
        var parent = await h.Wakeups.First.Task.WaitAsync(ct);

        var owners = h.Gateway.Owners.ToArray();
        h.Gateway.Owners.Clear();
        await h.PumpAsync(parent, ct);
        var node = Assert.Single((await h.NodesAsync(parent, ct)).Where(node => node.State == JobRunNodeState.Claimed));
        var child = checked((ulong)node.NativeRunId!.Value);
        await h.RecoverNativeAsync(child, ct);
        Assert.Equal(JobRunState.Pending, (await h.ReadAsync(child, ct)).Status);
        Assert.Empty(h.Gateway.Dispatches);

        if (elapsed) h.Clock.UtcNow = h.Clock.GetUtcNow().AddSeconds(9);
        foreach (var owner in owners) h.Gateway.Owners.TryAdd(owner.Key, owner.Value);
        await Task.WhenAll(h.RecoverNativeAsync(child, ct), h.RecoverNativeAsync(child, ct));
        if (elapsed)
        {
            var expired = await h.ReadAsync(child, ct);
            Assert.Equal(JobRunState.Failed, expired.Status);
            Assert.Contains("scheduled gateway handoff elapsed", expired.Error);
            Assert.Empty(h.Gateway.Dispatches);
        }
        else
        {
            Assert.Equal(JobRunState.Running, (await h.ReadAsync(child, ct)).Status);
            Assert.Equal(child, Assert.Single(h.Gateway.Dispatches).Dispatch.JobRunId);
        }
    }

    [Fact]
    public async Task Schedule_updates_keep_authority_and_configuration_and_invalidate_older_claims()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var h = await AggregateHarness.CreateAsync(await postgres.CreateOrchestratorDatabaseAsync(ct), 1, ct);
        var configured = await FixtureDueScheduleAsync(h, ct);
        var claim = Assert.Single(await ClaimAsync(h, ct));

        await using (var edit = h.Services.CreateAsyncScope())
        {
            var schedules = edit.ServiceProvider.GetRequiredService<JobScheduleConfiguration>();
            var db = edit.ServiceProvider.GetRequiredService<OrchestratorDbContext>();
            var before = await db.Jobs.AsNoTracking().SingleAsync(ct);
            await Assert.ThrowsAsync<JobScheduleValidationException>(() => schedules.UpdateScheduleAsync(41, 7, ScheduleOwner,
                new(true, "UTC", CronExpression: "0,59 * * * * *"), false, false, configured.Revision, ct));
            var after = await db.Jobs.AsNoTracking().SingleAsync(ct);
            Assert.Equal(before.OptionsJson, after.OptionsJson);
            Assert.Equal(before.NextScheduledAtUtc, after.NextScheduledAtUtc);
            Assert.Null(await schedules.UpdateScheduleAsync(41, 8, ScheduleOwner,
                new(false), false, false, configured.Revision, ct));
            var disabled = await schedules.UpdateScheduleAsync(41, 7, ScheduleOwner, new(false), false, false,
                configured.Revision, ct);
            Assert.Equal(JobScheduleActivation.Disabled, disabled!.Activation);
            Assert.Equal(configured.CronExpression, disabled.CronExpression);
            Assert.Equal(configured.TimeZoneId, disabled.TimeZoneId);
            Assert.Null(disabled.NextScheduledAtUtc);
            Assert.Equal("synthetic-manager", JobScheduleAuthority.Read(
                (await db.Jobs.AsNoTracking().SingleAsync(ct)).OptionsJson)?.FindFirstValue("netratel_principal_id"));
        }
        await DispatchScheduleAsync(h, claim, ct);
        await using var proof = h.Services.CreateAsyncScope();
        var final = proof.ServiceProvider.GetRequiredService<OrchestratorDbContext>();
        Assert.Equal(JobScheduleOutcome.StaleSchedule, (await final.JobScheduleOccurrences.SingleAsync(ct)).Outcome);
        Assert.False(await final.JobRuns.AnyAsync(ct));
    }

    [Fact]
    public async Task A_different_job_editor_cannot_take_schedule_authority_without_explicit_reauthorization()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var h = await AggregateHarness.CreateAsync(await postgres.CreateOrchestratorDatabaseAsync(ct), 1, ct);
        var original = await FixtureDueScheduleAsync(h, ct);
        h.Access.AdditionalPrincipal = "synthetic-other-editor";
        var editor = new ClaimsPrincipal(new ClaimsIdentity([new("netratel_principal_id", "synthetic-other-editor")], "fixture"));
        await using var edit = h.Services.CreateAsyncScope();
        var schedules = edit.ServiceProvider.GetRequiredService<JobScheduleConfiguration>();
        var db = edit.ServiceProvider.GetRequiredService<OrchestratorDbContext>();
        var saved = await db.Jobs.AsNoTracking().SingleAsync(ct);
        var unchanged = new JobScheduleDto(true, original.TimeZoneId, CronExpression: original.CronExpression);
        var same = await schedules.UpdateScheduleAsync(41, 7, editor, unchanged, false, false, original.Revision, ct);
        Assert.Equal(original.Revision, same!.Revision);
        Assert.Equal(saved.OptionsJson, (await db.Jobs.AsNoTracking().SingleAsync(ct)).OptionsJson);

        var edited = unchanged with { CronExpression = JobSchedulePresets.Every5Minutes };
        var error = await Assert.ThrowsAsync<JobScheduleValidationException>(() =>
            schedules.UpdateScheduleAsync(41, 7, editor, edited, false, false, original.Revision, ct));
        Assert.Equal("schedule.authority", error.Field);

        var rebound = await schedules.UpdateScheduleAsync(41, 7, editor, edited, false, true, original.Revision, ct);
        Assert.Equal(original.Revision + 1, rebound!.Revision);
        Assert.Equal("synthetic-other-editor", JobScheduleAuthority.Read((await db.Jobs.AsNoTracking().SingleAsync(ct)).OptionsJson)?
            .FindFirstValue("netratel_principal_id"));
    }

    [Fact]
    public async Task Scheduled_overlap_spans_revisions_and_recovery_collapses_downtime()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var h = await AggregateHarness.CreateAsync(await postgres.CreateOrchestratorDatabaseAsync(ct), 1, ct);
        await FixtureDueScheduleAsync(h, ct);
        var first = Assert.Single(await ClaimAsync(h, ct));
        await DispatchScheduleAsync(h, first, ct);

        // The older scheduled parent is still pending. A whole new schedule
        // revision competes for the same job and must observe its occupancy.
        await FixtureDueScheduleAsync(h, ct, reauthorize: true);
        var second = Assert.Single(await ClaimAsync(h, ct));
        Assert.NotEqual(first.Admission.Revision, second.Admission.Revision);
        await DispatchScheduleAsync(h, second, ct);

        await FixtureDueScheduleAsync(h, ct, reauthorize: true);
        await using (var edit = h.Services.CreateAsyncScope())
        {
            var db = edit.ServiceProvider.GetRequiredService<OrchestratorDbContext>();
            var job = await db.Jobs.SingleAsync(ct);
            job.NextScheduledAtUtc = job.NextScheduledAtUtc!.Value.AddDays(-7);
            await db.SaveChangesAsync(ct);
        }
        var postOutage = await ClaimAsync(h, ct);
        Assert.Single(postOutage);
        await DispatchScheduleAsync(h, postOutage[0], ct);

        await using var proof = h.Services.CreateAsyncScope();
        var final = proof.ServiceProvider.GetRequiredService<OrchestratorDbContext>();
        Assert.Equal(1, await final.JobRuns.CountAsync(ct));
        var outcomes = await final.JobScheduleOccurrences.AsNoTracking().ToListAsync(ct);
        Assert.Equal(4, outcomes.Count);
        Assert.Contains(outcomes, row => row.Outcome == JobScheduleOutcome.OverlapSkipped && row.Revision == second.Admission.Revision);
        var gap = Assert.Single(outcomes, row => row.Outcome == JobScheduleOutcome.Missed);
        Assert.True(gap.MissedThroughUtc - gap.ScheduledAtUtc > TimeSpan.FromDays(6));
    }

    [Fact]
    public async Task Scheduler_checks_current_authority_and_live_definition_before_admission()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var h = await AggregateHarness.CreateAsync(await postgres.CreateOrchestratorDatabaseAsync(ct), 1, ct);
        await FixtureDueScheduleAsync(h, ct);
        var rejected = Assert.Single(await ClaimAsync(h, ct));
        h.Access.Allowed = false;
        await DispatchScheduleAsync(h, rejected, ct);
        h.Access.Allowed = true;

        await FixtureDueScheduleAsync(h, ct, reauthorize: true);
        var deleted = Assert.Single(await ClaimAsync(h, ct));
        await using (var edit = h.Services.CreateAsyncScope())
            Assert.NotNull(await edit.ServiceProvider.GetRequiredService<IJobDefinitionService>().DeleteAsync(41, ct));
        await DispatchScheduleAsync(h, deleted, ct);

        await using var proof = h.Services.CreateAsyncScope();
        var db = proof.ServiceProvider.GetRequiredService<OrchestratorDbContext>();
        Assert.False(await db.JobRuns.AnyAsync(ct));
        var results = await db.JobScheduleOccurrences.OrderBy(row => row.Revision).Select(row => row.Outcome).ToArrayAsync(ct);
        Assert.Equal([JobScheduleOutcome.AuthorityRejected, JobScheduleOutcome.StaleSchedule], results);
    }

    [Fact]
    public async Task Legacy_schedules_migrate_pending_and_older_writers_cannot_replace_canonical_cron()
    {
        var ct = TestContext.Current.CancellationToken;
        var connection = await postgres.CreateDatabaseAsync(ct);
        await using var db = new OrchestratorDbContext(new DbContextOptionsBuilder<OrchestratorDbContext>()
            .UseNpgsql(connection).Options);
        var migrations = db.GetService<IMigrator>();
        await migrations.MigrateAsync("20261126182902_AddManagedJobRunAsGrants", ct);
        const string legacy = """
            {"schedule":{"enabled":true,"timeOfDay":"08:10","daysOfWeek":["Monday","Sunday"],"timeZoneId":"Africa/Johannesburg"},
            "scheduleAuthority":{"principalId":"synthetic-manager"},"unrelated":{"preserve":true}}
            """;
        const string malformed = "{bad";
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO "Jobs" ("Id", "TenantId", "Name", "FolderPath", "ClientIdentity", "CreatedAtUtc", "UpdatedAtUtc", "OptionsJson")
            VALUES (41, 7, 'Synthetic legacy schedule', '/', '', now(), now(), {legacy}),
                   (42, NULL, 'Unrelated malformed options', '/', '', now(), now(), {malformed})
            """, ct);
        await migrations.MigrateAsync(cancellationToken: ct);
        await migrations.MigrateAsync(cancellationToken: ct);

        var definitions = new NetRatel.Infrastructure.Services.JobDefinitionService(db);
        var pending = (await definitions.GetAsync(41, ct))!;
        Assert.Equal(legacy, pending.OptionsJson);
        Assert.Equal(1, pending.ScheduleState!.Revision);
        Assert.Equal(JobScheduleActivation.PendingActivation, pending.ScheduleState.Activation);
        Assert.Null(pending.ScheduleState.NextScheduledAtUtc);

        var clock = new JobScheduleClock(db, TimeProvider.System);
        var config = new JobScheduleConfiguration(new JobScheduleCron(Microsoft.Extensions.Options.Options.Create(new JobScheduleSettings())),
            clock, new AggregateAccess(), db, definitions);
        var active = await config.UpdateScheduleAsync(41, 7, ScheduleOwner, null, true, false, 1, ct);
        Assert.Equal(JobScheduleActivation.Active, active!.Activation);
        Assert.Equal("10 8 * * 0,1", active.CronExpression);
        Assert.Equal("Africa/Johannesburg", active.TimeZoneId);
        Assert.True(active.NextScheduledAtUtc > await clock.GetUtcNowAsync(ct));

        var error = await Assert.ThrowsAsync<Npgsql.PostgresException>(() => db.Database.ExecuteSqlInterpolatedAsync(
            $"UPDATE \"Jobs\" SET \"OptionsJson\" = {legacy} WHERE \"Id\" = 41", ct));
        Assert.Equal("CK_Jobs_ScheduleWriteRevision", error.ConstraintName);
    }

    private static async Task<JobScheduleDto> FixtureDueScheduleAsync(AggregateHarness h, CancellationToken ct, bool reauthorize = false)
    {
        await using var scope = h.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<OrchestratorDbContext>();
        var clock = scope.ServiceProvider.GetRequiredService<JobScheduleClock>();
        var now = await clock.GetUtcNowAsync(ct);
        var due = DateTimeOffset.FromUnixTimeSeconds(now.ToUnixTimeSeconds());
        var seconds = due.Second % 30;
        var expression = FormattableString.Invariant($"{seconds},{seconds + 30} * * * * *");
        var config = scope.ServiceProvider.GetRequiredService<JobScheduleConfiguration>();
        var schedule = await config.UpdateScheduleAsync(41, 7, ScheduleOwner,
            new(true, "UTC", CronExpression: expression), false, reauthorize, null, ct);
        Assert.Equal(JobScheduleActivation.Active, schedule!.Activation);
        await db.Jobs.Where(job => job.Id == 41).ExecuteUpdateAsync(setters =>
            setters.SetProperty(job => job.NextScheduledAtUtc, due), ct);
        return schedule;
    }

    private static async Task<IReadOnlyList<JobScheduleClaim>> ClaimAsync(AggregateHarness h, CancellationToken ct)
    {
        await using var scope = h.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<JobScheduleStore>().ClaimAsync(ct);
    }

    private static async Task DispatchScheduleAsync(AggregateHarness h, JobScheduleClaim claim, CancellationToken ct)
    {
        await using var scope = h.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<JobScheduleDispatcher>().DispatchAsync(claim, ct);
    }

    private sealed class ScheduleTestWakeup : IJobAggregateWakeup
    {
        public ConcurrentQueue<ulong> Parents { get; } = new();
        public TaskCompletionSource<ulong> First { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task WakeAsync(ulong id, CancellationToken ct)
        {
            Parents.Enqueue(id);
            First.TrySetResult(id);
            return Task.CompletedTask;
        }
    }
}
