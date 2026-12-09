using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;

namespace NetRatel.Client.Service.Updates;

/// <summary>Reclaims only complete apphost extraction directories after native update acceptance.</summary>
internal static class BundleExtractionCache
{
    private const string Product = "NetRatel.Client";
    private const string ProductAssembly = Product + ".dll";
    private const int MaximumDirectories = 64;
    private const int MaximumEntries = 4096;
    private const int AppHostWindowSize = 64 * 1024;
    private const long MaximumAppHostScanBytes = 64 * 1024 * 1024;
    private static readonly byte[] BundleMarker = Convert.FromHexString("8B1202B96A612038727B930214D7A03213F5B9E6EFAE3318EE3B2DCE24B36AAE");
    private static StringComparison PathComparison => OperatingSystem.IsWindows()
        ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    internal static bool Reconcile(string extraction, string expectedActiveId, string? fallbackId,
        Action<string> log, CancellationToken ct)
    {
        var active = new DirectoryInfo(extraction);
        var root = active.Parent;
        if (!Path.IsPathFullyQualified(extraction) || root?.Name != Product || active.Name != expectedActiveId ||
            !ValidId(active.Name) || !Directory.Exists(active.FullName) || fallbackId is not null && !ValidId(fallbackId) ||
            !ProtectedUpdateState.IsProtectedFile(Path.Combine(active.FullName, ProductAssembly), protectContainingDirectory: true))
            throw new IOException("The active apphost cache could not be proven to be a protected NetRatel Client extraction.");

        var rootMount = BundleCacheFileClaim.MountId(root.FullName);
        var removed = 0;
        long bytes = 0;
        var retry = false;
        try
        {
            foreach (var candidate in root.EnumerateDirectories().Where(directory =>
                ValidId(directory.Name) && directory.Name != active.Name && directory.Name != fallbackId).Take(MaximumDirectories + 1))
            {
                if (removed == MaximumDirectories) return false;
                ct.ThrowIfCancellationRequested();
                try
                {
                    retry |= !TryRemove(candidate, rootMount, ref removed, ref bytes, ct);
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Security.SecurityException)
                {
                    retry = true;
                    log($"[UpdateManagement] Extraction cache cleanup deferred for an inaccessible or unsafe directory ({error.GetType().Name}).");
                }
            }
        }
        finally
        {
            log($"[UpdateManagement] Extraction cache cleanup removed {removed} directories and reclaimed {bytes} allocated bytes.");
        }
        return !retry;
    }

    private static bool TryRemove(DirectoryInfo candidate, ulong mount, ref int removed, ref long bytes, CancellationToken ct)
    {
        var directories = new List<DirectoryInfo> { candidate };
        var files = new List<FileInfo>();
        for (var index = 0; index < directories.Count; index++)
        {
            var directory = directories[index];
            CheckOwned(directory, mount);
            foreach (var entry in directory.EnumerateFileSystemInfos())
            {
                ct.ThrowIfCancellationRequested();
                if (files.Count + directories.Count >= MaximumEntries)
                    throw new IOException("The extraction directory exceeds the cleanup budget.");
                CheckOwned(entry, mount);
                if (entry is DirectoryInfo child) directories.Add(child);
                else files.Add((FileInfo)entry);
            }
        }

        var productFile = files.Find(file => file.DirectoryName == candidate.FullName && file.Name == ProductAssembly);
        if (files.Count > 0 && (productFile is null ||
            !ProtectedUpdateState.IsProtectedFile(productFile.FullName, protectContainingDirectory: true)))
            return false;

        // An outstanding image, mapping or open file prevents acquisition. Hold every
        // claim before touching any file so a busy cache remains intact.
        var claims = new List<BundleCacheFileClaim>(files.Count);
        try
        {
            foreach (var file in files.OrderBy(file => file == productFile))
            {
                ct.ThrowIfCancellationRequested();
                var claim = BundleCacheFileClaim.TryAcquire(file.FullName, mount);
                if (claim is null) return false;
                claims.Add(claim);
            }

            if (IsRunning(candidate.Name) || claims.Any(claim => !claim.IsExclusive)) return false;
            foreach (var claim in claims)
                bytes += claim.Remove();
        }
        finally
        {
            foreach (var claim in claims) claim.Dispose();
        }

        for (var index = directories.Count - 1; index >= 0; index--)
            directories[index].Delete();
        removed++;
        return true;
    }

    private static void CheckOwned(FileSystemInfo entry, ulong mount)
    {
        if ((entry.Attributes & FileAttributes.ReparsePoint) != 0 ||
            BundleCacheFileClaim.MountId(entry.FullName) != mount ||
            (entry is DirectoryInfo && !ProtectedUpdateState.IsProtectedDirectory(entry.FullName)))
            throw new IOException("Linked extraction paths and nested mounts are outside the cache cleanup scope.");
    }

    private static bool IsRunning(string bundleId)
    {
        foreach (var process in Process.GetProcessesByName(Product))
        {
            using (process)
            {
                try
                {
                    var image = process.MainModule?.FileName;
                    if (image is not null && ReadBundleId(image) is { } runningId)
                    {
                        if (runningId == bundleId) return true;
                        continue;
                    }
                }
                catch (Exception error) when (error is System.ComponentModel.Win32Exception or IOException or InvalidOperationException or UnauthorizedAccessException)
                {
                    // The image can disappear while inspecting a process that has exited.
                }
                if (!HasExited(process)) return true;
            }
        }
        return false;
    }

    private static bool HasExited(Process process)
    {
        if (process.HasExited) return true;
        if (!OperatingSystem.IsLinux()) return false;

        // Process.HasExited can stay false for an exited process that another
        // parent has yet to reap. A zombie has already released its file references.
        try
        {
            var status = File.ReadAllText($"/proc/{process.Id}/stat");
            var nameEnd = status.LastIndexOf(')');
            return nameEnd >= 0 && status.Length > nameEnd + 2 && status[nameEnd + 2] is 'Z' or 'X';
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return process.HasExited;
        }
    }

    // .NET apphost v6 bundle format (.NET 6–10). The little-endian header
    // offset precedes the SHA-256 of ".net core bundle"; the manifest starts
    // with version, entry count, then a BinaryWriter length-prefixed bundle ID.
    internal static string? ReadBundleId(string executable)
    {
        using var input = File.Open(executable, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        // Self-contained single-file hosts place the marker after several MiB of native code.
        // Carry enough bytes to read the offset and marker even when either crosses a boundary.
        var buffer = new byte[AppHostWindowSize];
        var scanEnd = Math.Min(input.Length, MaximumAppHostScanBytes);
        var carryLimit = sizeof(long) + BundleMarker.Length - 1;
        var carried = 0;
        while (input.Position < scanEnd)
        {
            var read = (int)Math.Min(scanEnd - input.Position, buffer.Length - carried);
            input.ReadExactly(buffer.AsSpan(carried, read));
            var endPosition = input.Position;
            var window = buffer.AsSpan(0, carried + read);
            for (var start = sizeof(long); start <= window.Length - BundleMarker.Length;)
            {
                var found = window[start..].IndexOf(BundleMarker);
                if (found < 0) break;
                var index = start + found;
                var markerPosition = endPosition - window.Length + index;
                var headerPosition = BinaryPrimitives.ReadInt64LittleEndian(window[(index - sizeof(long))..]);
                if (TryReadBundleHeader(input, markerPosition, headerPosition) is { } id) return id;
                start = index + 1;
            }
            input.Position = endPosition;
            carried = Math.Min(window.Length, carryLimit);
            window[^carried..].CopyTo(buffer);
        }
        return null;
    }

    private static string? TryReadBundleHeader(FileStream input, long markerPosition, long headerPosition)
    {
        Span<byte> header = stackalloc byte[25];
        if (headerPosition <= markerPosition || headerPosition > input.Length - header.Length) return null;
        input.Position = headerPosition;
        input.ReadExactly(header);
        if (BinaryPrimitives.ReadInt32LittleEndian(header) != 6 ||
            BinaryPrimitives.ReadInt32LittleEndian(header[4..]) != 0 ||
            BinaryPrimitives.ReadInt32LittleEndian(header[8..]) <= 0 || header[12] != 12)
            return null;
        var id = Encoding.ASCII.GetString(header[13..]);
        return ValidId(id) ? id : null;
    }

    internal static bool PathsEqual(string left, string right) =>
        Path.IsPathFullyQualified(left) && Path.IsPathFullyQualified(right) &&
        string.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(left)),
            Path.TrimEndingDirectorySeparator(Path.GetFullPath(right)), PathComparison);

    private static bool ValidId(string id) => id.Length == 12 &&
        id.All(character => char.IsAsciiLetterOrDigit(character) || character is '-' or '_');
}
