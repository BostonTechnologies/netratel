using AwesomeAssertions;
using System.Threading.Channels;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using NetRatel.Tests.Client;
using Npgsql;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using NetRatel.Tests.Infrastructure;
using Microsoft.Extensions.Logging.Abstractions;
using NetRatel.API.Services.Operations;
using NetRatel.Application.Commands;
using NetRatel.Application.Presence;
using NetRatel.Infrastructure.Persistence;
using NetRatel.Infrastructure.Services;
using NetRatel.Shared.Contracts.Tasks;
using NetRatel.Shared.Security;
using Xunit;

namespace NetRatel.Tests.API;

public sealed class McpOperatorTaskReconciliationServiceTests
{
    private static readonly DateTimeOffset Now = new(2026, 9, 6, 8, 0, 0, TimeSpan.Zero);

    [Fact]
    public void Reconciliation_does_not_hide_unrelated_errors_or_cancellation()
    {
        Assert.False(DatabaseExceptionClassifier.IsTransientDatabaseFailure(new InvalidOperationException("broken state")));
        Assert.False(DatabaseExceptionClassifier.IsTransientDatabaseFailure(new InvalidOperationException("other", new TimeoutException())));
        Assert.False(DatabaseExceptionClassifier.IsTransientDatabaseFailure(new OperationCanceledException()));
        Assert.False(DatabaseExceptionClassifier.IsTransientDatabaseFailure(new DbUpdateException("bad input",
            new PostgresException("invalid", "ERROR", "ERROR", "23505"))));
    }

    [Fact]
    public async Task Hosted_reconciliation_survives_wrapped_connect_timeouts_then_repairs_once_in_fresh_scopes()
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        var ct = timeout.Token;
        var clock = new GatewayPresenceTestClock();
        clock.AdjustUtc(Now - clock.GetUtcNow());
        var database = Guid.NewGuid().ToString("N");
        var pending = NewTask(1);
        await using var db = CreateDb(database);
        db.McpOperatorTasks.Add(pending);
        db.JobTaskActivities.Add(NewActivity(pending, TaskOutputPolicy.Create([])));
        await db.SaveChangesAsync(ct);
        var delays = Channel.CreateUnbounded<TimeSpan>();
        var attempts = 0;
        var contexts = new List<OrchestratorDbContext>();
        clock.TimerCreated += delay =>
        {
            if (delay >= TimeSpan.FromSeconds(30) && attempts > 0) delays.Writer.TryWrite(delay);
        };
        var replay = new ReplayStore(_ =>
        {
            if (++attempts <= 2)
                throw new InvalidOperationException("simulated EF wrapper",
                    new NpgsqlException("synthetic connect", new TimeoutException("synthetic timeout")));
            return new(History(pending, CommandLifecycleStatus.Completed), true);
        });
        using var host = new HostBuilder().ConfigureServices(services =>
        {
            services.AddSingleton<TimeProvider>(clock);
            services.AddScoped(_ =>
            {
                var context = CreateDb(database);
                contexts.Add(context);
                return context;
            });
            services.AddScoped(sp => Service(sp.GetRequiredService<OrchestratorDbContext>(), replay));
            services.AddSingleton<McpOperatorTaskReconciliationHostedService>();
            services.AddHostedService(sp => sp.GetRequiredService<McpOperatorTaskReconciliationHostedService>());
        }).Build();
        var worker = host.Services.GetRequiredService<McpOperatorTaskReconciliationHostedService>();
        await host.StartAsync(ct);
        try
        {
            for (var cycle = 1; cycle <= 4; cycle++)
            {
                var scheduled = delays.Reader.ReadAsync(ct).AsTask();
                var execution = worker.ExecuteTask!;
                if (await Task.WhenAny(scheduled, execution) == execution) await execution;
                var delay = await scheduled;
                Assert.InRange(delay.TotalSeconds, 30, 180);
                Assert.False(host.Services.GetRequiredService<IHostApplicationLifetime>().ApplicationStopping.IsCancellationRequested);
                Assert.Equal(cycle, contexts.Count);
                Assert.Throws<ObjectDisposedException>(() => contexts[^1].Set<McpOperatorTaskRecord>());
                var row = await db.McpOperatorTasks.AsNoTracking().SingleAsync(ct);
                Assert.Equal(cycle < 3 ? 1 : 2, row.Version);
                Assert.Equal(cycle < 3 ? "CancelRequested" : "Completed", row.State);
                if (cycle < 4) clock.Advance(delay);
            }
            Assert.Equal(3, replay.Calls);
        }
        finally { await host.StopAsync(ct); }
    }

    [Fact]
    [Trait("category", "manual-integration")]
    public async Task Hosted_reconciliation_survives_two_real_pool_timeouts_then_commits_one_repair()
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        budget.CancelAfter(TimeSpan.FromMinutes(2));
        var ct = budget.Token;
        await using var postgres = new PostgreSqlPersistenceFixture();
        await postgres.InitializeAsync();
        var connection = await postgres.CreateOrchestratorDatabaseAsync(ct);
        await using var observer = new OrchestratorDbContext(new DbContextOptionsBuilder<OrchestratorDbContext>()
            .UseNpgsql(connection).Options);
        var task = await McpOperatorTaskStoreTests.CreatePendingPostgresTaskAsync(observer, ct);
        var replay = new ReplayStore(_ => new(History(task, CommandLifecycleStatus.Completed), true));

        // Hold the only physical connection in the worker's private pool. The
        // independent observer must stay usable throughout both acquisition failures.
        var constrained = new NpgsqlConnectionStringBuilder(connection)
            { Pooling = true, MaxPoolSize = 1, Timeout = 2 };
        await using var source = NpgsqlDataSource.Create(constrained.ConnectionString);
        await using var held = await source.OpenConnectionAsync(ct);
        var failures = new PoolFailureObserver();
        var clock = new GatewayPresenceTestClock();
        clock.Advance(TimeSpan.FromMinutes(2));
        var retries = Channel.CreateUnbounded<TimeSpan>();
        clock.TimerCreated += delay =>
        {
            if (delay >= TimeSpan.FromSeconds(30)) retries.Writer.TryWrite(delay);
        };
        using var host = new HostBuilder().ConfigureServices(services =>
        {
            services.AddSingleton<TimeProvider>(clock);
            services.AddDbContext<OrchestratorDbContext>(builder => builder.UseNpgsql(source).AddInterceptors(failures));
            services.AddScoped(sp => Service(sp.GetRequiredService<OrchestratorDbContext>(), replay));
            services.AddSingleton<McpOperatorTaskReconciliationHostedService>();
            services.AddHostedService(sp => sp.GetRequiredService<McpOperatorTaskReconciliationHostedService>());
        }).Build();
        await host.StartAsync(ct);
        try
        {
            var execution = host.Services.GetRequiredService<McpOperatorTaskReconciliationHostedService>().ExecuteTask!;
            for (var cycle = 1; cycle <= 4; cycle++)
            {
                var scheduled = retries.Reader.ReadAsync(ct).AsTask();
                if (await Task.WhenAny(scheduled, execution) == execution) await execution;
                var delay = await scheduled;
                Assert.False(execution.IsCompleted);
                Assert.False(host.Services.GetRequiredService<IHostApplicationLifetime>().ApplicationStopping.IsCancellationRequested);
                var row = await observer.McpOperatorTasks.AsNoTracking().SingleAsync(ct);
                Assert.Equal(cycle <= 2 ? 1 : 2, row.Version);
                Assert.Equal(cycle <= 2 ? "Pending" : "Completed", row.State);
                Assert.Equal(Math.Min(2, cycle), failures.Timeouts);
                Assert.Equal(cycle <= 2 ? 0 : 1, replay.Calls);
                if (cycle <= 2) Assert.InRange(delay.TotalSeconds, cycle * 30, cycle * 30 + 10);
                else Assert.Equal(TimeSpan.FromSeconds(30), delay);
                if (cycle == 2) await held.CloseAsync();
                if (cycle < 4) clock.Advance(delay);
            }
            Assert.Equal("Completed", (await observer.JobTaskActivities.AsNoTracking().SingleAsync(ct)).Status);
        }
        finally { await host.StopAsync(ct); }
    }

    private sealed class PoolFailureObserver : DbConnectionInterceptor
    {
        public int Timeouts { get; private set; }
        public override Task ConnectionFailedAsync(System.Data.Common.DbConnection connection,
            ConnectionErrorEventData eventData, CancellationToken cancellationToken = default)
        {
            if (eventData.Exception is NpgsqlException { InnerException: TimeoutException }) Timeouts++;
            return Task.CompletedTask;
        }
    }

    [Theory]
    [InlineData(CommandLifecycleStatus.Completed)]
    [InlineData(CommandLifecycleStatus.Failed)]
    [InlineData(CommandLifecycleStatus.Cancelled)]
    public async Task CompleteAuthoritativeHistory_RecoversExactOutcomeWithoutInventingOutput(CommandLifecycleStatus terminal)
    {
        await using var db = CreateDb();
        var task = NewTask(1);
        db.McpOperatorTasks.Add(task);
        db.JobTaskActivities.Add(NewActivity(task, TaskOutputPolicy.Create([])));
        await db.SaveChangesAsync();
        var history = History(task, terminal);
        var replay = new ReplayStore(_ => new(history, true));
        var service = Service(db, replay);

        var result = await service.ReconcileAsync(Now);
        var second = await service.ReconcileAsync(Now);

        result.Reconciled.Should().Be(1);
        second.Scanned.Should().Be(0);
        replay.Calls.Should().Be(1);
        var saved = await db.McpOperatorTasks.AsNoTracking().SingleAsync();
        saved.State.Should().Be(terminal.ToString());
        saved.CompletedAtUtc.Should().Be(history[^1].StatusTimestamp);
        saved.ResultSummary.Should().Be(McpOperatorTaskReconciliationService.ResultUnavailable);
        saved.CancellationRequested.Should().BeTrue();
        saved.Subject.Should().Be(task.Subject);
        var activity = await db.JobTaskActivities.AsNoTracking().SingleAsync();
        Assert.Equal(terminal.ToString(), activity.Status);
        Assert.Equal(history[^1].StatusTimestamp, activity.CompletedAtUtc);
        Assert.Null(activity.ResultJson);
        Assert.Null(activity.ExitCode);
        (await db.McpOperatorTaskAudits.CountAsync()).Should().Be(0);
    }

    [Theory]
    [InlineData("TimedOut")]
    [InlineData("Unknown")]
    [InlineData("Skipped")]
    [InlineData("different-command")]
    [InlineData("different-client")]
    [InlineData("different-tenant")]
    [InlineData("job")]
    public async Task Recovery_preserves_terminal_or_unrelated_activity(string variation)
    {
        await using var db = CreateDb();
        var task = NewTask(1);
        var activity = NewActivity(task, TaskOutputPolicy.Create([]));
        activity.ResultJson = "gateway";
        switch (variation)
        {
            case "different-command": activity.RequestId = Guid.NewGuid().ToString("N"); break;
            case "different-client": activity.AgentId = Guid.NewGuid(); break;
            case "different-tenant": activity.TenantId++; break;
            case "job": activity.JobRunId = 2; break;
            default: activity.Status = variation; break;
        }
        var original = activity.Status;
        db.AddRange(task, activity);
        await db.SaveChangesAsync();
        var replay = new ReplayStore(_ => new(History(task, CommandLifecycleStatus.Completed), true));
        Assert.Equal(1, (await Service(db, replay).ReconcileAsync(Now)).Reconciled);
        var stored = await db.JobTaskActivities.AsNoTracking().SingleAsync();
        Assert.Equal(original, stored.Status);
        Assert.Equal("gateway", stored.ResultJson);
        Assert.Null(stored.CompletedAtUtc);
    }

    [Fact]
    public async Task Specific_terminal_outcomes_do_not_consume_the_recovery_page()
    {
        await using var db = CreateDb();
        for (var index = 1; index <= McpOperatorTaskReconciliationService.MaximumCandidates; index++)
        {
            var terminal = NewTask(index);
            terminal.State = index % 2 == 0 ? "TimedOut" : "Unknown";
            db.Add(terminal);
        }
        var pending = NewTask(100);
        db.Add(pending);
        await db.SaveChangesAsync();
        var replay = new ReplayStore(_ => new(History(pending, CommandLifecycleStatus.Completed), true));
        var result = await Service(db, replay).ReconcileAsync(Now);
        Assert.Equal(1, result.Scanned);
        Assert.Equal(1, result.Reconciled);
        Assert.Equal(1, replay.Calls);
    }

    [Theory]
    [InlineData("secret-reference")]
    [InlineData("legacy")]
    [InlineData("missing-activity")]
    public async Task Protected_or_unknown_output_does_not_prevent_counting_a_committed_terminal_recovery(string classification)
    {
        await using var db = CreateDb();
        var task = NewTask(1);
        db.McpOperatorTasks.Add(task);
        if (classification != "missing-activity")
            db.JobTaskActivities.Add(NewActivity(task, classification == "secret-reference"
                ? TaskOutputPolicy.Create([("vault", "secret_reference")]) : null));
        await db.SaveChangesAsync();
        var history = History(task, CommandLifecycleStatus.Completed);
        var replay = new ReplayStore(_ => new(history, true));
        var service = Service(db, replay);

        var recovered = await service.ReconcileAsync(Now);
        var replayed = await service.ReconcileAsync(Now);

        recovered.Reconciled.Should().Be(1);
        replayed.Scanned.Should().Be(0);
        replay.Calls.Should().Be(1);
        var saved = await db.McpOperatorTasks.AsNoTracking().SingleAsync();
        saved.State.Should().Be("Completed");
        saved.CompletedAtUtc.Should().Be(history[^1].StatusTimestamp);
        saved.ResultSummary.Should().Be(TaskOutputRedactor.Mask, "recovery has no native protected output receipt");
        saved.Version.Should().Be(2);
        (await db.JobTaskLogs.CountAsync()).Should().Be(0, "authoritative status recovery cannot invent execution output");
    }

    [Theory]
    [InlineData("tenant")]
    [InlineData("agent")]
    [InlineData("command")]
    [InlineData("correlation")]
    [InlineData("historical-provenance")]
    [InlineData("version")]
    [InlineData("sequence")]
    [InlineData("transition")]
    [InlineData("request_time")]
    [InlineData("status_time")]
    [InlineData("old_request")]
    [InlineData("nonterminal")]
    [InlineData("missing")]
    [InlineData("overflow")]
    public async Task IncompleteOrUntrustedHistory_CannotInferCancellation(string invalid)
    {
        await using var db = CreateDb();
        var task = NewTask(1);
        db.McpOperatorTasks.Add(task);
        await db.SaveChangesAsync();
        var history = History(task, CommandLifecycleStatus.Cancelled);
        switch (invalid)
        {
            case "tenant": history[^1] = history[^1] with { Client = new ClientKey(task.TenantId + 1, task.AgentId) }; break;
            case "agent": history[^1] = history[^1] with { Client = new ClientKey(task.TenantId, Guid.NewGuid()) }; break;
            case "command": history[^1] = history[^1] with { CommandId = Guid.NewGuid().ToString("N") }; break;
            case "correlation": history[^1] = history[^1] with { CorrelationId = "other-request" }; break;
            case "historical-provenance": history[2] = history[2] with { IsAuthoritative = false }; break;
            case "version": history[^1] = history[^1] with { Version = 1 }; break;
            case "sequence": history[^1] = history[^1] with { Sequence = 1 }; break;
            case "transition": history[1] = history[1] with { Status = CommandLifecycleStatus.Completed }; break;
            case "request_time": history[^1] = history[^1] with { RequestTimestamp = history[0].RequestTimestamp.AddSeconds(1) }; break;
            case "status_time": history[^1] = history[^1] with { StatusTimestamp = history[0].StatusTimestamp }; break;
            case "old_request": history = history.Select(item => item with { RequestTimestamp = task.CreatedAtUtc.AddSeconds(-1) }).ToArray(); break;
            case "nonterminal": history = history[..^1]; break;
            case "missing": history = []; break;
        }
        var replay = new ReplayStore(_ => new(history, invalid != "overflow"));

        var result = await Service(db, replay).ReconcileAsync(Now);

        result.Reconciled.Should().Be(0);
        var saved = await db.McpOperatorTasks.AsNoTracking().SingleAsync();
        saved.State.Should().Be("CancelRequested");
        saved.CompletedAtUtc.Should().BeNull();
        saved.ResultSummary.Should().BeNull();
    }

    [Fact]
    public async Task CandidateCursor_VisitsLaterTasksAfterAnUnrecoverableFullPage()
    {
        await using var db = CreateDb();
        for (var id = 1; id <= McpOperatorTaskReconciliationService.MaximumCandidates + 1; id++)
            db.McpOperatorTasks.Add(NewTask(id));
        await db.SaveChangesAsync();
        var replay = new ReplayStore(_ => new([], true));
        var service = Service(db, replay);

        var first = await service.ReconcileAsync(Now);
        var second = await service.ReconcileAsync(Now, first.NextAfterTaskId);

        first.Scanned.Should().Be(McpOperatorTaskReconciliationService.MaximumCandidates);
        first.NextAfterTaskId.Should().Be(McpOperatorTaskReconciliationService.MaximumCandidates);
        second.Scanned.Should().Be(1);
        second.NextAfterTaskId.Should().Be(0);
        replay.Calls.Should().Be(McpOperatorTaskReconciliationService.MaximumCandidates + 1);
    }

    [Fact]
    public async Task RecentProjection_IsLeftForTheActiveGateway()
    {
        await using var db = CreateDb();
        var task = NewTask(1);
        task.UpdatedAtUtc = Now;
        db.McpOperatorTasks.Add(task);
        await db.SaveChangesAsync();
        var replay = new ReplayStore(_ => new(History(task, CommandLifecycleStatus.Cancelled), true));

        (await Service(db, replay).ReconcileAsync(Now)).Scanned.Should().Be(0);
        replay.Calls.Should().Be(0);
    }

    [Fact]
    public async Task RecentTerminalEvent_IsLeftForGatewayResultPersistenceEvenWhenProjectionIsOld()
    {
        await using var db = CreateDb();
        var task = NewTask(1);
        db.McpOperatorTasks.Add(task);
        await db.SaveChangesAsync();
        var history = History(task, CommandLifecycleStatus.Completed);
        history[^1] = history[^1] with { StatusTimestamp = Now.AddSeconds(-1) };
        var replay = new ReplayStore(_ => new(history, true));

        var result = await Service(db, replay).ReconcileAsync(Now);

        result.Scanned.Should().Be(1);
        result.Reconciled.Should().Be(0);
        (await db.McpOperatorTasks.AsNoTracking().SingleAsync()).State.Should().Be("CancelRequested");
    }

    [Fact]
    public async Task ConcurrentGatewayTerminalResult_WinsWithoutRecoveryOverwritingItsPayload()
    {
        var database = Guid.NewGuid().ToString("N");
        await using var db = CreateDb(database);
        await using var gatewayDb = CreateDb(database);
        var task = NewTask(1);
        db.McpOperatorTasks.Add(task);
        db.JobTaskActivities.Add(NewActivity(task, TaskOutputPolicy.Create([])));
        await db.SaveChangesAsync();
        var history = History(task, CommandLifecycleStatus.Completed);
        var replay = new ReplayStore(_ => new(history, true))
        {
            BeforeRead = token => new McpOperatorTaskStore(gatewayDb).RecordLifecycleAsync(task.CommandId,
                task.TenantId, task.AgentId, "Completed", "real-final-output", history[^1].StatusTimestamp, token)
        };

        var result = await Service(db, replay).ReconcileAsync(Now);

        result.Reconciled.Should().Be(0);
        var saved = await db.McpOperatorTasks.AsNoTracking().SingleAsync();
        saved.State.Should().Be("Completed");
        saved.ResultSummary.Should().Be("real-final-output");
        replay.Calls.Should().Be(1);
    }

    [Fact]
    public async Task CancellationDuringReplay_StopsWithoutChangingTaskState()
    {
        await using var db = CreateDb();
        var task = NewTask(1);
        db.McpOperatorTasks.Add(task);
        await db.SaveChangesAsync();
        using var stop = new CancellationTokenSource();
        var replay = new ReplayStore(_ => new(History(task, CommandLifecycleStatus.Cancelled), true))
        {
            BeforeRead = token =>
            {
                stop.Cancel();
                return Task.FromCanceled(token);
            }
        };

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Service(db, replay).ReconcileAsync(Now, cancellationToken: stop.Token));
        (await db.McpOperatorTasks.AsNoTracking().SingleAsync()).State.Should().Be("CancelRequested");
    }

    private static McpOperatorTaskReconciliationService Service(OrchestratorDbContext db, ICommandPersistenceStore replay) =>
        new(db, replay, new McpOperatorTaskStore(db), NullLogger<McpOperatorTaskReconciliationService>.Instance);

    private static OrchestratorDbContext CreateDb(string? database = null) => new(new DbContextOptionsBuilder<OrchestratorDbContext>()
        .UseInMemoryDatabase(database ?? Guid.NewGuid().ToString("N")).Options);

    private static McpOperatorTaskRecord NewTask(long taskId) => new()
    {
        Id = Guid.NewGuid(), TaskActivityId = taskId, TenantId = 42, AgentId = Guid.NewGuid(),
        CommandId = Guid.NewGuid().ToString("N"), CorrelationId = "corr-task-recovery", Subject = "test-operator",
        State = "CancelRequested", CancellationRequested = true, CreatedAtUtc = Now.AddMinutes(-2),
        UpdatedAtUtc = Now.AddMinutes(-1), Version = 1
    };

    private static JobTaskActivityRecord NewActivity(McpOperatorTaskRecord task, TaskOutputPolicy? policy) => new()
    {
        Id = task.TaskActivityId, RequestId = task.CommandId, TenantId = task.TenantId, AgentId = task.AgentId,
        TaskType = TaskKinds.ExecLibraryScript, Status = task.State, CreatedAtUtc = task.CreatedAtUtc,
        OutputProtectionJson = policy is null ? null : JsonSerializer.Serialize(policy)
    };

    private static CommandLifecycleEvent[] History(McpOperatorTaskRecord task, CommandLifecycleStatus terminal)
    {
        var requestedAt = task.CreatedAtUtc.AddSeconds(1);
        var statuses = new[] { CommandLifecycleStatus.Created, CommandLifecycleStatus.Dispatched,
            CommandLifecycleStatus.Accepted, CommandLifecycleStatus.Started, terminal };
        return statuses.Select((status, index) => new CommandLifecycleEvent(new ClientKey(task.TenantId, task.AgentId),
            task.CommandId, task.CorrelationId, requestedAt, requestedAt.AddSeconds(index),
            (ulong)index + 1, (ulong)index + 1, status, "akka", true)).ToArray();
    }

    private sealed class ReplayStore(Func<CommandKey, CommandPersistenceReplayPage> result) : ICommandPersistenceStore
    {
        public int Calls { get; private set; }
        public Func<CancellationToken, Task>? BeforeRead { get; init; }
        public async Task<CommandPersistenceReplayPage> ReplayBoundedAsync(CommandKey command, int maximumEvents, CancellationToken cancellationToken)
        {
            maximumEvents.Should().Be(McpOperatorTaskReconciliationService.MaximumHistoryEvents);
            Calls++;
            if (BeforeRead is not null) await BeforeRead(cancellationToken);
            return result(command);
        }
        public Task<CommandPersistenceWriteResult> RecordAsync(CommandLifecycleEvent lifecycleEvent, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<IReadOnlyList<CommandLifecycleEvent>> ReplayAsync(CommandKey command, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<IReadOnlyList<CommandOutboxIntent>> ReadPendingOutboxAsync(int maxCount, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<CommandPersistenceDiagnostics> GetDiagnosticsAsync(CancellationToken cancellationToken) => throw new NotSupportedException();
        public void RecordRecoverySucceeded() => throw new NotSupportedException();
    }
}
