using System;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Google.Protobuf.WellKnownTypes;
using Grpc.Core;
using Grpc.Net.Client;
using NetRatel.AgentGateway.Contracts.V1;
using NetRatel.Shared.Contracts.Sensors;
using NetRatel.Shared.Sensors;

namespace NetRatel.Client.Service.Gateway;

public sealed class AgentSensorGatewayClient(GatewayClientOptions options, string version, Action<string> log)
{
    private readonly SensorProbeRunner _runner = new(TimeProvider.System);

    public async Task RunForPresenceSessionAsync(GatewayPresenceSession session, string accessToken, CancellationToken ct)
    {
        if (!Uri.TryCreate(options.Endpoint, UriKind.Absolute, out var endpoint) || endpoint.Scheme != Uri.UriSchemeHttps)
            return;
        using var channel = GrpcChannel.ForAddress(endpoint, new GrpcChannelOptions
        {
            MaxReceiveMessageSize = SensorLimits.MaximumGatewayOfferBytes,
            MaxSendMessageSize = 4096
        });
        await RunForPresenceSessionAsync(new AgentSensorGateway.AgentSensorGatewayClient(channel), session, accessToken, ct)
            .ConfigureAwait(false);
    }

    internal async Task RunForPresenceSessionAsync(AgentSensorGateway.AgentSensorGatewayClient gateway,
        GatewayPresenceSession session, string accessToken, CancellationToken ct)
    {
        var hello = new SensorGatewayHello
        {
            Version = SensorLimits.GatewayVersion, ConnectionId = session.ConnectionId.ToString("D"),
            ConnectionEpoch = session.ConnectionEpoch, ClientVersion = version.Split(' ', StringSplitOptions.RemoveEmptyEntries).Last(),
            SupportedKinds = SensorProbeRunner.SupportsIcmp() ? SensorLimits.AllKinds :
                SensorLimits.AllKinds & ~SensorLimits.Capability(SensorKind.Icmp)
        };
        var delay = TimeSpan.FromSeconds(1);
        while (!ct.IsCancellationRequested)
        {
            try
            {
                var offer = await gateway.LeaseAsync(hello, Auth(session, accessToken), DateTime.UtcNow.AddSeconds(5), ct)
                    .ResponseAsync.ConfigureAwait(false);
                if (offer.Version != SensorLimits.GatewayVersion) return;
                delay = TimeSpan.FromMilliseconds(Math.Clamp(offer.RetryAfterMilliseconds, 500, 30000));
                if (offer.Poll is not null)
                    await RunAsync(gateway, offer, session, accessToken, ct).ConfigureAwait(false);
                session.Diagnostics.Recovered(session, "sensors", log);
            }
            catch (RpcException error) when (error.StatusCode == StatusCode.Unimplemented)
            {
                // Keep communicating with an older server through the original gateway services.
                delay = TimeSpan.FromMinutes(2);
            }
            catch (Exception error) when (GatewayFailure.IsOwnerCancellation(error, ct)) { return; }
            catch (Exception error) when (error is RpcException or HttpRequestException)
            {
                delay = TimeSpan.FromSeconds(15);
                session.Diagnostics.Failed(session, "sensors", error, ct.IsCancellationRequested ? null : delay, log);
            }
            await Task.Delay(delay, ct).ConfigureAwait(false);
        }
    }

    private async Task RunAsync(AgentSensorGateway.AgentSensorGatewayClient gateway, SensorGatewayOffer offer,
        GatewayPresenceSession session, string accessToken, CancellationToken ct)
    {
        var poll = offer.Poll;
        if (poll.ConnectionId != session.ConnectionId.ToString("D") || poll.ConnectionEpoch != session.ConnectionEpoch ||
            poll.ScopeFingerprint.Length != 64 ||
            offer.Deadline is null || offer.ProtectedHosts.Count > 128 || offer.ProtectedNetworks.Count > 128 ||
            offer.Credential.Length > 8192) return;
        var expires = offer.Deadline.ToDateTimeOffset();
        var remaining = expires - DateTimeOffset.UtcNow;
        if (!Guid.TryParseExact(poll.PollId, "D", out var pollId) || !Guid.TryParseExact(poll.LeaseId, "D", out var leaseId)) return;
        var started = System.Diagnostics.Stopwatch.GetTimestamp();
        var trace = $"poll={pollId:D} lease={leaseId:D} revision={poll.Revision} epoch={poll.ConnectionEpoch}";
        log($"Debug: Sensor offer received {trace} remainingMs={remaining.TotalMilliseconds:F0}");
        if (remaining <= TimeSpan.Zero || remaining > TimeSpan.FromSeconds(SensorLimits.MaximumTimeoutSeconds + 10)) return;
        using var deadline = new CancellationTokenSource(remaining);
        using var work = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token, ct);
        SensorProbeResult result;
        try
        {
            var settings = SensorValidation.Normalize(JsonSerializer.Deserialize(offer.Settings.Span,
                SensorJsonContext.Default.SensorSettings) ?? throw new SensorValidationException("invalid_sensor_assignment"));
            var approval = SensorTargetPolicy.Normalize(JsonSerializer.Deserialize(offer.Approval.Span,
                SensorJsonContext.Default.SensorTargetApproval) ?? throw new SensorValidationException("invalid_sensor_approval"));
            if (settings.Source != new SensorSource(SensorSourceKind.Client, session.AgentId))
                throw new SensorValidationException("invalid_sensor_executor");
            var addressScope = SensorAddressPolicy.FromConfiguration(approval.PrivateNetworks, offer.ProtectedNetworks, offer.ProtectedHosts);
            var secret = offer.Credential.IsEmpty ? null : offer.Credential.ToStringUtf8();
            Task<bool> Current(CancellationToken token) => CheckAsync(gateway, poll, session, accessToken, token);
            using var monitor = CancellationTokenSource.CreateLinkedTokenSource(work.Token);
            var watch = WatchAsync(Current, monitor.Token, work);
            try
            {
                result = await _runner.RunAsync(settings, approval, addressScope, secret, Current, work.Token, expires).ConfigureAwait(false);
            }
            finally
            {
                await monitor.CancelAsync().ConfigureAwait(false);
                await watch.ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested || deadline.IsCancellationRequested) { return; }
        catch (OperationCanceledException) when (work.IsCancellationRequested) { result = SensorProbeRunner.Unknown(SensorFailure.Cancelled); }
        catch (Exception error) when (error is SensorValidationException or JsonException or FormatException)
        {
            result = SensorProbeRunner.Unknown(SensorFailure.PolicyDenied);
        }
        if (deadline.IsCancellationRequested || DateTimeOffset.UtcNow >= expires) return;
        log($"Debug: Sensor probe completed {trace} elapsedMs={System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds:F0} outcome={result.Outcome} failure={result.Failure}");
        await gateway.CompleteAsync(Report(poll, result), Auth(session, accessToken), DateTime.UtcNow.AddSeconds(4), ct)
            .ResponseAsync.ConfigureAwait(false);
    }

    private static async Task<bool> CheckAsync(AgentSensorGateway.AgentSensorGatewayClient gateway, SensorGatewayPoll poll,
        GatewayPresenceSession session, string accessToken, CancellationToken ct)
    {
        var response = await gateway.CheckAsync(poll, Auth(session, accessToken), DateTime.UtcNow.AddSeconds(3), ct)
            .ResponseAsync.ConfigureAwait(false);
        return response.Accepted;
    }

    private static async Task WatchAsync(Func<CancellationToken, Task<bool>> current, CancellationToken ct, CancellationTokenSource work)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
        try
        {
            while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
            {
                if (await current(ct).ConfigureAwait(false)) continue;
                await work.CancelAsync().ConfigureAwait(false);
                return;
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
        catch (RpcException error) when (ct.IsCancellationRequested && error.StatusCode == StatusCode.Cancelled) { return; }
        catch
        {
            await work.CancelAsync().ConfigureAwait(false);
            throw;
        }
    }

    private static SensorGatewayResult Report(SensorGatewayPoll poll, SensorProbeResult result)
    {
        var values = result.Measurements;
        var report = new SensorGatewayResult
        {
            Poll = poll, Outcome = (uint)result.Outcome, Failure = (uint)result.Failure,
            ObservedAt = Timestamp.FromDateTimeOffset(DateTimeOffset.UtcNow), ResponseTruncated = values.ResponseTruncated
        };
        if (values.TotalMilliseconds is { } total) report.ElapsedMilliseconds = total;
        if (values.HttpStatus is { } status) report.HttpStatus = status;
        if (values.ResponseBytes is { } bytes) report.ResponseBytes = bytes;
        if (values.HeadersMilliseconds is { } headers) report.HeadersMilliseconds = headers;
        if (values.ConnectMilliseconds is { } connect) report.ConnectMilliseconds = connect;
        if (values.DnsAnswers is { } answers) report.DnsAnswers = answers;
        if (values.RoundTripMilliseconds is { } roundTrip) report.RoundTripMilliseconds = roundTrip;
        if (values.CertificateExpiresAtUtc is { } expires) report.CertificateExpiry = Timestamp.FromDateTimeOffset(expires);
        if (values.CertificateDaysRemaining is { } days) report.CertificateDaysRemaining = days;
        return report;
    }

    private static Metadata Auth(GatewayPresenceSession session, string token) =>
        [new Metadata.Entry("Authorization", "Bearer " + session.GetAccessToken(token))];
}
