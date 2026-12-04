using System.Net.NetworkInformation;
using System.Net.Sockets;
using NetRatel.Shared.Contracts.Sensors;
using NetRatel.Shared.Sensors;
using Xunit;

namespace NetRatel.Tests.Monitoring;

[Trait("category", "manual-integration")]
public sealed class WindowsIcmpSensorTests
{
    [Fact]
    public async Task Windows_client_echoes_to_an_approved_local_interface()
    {
        Assert.True(OperatingSystem.IsWindows(), "This fixture exercises the Windows Client's ICMP API.");
        Assert.True(SensorProbeRunner.SupportsIcmp());
        var address = NetworkInterface.GetAllNetworkInterfaces()
            .Where(network => network.OperationalStatus == OperationalStatus.Up)
            .SelectMany(network => network.GetIPProperties().UnicastAddresses)
            .Select(entry => entry.Address)
            .First(ip => ip.AddressFamily == AddressFamily.InterNetwork && SensorAddressPolicy.IsPrivateAddress(ip));
        var source = new SensorSource(SensorSourceKind.Client, Guid.NewGuid());
        var target = new IcmpSensorTarget(address.ToString());
        var settings = new SensorSettings("Windows ICMP fixture", source, target);
        var approval = SensorTargetPolicy.Normalize(new(source, SensorProtocol.Icmp, target.Host, 0)
        { PrivateNetworks = [$"{address}/32"] });
        var policy = SensorAddressPolicy.FromConfiguration(approval.PrivateNetworks, [], []);
        var result = await new SensorProbeRunner(TimeProvider.System).RunAsync(
            settings, approval, policy, null, _ => Task.FromResult(true), TestContext.Current.CancellationToken);
        Assert.Equal((SensorOutcome.Up, SensorFailure.None), (result.Outcome, result.Failure));
        Assert.True(result.Measurements.RoundTripMilliseconds >= 0);
    }
}
