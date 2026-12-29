using System.Collections.Concurrent;
using AwesomeAssertions;
using Grpc.Core;
using NetRatel.AgentGateway.Contracts.V1;
using NetRatel.API.Gateway;
using NetRatel.Application.Presence;
using NetRatel.Client.Service.Gateway;
using NetRatel.Client.Service.Logging;
using Xunit;

namespace NetRatel.Tests.Client;

public sealed class GatewayPresenceExtensionSupervisorTests
{
    [Fact]
    public async Task Concurrent_shutdown_keeps_an_independent_child_failure_and_the_first_observation()
    {
        var clock = new GatewayPresenceTestClock();
        var owner = new GatewayPresenceSession(3, Guid.NewGuid(), 7, Guid.NewGuid()) { Diagnostics = new(clock) };
        var attempt = new GatewaySessionDiagnostics("https://test.example", clock);
        owner.Diagnostics.Bind(owner, attempt);
        attempt.AcknowledgeHeartbeat();
        var logs = new ConcurrentQueue<string>();
        using var stopping = new CancellationTokenSource();
        var supervisor = new GatewayPresenceExtensionSupervisor(logs.Enqueue, timeProvider: clock, nextRandom: () => 0.5);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var children = new[] { "command", "job", "control" }.Select(name =>
            new GatewayPresenceExtension(name, async (_, _, ct) =>
            {
                await release.Task;
                throw new RpcException(new Status(StatusCode.Cancelled, "private", new OperationCanceledException(ct)));
            })).ToList();
        children.Add(new("software-inventory", (_, _, _) => Task.FromException(new HttpRequestException("private"))));
        children.Add(new("file", async (_, _, _) =>
        {
            await release.Task;
            // An unattributed server cancellation is not evidence of owner cancellation.
            throw new RpcException(new Status(StatusCode.Cancelled, "private"));
        }));
        clock.Advance(TimeSpan.FromSeconds(7));
        var running = supervisor.RunForPresenceSessionAsync(owner, "secret", stopping.Token, children);
        Assert.False(running.IsCompleted);
        Assert.Single(logs);
        owner.Diagnostics.ParentStopped(attempt, new RpcException(new Status(StatusCode.Unknown, "private")));
        stopping.Cancel();
        release.SetResult();
        await running.WaitAsync(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken);
        var failures = logs.Where(line => line.Contains("failed", StringComparison.Ordinal)).ToArray();
        Assert.Equal(2, failures.Length);
        Assert.All(failures, line =>
        {
            Assert.Contains($"correlation={attempt.CorrelationId:D}", line);
            Assert.Contains("lastHeartbeatAckAge=7s", line);
            Assert.DoesNotContain("private", line);
            Assert.DoesNotContain("secret", line);
        });
        Assert.Contains("first=software-inventory/HttpRequestException, affected=file,software-inventory", owner.Diagnostics.Summary(attempt));
    }

    [Fact]
    public void Only_a_new_owners_confirmed_capability_recovers_the_outage_in_Fleet_history_and_live_logs()
    {
        var clock = new GatewayPresenceTestClock();
        var session = new GatewayPresenceSession(3, Guid.NewGuid(), 7, Guid.NewGuid()) { Diagnostics = new(clock) };
        var attempt = new GatewaySessionDiagnostics("https://test.example", clock);
        session.Diagnostics.Bind(session, attempt);
        var registry = new AgentLogGatewaySessionRegistry();
        var client = new ClientKey(session.TenantId, session.AgentId);
        const string runtime = "netratel-runtime";
        using var registration = registry.Register(client, session.ConnectionId, session.ConnectionEpoch, new AgentLogHello
        {
            Sources = { new LogSourceDescriptor { SourceId = runtime, Available = true, SupportsLive = true } }
        });
        var live = new List<GatewayLogBatchEvent>();
        registry.LogBatchAccepted += live.Add;
        void Publish(string message)
        {
            var record = ClientRuntimeLogBuffer.Capture($"[Gateway] {message}", clock.GetUtcNow());
            Assert.True(registration.TryAppend(new AgentLogBatch { Records = { AgentLogGatewayClient.ToAgentRecord(record) } }));
        }

        var unknown = new RpcException(new Status(StatusCode.Cancelled, "sensitive details"),
            new Metadata { { "x-private", "sensitive metadata" } });
        for (var i = 0; i < 12; i++)
            session.Diagnostics.Failed(session, "control", unknown, TimeSpan.FromSeconds(4), Publish);
        var error = Assert.Single(Assert.Single(live).Records);
        Assert.Equal("Error", error.Severity);
        Assert.Contains("retry=4s", error.Message);
        Assert.DoesNotContain("sensitive", error.Message);
        // A long outage spans multiple log intervals. Each error reports its own
        // interval, while recovery must account for all omitted observations.
        clock.Advance(TimeSpan.FromSeconds(31));
        session.Diagnostics.Failed(session, "control", unknown, TimeSpan.FromSeconds(4), Publish);
        Assert.Contains("attempt=13, retry=4s, suppressed=11", Assert.Single(live.Last().Records).Message);
        session.Diagnostics.Failed(session, "control", unknown, TimeSpan.FromSeconds(4), Publish);
        clock.Advance(TimeSpan.FromSeconds(6));
        var next = session with { ConnectionId = Guid.NewGuid(), ConnectionEpoch = 8 };
        next.Diagnostics.Bind(next, new GatewaySessionDiagnostics("https://test.example", clock));
        session.Diagnostics.Recovered(session, "control", Publish);
        next.Diagnostics.Recovered(next, "command", Publish);
        Assert.Equal(2, live.Count);
        next.Diagnostics.Recovered(next, "control", Publish);
        next.Diagnostics.Recovered(next, "control", Publish);
        Assert.Equal(3, live.Count);
        var resumed = Assert.Single(live.Last().Records);
        Assert.Equal("Information", resumed.Severity);
        Assert.Contains("durationSeconds=37, attempts=14, suppressed=12", resumed.Message);
        var history = registry.Query(client, new(runtime, null, 50, null, null, ["Error"], ["Gateway"], "grpc-Cancelled"));
        Assert.Equal(2, history.Records.Count);
        Assert.Contains(error, history.Records);
        Assert.Empty(registry.Query(new(4, session.AgentId), new(runtime, null, 50, null, null, null, null, null)).Records);
    }

    [Fact]
    public async Task ParentLossDuringChildFailure_CancelsRetryWithoutASecondOwner()
    {
        var clock = new GatewayPresenceTestClock();
        var supervisor = new GatewayPresenceExtensionSupervisor(_ => { }, timeProvider: clock, nextRandom: () => 0.5);
        using var stopping = new CancellationTokenSource();
        var attempts = 0;
        var owner = supervisor.RunForPresenceSessionAsync(
            new GatewayPresenceSession(3, Guid.NewGuid(), 2, Guid.NewGuid()), "token", stopping.Token,
            [new GatewayPresenceExtension("file", (_, _, _) =>
            {
                Interlocked.Increment(ref attempts);
                return Task.FromException(new RpcException(new Status(StatusCode.Unavailable, "injected")));
            })]);
        clock.HasTimer(TimeSpan.FromSeconds(1)).Should().BeTrue();
        stopping.Cancel();
        await owner.WaitAsync(TimeSpan.FromSeconds(1));
        clock.Advance(TimeSpan.FromMinutes(1));
        Volatile.Read(ref attempts).Should().Be(1);
    }

    [Fact]
    public async Task TransientChildFailure_RecoversWithoutReplacingHealthyPresence()
    {
        var supervisor = new GatewayPresenceExtensionSupervisor(_ => { });
        using var stopping = new CancellationTokenSource();
        var recovered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var attempts = 0;
        var session = new GatewayPresenceSession(3, Guid.NewGuid(), 2, Guid.NewGuid());
        var owner = supervisor.RunForPresenceSessionAsync(session, "token", stopping.Token,
            [new GatewayPresenceExtension("file", async (actualSession, _, token) =>
            {
                actualSession.Should().BeSameAs(session);
                if (Interlocked.Increment(ref attempts) == 1)
                    throw new AggregateException(new IOException("injected"),
                        new AggregateException(new RpcException(new Status(StatusCode.Unavailable, "injected"))));
                recovered.TrySetResult();
                var lifetime = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                await lifetime.Task.WaitAsync(token);
            })]);
        try
        {
            await recovered.Task.WaitAsync(TimeSpan.FromSeconds(3));
            owner.IsCompleted.Should().BeFalse();
            Volatile.Read(ref attempts).Should().Be(2);
        }
        finally
        {
            stopping.Cancel();
            await owner.WaitAsync(TimeSpan.FromSeconds(1));
        }
    }

    [Fact]
    public async Task FaultedChild_DoesNotEndTheParentPresenceOwner()
    {
        var logs = new ConcurrentQueue<string>();
        var supervisor = new GatewayPresenceExtensionSupervisor(logs.Enqueue, TimeSpan.FromMilliseconds(50));
        using var stopping = new CancellationTokenSource();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var owner = supervisor.RunForPresenceSessionAsync(
            new GatewayPresenceSession(3, Guid.NewGuid(), 2, Guid.NewGuid()),
            "test-token",
            stopping.Token,
            [
                new GatewayPresenceExtension("failed", (_, _, _) => Task.FromException(
                    new AggregateException(new IOException("injected"), new InvalidOperationException("injected")))),
                new GatewayPresenceExtension("healthy", async (_, _, cancellationToken) =>
                {
                    started.TrySetResult();
                    var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    using var registration = cancellationToken.Register(() => cancelled.TrySetCanceled(cancellationToken));
                    await cancelled.Task;
                })
            ]);

        await started.Task.WaitAsync(TimeSpan.FromSeconds(1));
        logs.Should().Contain(message => message.Contains("failed without ending presence", StringComparison.Ordinal));
        logs.Should().Contain(message => message.Contains(nameof(InvalidOperationException), StringComparison.Ordinal));
        logs.Should().NotContain(message => message.Contains("injected", StringComparison.Ordinal));
        owner.IsCompleted.Should().BeFalse();

        stopping.Cancel();
        await owner.WaitAsync(TimeSpan.FromSeconds(1));
    }

    [Fact]
    public async Task LateChild_IsBoundedAfterItsPresenceOwnerIsCancelled()
    {
        var logs = new ConcurrentQueue<string>();
        var supervisor = new GatewayPresenceExtensionSupervisor(logs.Enqueue, TimeSpan.FromMilliseconds(25));
        using var stopping = new CancellationTokenSource();
        var neverStops = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var owner = supervisor.RunForPresenceSessionAsync(
            new GatewayPresenceSession(3, Guid.NewGuid(), 2, Guid.NewGuid()),
            "test-token",
            stopping.Token,
            [new GatewayPresenceExtension("late", (_, _, _) => neverStops.Task)]);

        stopping.Cancel();
        await owner.WaitAsync(TimeSpan.FromSeconds(1));
        logs.Should().Contain(message => message.Contains("did not stop within", StringComparison.Ordinal));
    }
}
