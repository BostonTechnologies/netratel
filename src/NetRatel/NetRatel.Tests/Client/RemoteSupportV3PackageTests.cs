using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using NetRatel.Client.Service.RemoteSupport.V3;
using NetRatel.Shared.Contracts.RemoteSupport;
using Xunit;

namespace NetRatel.Tests.Client;

public sealed class RemoteSupportV3PackageTests
{
    [Theory]
    [InlineData(null, RemoteSupportV3Readiness.ClientDisabled)]
    [InlineData("false", RemoteSupportV3Readiness.ClientDisabled)]
    [InlineData("invalid", RemoteSupportV3Readiness.InvalidClientConfiguration)]
    [InlineData("true", RemoteSupportV3Readiness.Ready)]
    public void OnlyExplicitValidEnablementEnablesTheCanary(string? configured, string expected) =>
        Assert.Equal(expected, RemoteSupportV3Host.ReadConfiguration(configured));

    [Fact]
    public void ManifestBindsTheExecutableToThePackagedVersionAndSource()
    {
        const string version = "1.2.3-beta.4";
        var source = new string('a', 40);
        byte[] image = [1, 2, 3];
        byte[] manifest = JsonSerializer.SerializeToUtf8Bytes(new
        {
            schema = "netratel.client.manifest.v1",
            product = "NetRatel.Client",
            runtimeId = "win-x64",
            executable = "NetRatel.Client.exe",
            version,
            commitSha = source,
            executableSha256 = System.Convert.ToHexString(SHA256.HashData(image))
        });
        Assert.True(Matches(image, version, source));
        Assert.False(Matches([1, 2, 4], version, source));
        Assert.False(Matches(image, "1.2.3", source));
        Assert.False(Matches(image, version, new string('b', 40)));

        bool Matches(byte[] executable, string fileVersion, string revision)
        {
            using var file = new MemoryStream(executable);
            using var metadata = new MemoryStream(manifest);
            return WindowsSupportPackage.MatchesManifest(metadata, file, fileVersion, revision);
        }
    }
}
