using System.Buffers.Binary;
using System.Text;
using NetRatel.Client.Service.Updates;
using Xunit;

namespace NetRatel.Tests.Client;

public sealed class BundleExtractionCacheTests : IDisposable
{
    private const string Active = "A234567890ab";
    private const string Previous = "B234567890ab";
    private const string Obsolete = "C234567890ab";
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"netratel-cache-{Guid.NewGuid():N}");

    [Fact]
    public void ReadsExactBundleIdFromAppHostHeaderAndRejectsCorruptHeader()
    {
        Directory.CreateDirectory(_root);
        var executable = Path.Combine(_root, "NetRatel.Client");
        var bytes = new byte[128];
        BinaryPrimitives.WriteInt64LittleEndian(bytes.AsSpan(8), 64);
        Convert.FromHexString("8B1202B96A612038727B930214D7A03213F5B9E6EFAE3318EE3B2DCE24B36AAE").CopyTo(bytes, 16);
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(64), 6);
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(72), 1);
        bytes[76] = 12;
        Encoding.ASCII.GetBytes(Previous).CopyTo(bytes, 77);
        File.WriteAllBytes(executable, bytes);
        Assert.Equal(Previous, BundleExtractionCache.ReadBundleId(executable));

        bytes[77] = (byte)'/';
        File.WriteAllBytes(executable, bytes);
        Assert.Null(BundleExtractionCache.ReadBundleId(executable));
    }

    [Fact]
    public void ReclaimsOnlyOwnedObsoleteCachesAndReportsAllocatedBytes()
    {
        if (!OperatingSystem.IsLinux()) return;
        var active = Cache(Active);
        var previous = Cache(Previous);
        var old = Cache(Obsolete);
        var inProgress = Cache("1982");
        var otherApplication = Path.Combine(_root, "custom base", "Other.Client", Obsolete);
        Directory.CreateDirectory(otherApplication);

        var logs = new List<string>();
        Assert.True(BundleExtractionCache.Reconcile(active, Active, Previous, logs.Add, TestContext.Current.CancellationToken));
        Assert.False(Directory.Exists(old));
        Assert.True(Directory.Exists(active));
        Assert.True(Directory.Exists(previous));
        Assert.True(Directory.Exists(inProgress));
        Assert.True(Directory.Exists(otherApplication));
        Assert.Matches(@"removed 1 directories and reclaimed [1-9]\d* allocated bytes", Assert.Single(logs));

        logs.Clear();
        Assert.True(BundleExtractionCache.Reconcile(active, Active, Previous, logs.Add, TestContext.Current.CancellationToken));
        Assert.Contains("removed 0 directories and reclaimed 0 allocated bytes", Assert.Single(logs));
    }

    [Fact]
    public void OpenFileAndLinkedTreesStayIntactUntilSafeToReconcile()
    {
        if (!OperatingSystem.IsLinux()) return;
        var active = Cache(Active);
        var previous = Cache(Previous);
        var obsolete = Cache(Obsolete);
        var referenced = Path.Combine(obsolete, "libclient.so");
        File.WriteAllText(referenced, "running reference");
        var linked = Path.Combine(Path.GetDirectoryName(active)!, "D234567890ab");
        Directory.CreateSymbolicLink(linked, previous);
        var logs = new List<string>();
        using (File.OpenRead(referenced))
        {
            Assert.False(BundleExtractionCache.Reconcile(active, Active, Previous, logs.Add, TestContext.Current.CancellationToken));
            Assert.True(File.Exists(Path.Combine(obsolete, "NetRatel.Client.dll")));
            Assert.True(File.Exists(referenced));
        }
        Assert.False(BundleExtractionCache.Reconcile(active, Active, Previous, logs.Add, TestContext.Current.CancellationToken));
        Assert.False(Directory.Exists(obsolete));
        Assert.True(Directory.Exists(linked));
        Assert.True(Directory.Exists(previous));
    }

    private string Cache(string id)
    {
        var path = Path.Combine(_root, "custom base", "NetRatel.Client", id);
        Directory.CreateDirectory(path);
        File.WriteAllBytes(Path.Combine(path, "NetRatel.Client.dll"), new byte[4096]);
        return path;
    }

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }
}
