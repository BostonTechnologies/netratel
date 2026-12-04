using AwesomeAssertions;
using Grpc.Core;
using NetRatel.Client.Service.Gateway;
using Xunit;

namespace NetRatel.Tests.Client;

public sealed class GatewayReconnectPolicyTests
{
    [Fact]
    public void FailedAdmissionsAndSixtySecondFlapsRetainBackoffUntilValidatedStableHealth()
    {
        var clock = new GatewayPresenceTestClock();
        var policy = new GatewayReconnectPolicy(clock, () => 0.5, TimeSpan.FromSeconds(120));
        policy.BeginAttempt();
        policy.FailureDelay().Should().Be(TimeSpan.FromSeconds(1));
        policy.BeginAttempt();
        policy.Acknowledged();
        clock.Advance(TimeSpan.FromSeconds(60));
        policy.Acknowledged();
        policy.FailureDelay().Should().Be(TimeSpan.FromSeconds(2));
        policy.BeginAttempt();
        policy.Acknowledged();
        for (var heartbeat = 0; heartbeat < 8; heartbeat++)
        {
            clock.Advance(TimeSpan.FromSeconds(15));
            policy.Acknowledged();
        }
        policy.FailureDelay().Should().Be(TimeSpan.FromSeconds(1));
    }

    [Fact]
    public void RetryJitterIsInjectedAndCapped()
    {
        var policy = new GatewayReconnectPolicy(new GatewayPresenceTestClock(), () => 1, TimeSpan.FromSeconds(120));
        policy.FailureDelay().Should().Be(TimeSpan.FromSeconds(1.2));
        for (var failure = 0; failure < 20; failure++)
            policy.FailureDelay().Should().BeLessThanOrEqualTo(TimeSpan.FromSeconds(30));
    }

    [Fact]
    public void NestedAggregateRequiresEveryLeafToBeRecoverable()
    {
        var transport = new AggregateException(new EndOfStreamException(),
            new AggregateException(new RpcException(new Status(StatusCode.Unavailable, "transient"))));
        GatewayReconnectPolicy.IsRecoverable(transport).Should().BeTrue();

        var rejected = new RpcException(new Status(StatusCode.PermissionDenied, "access rejected"));
        GatewayReconnectPolicy.IsRecoverable(new AggregateException(transport, rejected)).Should().BeFalse();
        GatewayReconnectPolicy.IsRecoverable(new AggregateException(transport, new InvalidOperationException())).Should().BeFalse();
        GatewayReconnectPolicy.IsRecoverable(new AggregateException(transport, new AggregateException())).Should().BeFalse();
    }

    [Fact]
    public void OwnerCancellationRequiresTheOwningTokenOnEveryLeaf()
    {
        using var owner = new CancellationTokenSource();
        using var unrelated = new CancellationTokenSource();
        owner.Cancel();
        unrelated.Cancel();
        var expected = new OperationCanceledException(owner.Token);
        var unexpected = new OperationCanceledException(unrelated.Token);

        GatewayFailure.IsOwnerCancellation(new AggregateException(new AggregateException(expected)), owner.Token).Should().BeTrue();
        GatewayFailure.IsOwnerCancellation(new AggregateException(expected, unexpected), owner.Token).Should().BeFalse();
        GatewayReconnectPolicy.IsRecoverable(new AggregateException(new IOException(), unexpected)).Should().BeFalse();
    }
}
