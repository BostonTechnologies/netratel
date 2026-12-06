using NetRatel.Client.Service.RemoteDesktop;
using Xunit;

namespace NetRatel.Tests.Client;

public sealed class RemoteSupportLegacyServiceOverrideTests
{
    [Fact]
    public void RetiringTheLegacyOverridePreservesOtherServiceValuesAndIsIdempotent()
    {
        string[] assigned =
        [
            "NETRATEL_REMOTE_DESKTOP_POC_ENABLED=true",
            "NETRATEL_GATEWAY=office.example",
            "NetRatel_Remote_Desktop_Poc_Enabled=false",
            "NETRATEL_REMOTE_DESKTOP_POC_ENABLED_OTHER=leave",
            "NETRATEL_TEST_VALUE=contains=equals"
        ];

        var migrated = RemoteDesktopUserHelperConstants.WithoutLegacyServiceOverride(assigned);
        Assert.Equal(["NETRATEL_GATEWAY=office.example", "NETRATEL_REMOTE_DESKTOP_POC_ENABLED_OTHER=leave",
            "NETRATEL_TEST_VALUE=contains=equals"], migrated);
        Assert.Equal(migrated, RemoteDesktopUserHelperConstants.WithoutLegacyServiceOverride(migrated));
        Assert.Empty(RemoteDesktopUserHelperConstants.WithoutLegacyServiceOverride(["NETRATEL_REMOTE_DESKTOP_POC_ENABLED="]));
    }
}
