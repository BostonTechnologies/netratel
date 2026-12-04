using AwesomeAssertions;
using Xunit;

namespace NetRatel.Tests.Client;

public sealed class PrimaryCardGatewayRemoteSupportCutoverSourceTests
{
    [Fact]
    public void ClientGridView_Routes_AgentId_Records_To_The_Attended_RemoteSupportDialog()
    {
        var source = ReadRepositoryFile("NetRatel.Web", "Components", "Pages", "Clients", "ClientGridView.razor");

        source.Should().Contain("RemoteSupportV3Dialog");
        source.Should().Contain("CanOpenRemoteSupport");
        source.Should().Contain("OpenRemoteSupportAsync");
        source.Should().Contain("client.AgentId");
    }

    private static string ReadRepositoryFile(params string[] segments)
    {
        var repositoryRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../../../"));
        return File.ReadAllText(Path.Combine([repositoryRoot, "src", "NetRatel", .. segments]));
    }
}
