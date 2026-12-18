using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using NetRatel.Shared.Contracts.Sensors;

namespace NetRatel.Shared.Sensors;

public sealed partial class SensorProbeRunner(TimeProvider timeProvider)
{
    private readonly TimeProvider _timeProvider = timeProvider;

    public async Task<SensorProbeResult> RunAsync(SensorSettings settings, SensorTargetApproval approval,
        SensorAddressPolicy policy, string? secret, Func<CancellationToken, Task<bool>> isCurrent, CancellationToken ct,
        DateTimeOffset? leaseDeadline = null)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(settings.TimeoutSeconds), _timeProvider);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, timeout.Token);
        var token = linked.Token;
        var started = _timeProvider.GetTimestamp();
        try
        {
            if (!SensorTargetPolicy.Grants(approval, settings.Source, settings.Target))
                return Unknown(SensorFailure.PolicyDenied);
            var endpoint = SensorValidation.Endpoint(settings.Target);
            if (settings.Target is DnsSensorTarget dns)
                return await ProbeDnsAsync(dns, approval, policy, isCurrent, started, token).ConfigureAwait(false);
            await RequireCurrentAsync(endpoint, policy, isCurrent, token).ConfigureAwait(false);
            return settings.Target switch
            {
                HttpSensorTarget http => await ProbeHttpAsync(http, policy, approval, secret, isCurrent, started, token).ConfigureAwait(false),
                TcpSensorTarget => await ProbeTcpAsync(endpoint, policy, isCurrent, token).ConfigureAwait(false),
                TlsSensorTarget => await ProbeTlsAsync(endpoint, policy, isCurrent, started, token).ConfigureAwait(false),
                IcmpSensorTarget => await ProbeIcmpAsync(endpoint, policy, isCurrent, started, settings.TimeoutSeconds, leaseDeadline, token).ConfigureAwait(false),
                _ => Unknown(SensorFailure.Unsupported)
            };
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested) { return Down(SensorFailure.TimedOut, Elapsed(started)); }
        catch (HttpRequestException error) when (error.InnerException is SensorProbeException denied) { return denied.Result; }
        catch (SensorProbeException error) { return error.Result; }
        catch (SocketException error) { return FromSocket(error, Elapsed(started)); }
        catch (HttpRequestException error) { return FromHttp(error, Elapsed(started)); }
        catch (IOException) { return Down(SensorFailure.ProtocolError, Elapsed(started)); }
    }

    private SensorMeasurements Elapsed(long started) =>
        new(TotalMilliseconds: _timeProvider.GetElapsedTime(started).TotalMilliseconds);

    private static SensorProbeResult FromSocket(SocketException error, SensorMeasurements measurements) => error.SocketErrorCode switch
    {
        SocketError.HostNotFound or SocketError.NoData => Down(SensorFailure.NameNotFound, measurements),
        SocketError.ConnectionRefused => Down(SensorFailure.ConnectionRefused, measurements),
        SocketError.NetworkUnreachable or SocketError.HostUnreachable => Down(SensorFailure.NetworkUnreachable, measurements),
        SocketError.TimedOut => Down(SensorFailure.TimedOut, measurements),
        SocketError.AccessDenied => Unknown(SensorFailure.ExecutorPermissionDenied),
        SocketError.AddressFamilyNotSupported or SocketError.ProtocolNotSupported or
            SocketError.OperationNotSupported => Unknown(SensorFailure.Unsupported),
        _ => Down(SensorFailure.ProtocolError, measurements)
    };

    private static SensorProbeResult FromHttp(HttpRequestException error, SensorMeasurements measurements) =>
        error.InnerException is SocketException socket ? FromSocket(socket, measurements) : error.HttpRequestError switch
        {
            HttpRequestError.SecureConnectionError => Down(SensorFailure.TlsUntrusted, measurements),
            HttpRequestError.NameResolutionError => Down(SensorFailure.NameNotFound, measurements),
            _ => Down(SensorFailure.ProtocolError, measurements)
        };

    public static SensorProbeResult Unknown(SensorFailure reason) => new(SensorOutcome.Unknown, reason, new());

    private static SensorProbeResult Down(SensorFailure reason, SensorMeasurements measurements) =>
        new(SensorOutcome.Down, reason, measurements);

    private static SensorProbeResult Up(SensorMeasurements measurements) => new(SensorOutcome.Up, SensorFailure.None, measurements);

    private static async Task RequireCurrentAsync(SensorEndpoint endpoint, SensorAddressPolicy policy,
        Func<CancellationToken, Task<bool>> isCurrent, CancellationToken ct)
    {
        if (!policy.AllowsHost(endpoint.Host) || !await isCurrent(ct).ConfigureAwait(false))
            throw new SensorProbeException(Unknown(SensorFailure.PolicyDenied));
    }

    private static async Task<IPAddress[]> ResolveAsync(SensorEndpoint endpoint, SensorAddressPolicy policy,
        Func<CancellationToken, Task<bool>> isCurrent, CancellationToken ct)
    {
        await RequireCurrentAsync(endpoint, policy, isCurrent, ct).ConfigureAwait(false);
        var addresses = IPAddress.TryParse(endpoint.Host, out var literal)
            ? [literal] : await Dns.GetHostAddressesAsync(endpoint.Host + ".", ct).ConfigureAwait(false);
        if (addresses.Length == 0) throw new SensorProbeException(Down(SensorFailure.NameNotFound, new()));
        if (addresses.Length > SensorLimits.MaximumDnsAnswers || addresses.Any(address => !policy.AllowsAddress(address)))
            throw new SensorProbeException(Unknown(SensorFailure.PolicyDenied));
        return addresses.Select(SensorAddressPolicy.Normalize).Distinct().ToArray();
    }

    private async Task<(NetworkStream Stream, double Milliseconds)> ConnectAsync(SensorEndpoint endpoint, SensorAddressPolicy policy,
        Func<CancellationToken, Task<bool>> isCurrent, CancellationToken ct)
    {
        var addresses = await ResolveAsync(endpoint, policy, isCurrent, ct).ConfigureAwait(false);
        await RequireCurrentAsync(endpoint, policy, isCurrent, ct).ConfigureAwait(false);
        SocketException? last = null;
        foreach (var address in addresses.Take(3))
        {
            var socket = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
            try
            {
                var connectStart = _timeProvider.GetTimestamp();
                await socket.ConnectAsync(new IPEndPoint(address, endpoint.Port), ct).ConfigureAwait(false);
                return (new NetworkStream(socket, ownsSocket: true), _timeProvider.GetElapsedTime(connectStart).TotalMilliseconds);
            }
            catch (SocketException error)
            {
                socket.Dispose();
                last = error;
            }
            catch
            {
                socket.Dispose();
                throw;
            }
        }
        throw last ?? new SocketException((int)SocketError.HostNotFound);
    }

    private async Task<SensorProbeResult> ProbeTcpAsync(SensorEndpoint endpoint, SensorAddressPolicy policy,
        Func<CancellationToken, Task<bool>> isCurrent, CancellationToken ct)
    {
        var started = _timeProvider.GetTimestamp();
        var connected = await ConnectAsync(endpoint, policy, isCurrent, ct).ConfigureAwait(false);
        await using var connection = connected.Stream;
        return Up(Elapsed(started) with { ConnectMilliseconds = connected.Milliseconds });
    }

    private sealed class SensorProbeException(SensorProbeResult result) : Exception("sensor_probe_rejected")
    {
        public SensorProbeResult Result { get; } = result;
    }
}
