using System;
using System.IO;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace NetRatel.Client.Service.Updates;

internal sealed class BundleCacheFileClaim(string path, SafeFileHandle handle, long allocatedBytes) : IDisposable
{
    private const int SetLease = 1024;
    private const int GetLease = 1025;
    private const int WriteLease = 1;
    private const uint StatMask = 0x1000 | 0x400 | 0x10 | 0x4 | 0x1;
    private const int NoFollow = 0x100;
    private const int FileStandardInfo = 1;
    private const int FileDispositionInfo = 4;

    internal static ulong MountId(string path)
    {
        if (!OperatingSystem.IsLinux()) return 0;
        if (Stat(-100, path, NoFollow, StatMask, out var info) != 0 || (info.Mask & StatMask) != StatMask)
            throw new IOException("The apphost cache filesystem could not be identified.");
        return info.Mount;
    }

    internal static BundleCacheFileClaim? TryAcquire(string path, ulong mount) =>
        OperatingSystem.IsLinux() ? TryAcquireLinux(path, mount) : TryAcquireWindows(path);

    private static BundleCacheFileClaim? TryAcquireLinux(string path, ulong mount)
    {
        const int noFollowNonBlocking = 0x20000 | 0x800 | 0x80000;
        var file = Open(path, noFollowNonBlocking);
        if (file < 0) return null;
        var handle = new SafeFileHandle(file, ownsHandle: true);
        // SIGURG is ignored by default. An open attempting to break the lease
        // must not deliver the process-terminating default SIGIO.
        const int setSignal = 10;
        const int urgentSignal = 23;
        const int emptyPath = 0x1000;
        if (Stat(file, string.Empty, emptyPath, StatMask, out var info) == 0 && (info.Mask & StatMask) == StatMask &&
            (info.Mode & 0xf000) == 0x8000 && info.Mount == mount && info.Links == 1 &&
            Fcntl(handle, setSignal, urgentSignal) == 0 && Fcntl(handle, SetLease, WriteLease) == 0)
            return new(path, handle, checked((long)info.Blocks * 512));
        handle.Dispose();
        return null;
    }

    private static BundleCacheFileClaim? TryAcquireWindows(string path)
    {
        const uint deleteAndReadAttributes = 0x10000 | 0x80;
        const uint openExisting = 3;
        const uint openReparsePoint = 0x00200000;
        var handle = CreateFile(path, deleteAndReadAttributes, 0, IntPtr.Zero, openExisting, openReparsePoint, IntPtr.Zero);
        if (!handle.IsInvalid && GetFileInformation(handle, FileStandardInfo, out var info, 24) &&
            info.Links == 1 && !info.DeletePending && !info.Directory)
            return new(path, handle, info.AllocationSize);
        handle.Dispose();
        return null;
    }

    internal bool IsExclusive => !OperatingSystem.IsLinux() || Fcntl(handle, GetLease, 0) == WriteLease;

    internal long Remove()
    {
        if (!IsExclusive) throw new IOException("An apphost cache file is now in use.");
        if (OperatingSystem.IsWindows())
        {
            if (!SetFileInformation(handle, FileDispositionInfo, ref DeleteFileFlag, 1))
                throw new IOException("An apphost cache file could not be marked for deletion.");
        }
        else
        {
            File.Delete(path);
        }
        return allocatedBytes;
    }

    private byte DeleteFileFlag = 1;
    public void Dispose() => handle.Dispose();

    [StructLayout(LayoutKind.Explicit, Size = 256)]
    private struct Statx
    {
        [FieldOffset(0)] public uint Mask;
        [FieldOffset(16)] public uint Links;
        [FieldOffset(28)] public ushort Mode;
        [FieldOffset(48)] public ulong Blocks;
        [FieldOffset(144)] public ulong Mount;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WindowsFileInformation
    {
        public long AllocationSize;
        public long EndOfFile;
        public uint Links;
        [MarshalAs(UnmanagedType.U1)] public bool DeletePending;
        [MarshalAs(UnmanagedType.U1)] public bool Directory;
    }

    [DllImport("libc", EntryPoint = "open")]
    private static extern int Open(string path, int flags);

    [DllImport("libc", EntryPoint = "statx")]
    private static extern int Stat(int directory, string path, int flags, uint mask, out Statx stat);

    [DllImport("libc", EntryPoint = "fcntl")]
    private static extern int Fcntl(SafeFileHandle handle, int command, int argument);

    [DllImport("kernel32.dll", EntryPoint = "CreateFileW", CharSet = CharSet.Unicode)]
    private static extern SafeFileHandle CreateFile(string path, uint access, uint share, IntPtr security,
        uint creation, uint flags, IntPtr template);

    [DllImport("kernel32.dll", EntryPoint = "GetFileInformationByHandleEx")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformation(SafeFileHandle handle, int infoClass, out WindowsFileInformation info, uint size);

    [DllImport("kernel32.dll", EntryPoint = "SetFileInformationByHandle")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetFileInformation(SafeFileHandle handle, int infoClass, ref byte info, uint size);
}
