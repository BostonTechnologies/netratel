using NetRatel.Client.Service.RemoteSupport.V3;
using Xunit;

namespace NetRatel.Tests.Client;

public sealed class WindowsSupportRdpHostTests
{
    [Theory]
    [InlineData(0x81, true, "rdp_host_configuration_ok")]
    [InlineData(0x81, false, "rdp_nla_required")]
    [InlineData(0, true, "rdp_unsupported_windows_edition")]
    [InlineData(0x65, true, "rdp_unsupported_windows_edition")]
    public void Evaluation_edition_requires_matching_native_product_and_secure_listener(int product, bool nla, string expected)
    {
        Assert.Equal(expected, WindowsSupportRdpHost.Evaluate("Client", "EnterpriseSEval", new Version(10, 0, 26100),
            true, nla, 3389, true, (uint)product));
    }

    [Fact]
    public async Task CertificateFailureDoesNotStopSupportAndCanRecover()
    {
        var fail = true;
        var pin = new string('A', 64);
        var probe = new WindowsListenerCertificateProbe(
            () => fail ? throw new InvalidOperationException("Store unavailable") : pin, _ => { });
        var ct = TestContext.Current.CancellationToken;
        Assert.Empty(await probe.ReadAsync(ct));
        fail = false;
        Assert.Equal(pin, await probe.ReadAsync(ct));
    }

    [Theory]
    [InlineData("Server", "ServerStandard", true, true, 3389, true, "rdp_host_configuration_ok")]
    [InlineData("Client", "Professional", true, true, 3389, true, "rdp_host_configuration_ok")]
    [InlineData("Server Core", "ServerStandard", true, true, 3389, true, "rdp_unsupported_windows_installation")]
    [InlineData("Client", "Core", true, true, 3389, true, "rdp_unsupported_windows_edition")]
    [InlineData("Client", "Enterprise", false, true, 3389, true, "rdp_host_disabled")]
    [InlineData("Client", "Enterprise", true, false, 3389, true, "rdp_nla_required")]
    [InlineData("Server", "ServerDatacenter", true, true, 3390, true, "rdp_host_port_unsupported")]
    [InlineData("Server", "ServerDatacenter", true, true, 3389, false, "rdp_listener_unavailable")]
    public void PreflightChecksRdpHostWithoutAnInteractiveLogon(string installation, string edition,
        bool enabled, bool nla, int port, bool listening, string expected)
    {
        Assert.Equal(expected, WindowsSupportRdpHost.Evaluate(installation, edition, new Version(10, 0, 26100),
            enabled, nla, port, listening));
    }
}
