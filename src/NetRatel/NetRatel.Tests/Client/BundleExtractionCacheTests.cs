using System.Buffers.Binary;
using System.Diagnostics;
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

    [Theory]
    [InlineData(16)]
    [InlineData(12 * 1024 * 1024 + 64 * 1024 - 12)]
    public void ReadsExactBundleIdFromAppHostHeaderAndRejectsCorruptHeader(int markerPosition)
    {
        Directory.CreateDirectory(_root);
        var executable = Path.Combine(_root, "NetRatel.Client");
        var headerPosition = markerPosition + 48;
        var bytes = new byte[headerPosition + 64];
        BinaryPrimitives.WriteInt64LittleEndian(bytes.AsSpan(markerPosition - 8), headerPosition);
        Convert.FromHexString("8B1202B96A612038727B930214D7A03213F5B9E6EFAE3318EE3B2DCE24B36AAE").CopyTo(bytes, markerPosition);
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(headerPosition), 6);
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(headerPosition + 8), 1);
        bytes[headerPosition + 12] = 12;
        Encoding.ASCII.GetBytes(Previous).CopyTo(bytes, headerPosition + 13);
        File.WriteAllBytes(executable, bytes);
        Assert.Equal(Previous, BundleExtractionCache.ReadBundleId(executable));

        bytes[headerPosition + 13] = (byte)'/';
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

    [Fact]
    public async Task ExitedClientProcessDoesNotPinObsoleteCaches()
    {
        if (!OperatingSystem.IsLinux()) return;
        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var start = new ProcessStartInfo("python3") { RedirectStandardOutput = true, RedirectStandardInput = true };
        start.ArgumentList.Add("-c");
        start.ArgumentList.Add("""
            import ctypes, os, sys
            pid = os.fork()
            if pid == 0:
                result = ctypes.CDLL(None).prctl(15, b"NetRatel.Client", 0, 0, 0)
                os._exit(result != 0)
            try:
                exited = os.waitid(os.P_PID, pid, os.WEXITED | os.WNOWAIT)
                assert exited.si_status == 0
                print(pid, flush=True)
                sys.stdin.read()
            finally:
                os.waitpid(pid, 0)
            """);
        using var parent = Process.Start(start)!;
        try
        {
            var child = await parent.StandardOutput.ReadLineAsync(budget.Token);
            Assert.True(int.TryParse(child, out var childId));
            using var exited = Process.GetProcessById(childId);
            Assert.Equal("NetRatel.Client", exited.ProcessName);

            var active = Cache(Active);
            var obsolete = Cache(Obsolete);
            Assert.True(BundleExtractionCache.Reconcile(active, Active, null, _ => { }, budget.Token));
            Assert.False(Directory.Exists(obsolete));
        }
        finally
        {
            parent.StandardInput.Close();
            await parent.WaitForExitAsync(budget.Token);
        }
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
