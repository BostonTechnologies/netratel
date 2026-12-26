using Grpc.Core;
using NetRatel.Application.Presence;
using NetRatel.Infrastructure.Persistence;
using Npgsql;

namespace NetRatel.API.Gateway;

internal sealed class GatewayCapabilityLeasePublisher(
    GatewayCapabilityDirectory directory,
    Guid replicaId,
    Guid instanceId,
    TimeProvider clock,
    ILogger<GatewayCapabilityLeasePublisher> logger)
{
    private static readonly TimeSpan RenewalInterval = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan QueryBudget = TimeSpan.FromSeconds(3);
    private readonly GatewayCapabilityDirectory _directory = directory;
    private readonly TimeProvider _clock = clock;
    private readonly ILogger _logger = logger;

    public async Task<RegistrationLease> PublishAsync(OwnerKey owner, GatewayCapability capability, Guid registrationId,
        Func<bool> isCurrent, Action retire, CancellationToken cancellationToken)
    {
        GatewayCapabilityLease? entry = null;
        try
        {
            using var deadline = new CancellationTokenSource(QueryBudget, _clock);
            using var attempt = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, deadline.Token);
            var generation = await _directory.ReserveGenerationAsync(attempt.Token).ConfigureAwait(false);
            attempt.Token.ThrowIfCancellationRequested();
            if (!isCurrent()) throw Replaced();

            // The local provisional stream exists before we reserve its generation.
            // If another local stream has since replaced it, we must not publish.
            entry = new(owner, capability, replicaId, instanceId, registrationId, generation);
            var remaining = await _directory.PublishAsync(entry, attempt.Token).ConfigureAwait(false);
            attempt.Token.ThrowIfCancellationRequested();
            if (remaining <= TimeSpan.Zero || !isCurrent()) throw Replaced();
            return new RegistrationLease(this, entry, remaining, retire);
        }
        catch (Exception failure) when (IsStoreFault(failure, cancellationToken))
        {
            _logger.LogWarning("Gateway capability registration failed ({Capability}, {FailureType}).", capability, failure.GetType().Name);
            if (entry is not null) await ReleaseAsync(entry).ConfigureAwait(false);
            throw Unavailable();
        }
        catch
        {
            if (entry is not null) await ReleaseAsync(entry).ConfigureAwait(false);
            throw;
        }
    }

    private async Task ReleaseAsync(GatewayCapabilityLease entry)
    {
        try
        {
            using var deadline = new CancellationTokenSource(QueryBudget, _clock);
            await _directory.ReleaseAsync(entry, deadline.Token).ConfigureAwait(false);
        }
        catch (Exception failure) when (IsStoreFault(failure, CancellationToken.None))
        {
            // The database deadline still bounds any lease left by an interrupted release.
            _logger.LogWarning("Gateway capability release failed ({Capability}, {FailureType}).", entry.Capability, failure.GetType().Name);
        }
    }

    private static bool IsStoreFault(Exception error, CancellationToken caller) =>
        !caller.IsCancellationRequested && error is NpgsqlException or TimeoutException or OperationCanceledException;

    private static RpcException Replaced() =>
        new(new Status(StatusCode.Aborted, "The gateway capability registration is no longer current."));

    private static RpcException Unavailable() =>
        new(new Status(StatusCode.Unavailable, "The gateway capability owner could not be verified."));

    internal sealed class RegistrationLease(GatewayCapabilityLeasePublisher publisher, GatewayCapabilityLease entry,
        TimeSpan initialLifetime, Action retire) : IAsyncDisposable
    {
        private readonly long _started = publisher._clock.GetTimestamp();

        public async Task SetReadinessAsync(GatewayCapabilityReadinessMetadata metadata, Func<bool> isCurrent,
            CancellationToken cancellationToken)
        {
            try
            {
                if (!isCurrent()) throw Replaced();
                using var deadline = new CancellationTokenSource(QueryBudget, publisher._clock);
                using var attempt = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, deadline.Token);
                var written = await publisher._directory.SetReadinessAsync(entry, metadata, attempt.Token).ConfigureAwait(false);
                attempt.Token.ThrowIfCancellationRequested();
                if (!written || !isCurrent()) throw Replaced();
            }
            catch (Exception failure) when (IsStoreFault(failure, cancellationToken))
            {
                retire();
                publisher._logger.LogWarning("Gateway capability readiness publication failed ({Capability}, {FailureType}).",
                    entry.Capability, failure.GetType().Name);
                throw Unavailable();
            }
            catch
            {
                retire();
                throw;
            }
        }

        public async Task RenewAsync(CancellationToken cancellationToken)
        {
            var renewedAt = _started;
            var lifetime = initialLifetime;
            try
            {
                while (true)
                {
                    var remaining = lifetime - publisher._clock.GetElapsedTime(renewedAt);
                    if (remaining <= TimeSpan.Zero) throw Replaced();
                    var wait = TimeSpan.FromTicks(Math.Min(RenewalInterval.Ticks, remaining.Ticks / 2));
                    await Task.Delay(wait, publisher._clock, cancellationToken).ConfigureAwait(false);

                    remaining = lifetime - publisher._clock.GetElapsedTime(renewedAt);
                    if (remaining <= TimeSpan.Zero) throw Replaced();

                    var budget = remaining < QueryBudget ? remaining : QueryBudget;
                    using var deadline = new CancellationTokenSource(budget, publisher._clock);
                    using var attempt = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, deadline.Token);
                    renewedAt = publisher._clock.GetTimestamp();
                    lifetime = await publisher._directory.RenewAsync(entry, attempt.Token).ConfigureAwait(false);
                    attempt.Token.ThrowIfCancellationRequested();
                }
            }
            catch (Exception failure) when (IsStoreFault(failure, cancellationToken))
            {
                publisher._logger.LogWarning("Gateway capability renewal failed ({Capability}, {FailureType}).",
                    entry.Capability, failure.GetType().Name);
                throw Unavailable();
            }
            finally
            {
                // Make the exact local registration unselectable before the
                // duplex session waits for its remaining transport workers.
                retire();
            }
        }

        public async ValueTask DisposeAsync()
        {
            retire();
            await publisher.ReleaseAsync(entry).ConfigureAwait(false);
        }
    }
}
