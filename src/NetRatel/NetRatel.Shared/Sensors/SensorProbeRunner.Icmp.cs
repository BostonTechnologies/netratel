using System.Net;
using System.ComponentModel;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using NetRatel.Shared.Contracts.Sensors;

namespace NetRatel.Shared.Sensors;

public sealed partial class SensorProbeRunner
{
    public static bool SupportsIcmp() => IcmpCapability() == SensorFailure.None;

    public static SensorFailure IcmpCapability(AddressFamily? addressFamily = null)
    {
        if (OperatingSystem.IsWindows()) return SensorFailure.None;
        if (!OperatingSystem.IsLinux()) return SensorFailure.Unsupported;
        if (addressFamily is { } family) return EchoSocketCapability(family);
        var ipv4 = EchoSocketCapability(AddressFamily.InterNetwork);
        if (ipv4 == SensorFailure.None) return ipv4;
        var ipv6 = EchoSocketCapability(AddressFamily.InterNetworkV6);
        return ipv6 is SensorFailure.None or SensorFailure.ExecutorPermissionDenied ? ipv6 : ipv4;
    }

    private async Task<SensorProbeResult> ProbeIcmpAsync(SensorEndpoint endpoint, SensorAddressPolicy policy,
        Func<CancellationToken, Task<bool>> isCurrent, long started, CancellationToken ct)
    {
        var capability = IcmpCapability();
        if (capability != SensorFailure.None) return Unknown(capability);
        var addresses = await ResolveAsync(endpoint, policy, isCurrent, ct).ConfigureAwait(false);
        await RequireCurrentAsync(endpoint, policy, isCurrent, ct).ConfigureAwait(false);
        var address = addresses[0];
        if (OperatingSystem.IsWindows())
        {
            using var ping = new Ping();
            try
            {
                var reply = await ping.SendPingAsync(address, TimeSpan.FromSeconds(SensorLimits.MaximumTimeoutSeconds),
                    [], null, ct).ConfigureAwait(false);
                return reply.Status switch
                {
                    IPStatus.Success => Up(Elapsed(started) with { RoundTripMilliseconds = reply.RoundtripTime }),
                    IPStatus.TimedOut => Down(SensorFailure.TimedOut, Elapsed(started)),
                    _ => Down(SensorFailure.NetworkUnreachable, Elapsed(started))
                };
            }
            catch (PingException error) when (error.InnerException is SocketException socketError)
            {
                return FromSocket(socketError, Elapsed(started));
            }
            catch (PingException error) when (error.InnerException is Win32Exception { NativeErrorCode: 5 })
            {
                return Unknown(SensorFailure.ExecutorPermissionDenied);
            }
            catch (PingException) { return Down(SensorFailure.ProtocolError, Elapsed(started)); }
        }

        // Linux ping sockets provide one echo without CAP_NET_RAW or a setuid helper.
        using var socket = OpenEchoSocket(address.AddressFamily);
        await socket.ConnectAsync(new IPEndPoint(address, 0), ct).ConfigureAwait(false);
        var ipv4 = address.AddressFamily == AddressFamily.InterNetwork;
        byte[] echo = ipv4 ? [8, 0, 247, 255, 0, 0, 0, 0] : [128, 0, 0, 0, 0, 0, 0, 0];
        var roundTripStart = _timeProvider.GetTimestamp();
        await socket.SendAsync(echo.AsMemory(), SocketFlags.None, ct).ConfigureAwait(false);
        var response = new byte[64];
        var length = await socket.ReceiveAsync(response.AsMemory(), SocketFlags.None, ct).ConfigureAwait(false);
        return length >= echo.Length && response[0] == (ipv4 ? 0 : 129) && response[1] == 0
            ? Up(Elapsed(started) with { RoundTripMilliseconds = _timeProvider.GetElapsedTime(roundTripStart).TotalMilliseconds })
            : Down(SensorFailure.NetworkUnreachable, Elapsed(started));
    }

    private static SensorFailure EchoSocketCapability(AddressFamily family)
    {
        try { using var socket = OpenEchoSocket(family); return SensorFailure.None; }
        catch (SocketException error)
        {
            return error.SocketErrorCode == SocketError.AccessDenied
                ? SensorFailure.ExecutorPermissionDenied : SensorFailure.Unsupported;
        }
    }

    private static Socket OpenEchoSocket(AddressFamily family) => new(family, SocketType.Dgram,
        family == AddressFamily.InterNetwork ? ProtocolType.Icmp : ProtocolType.IcmpV6);
}
