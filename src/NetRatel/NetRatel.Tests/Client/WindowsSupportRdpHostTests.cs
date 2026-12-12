using NetRatel.Client.Service.RemoteSupport.V3;
using Xunit;

namespace NetRatel.Tests.Client;

public sealed class WindowsSupportRdpHostTests
{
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
