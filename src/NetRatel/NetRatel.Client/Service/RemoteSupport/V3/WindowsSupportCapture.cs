using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using NetRatel.AgentGateway.Contracts.V1;
using NetRatel.Shared.Contracts.RemoteSupport;

namespace NetRatel.Client.Service.RemoteSupport.V3;

[SupportedOSPlatform("windows")]
internal sealed class WindowsSupportCapture(bool allowMultiple)
{
    private readonly object _gate = new();
    private readonly WindowsSupportDisplayState _displays = new(ReadDisplays(), allowMultiple);
    private readonly ImageCodecInfo _encoder = ImageCodecInfo.GetImageEncoders()
        .Single(encoder => encoder.FormatID == ImageFormat.Jpeg.Guid);

    public int ApprovedDisplayCount => _displays.ApprovedCount;

    internal RemoteSupportV3InputOutcome ApplyToCurrentDisplay(RemoteSupportV3Input input,
        Func<RemoteSupportV3Input, WindowsSupportDisplaySnapshot, RemoteSupportV3InputOutcome> apply)
    {
        lock (_gate) return apply(input, _displays.RequireCurrent(ReadDisplays(), input.DisplayGeneration));
    }

    public (uint Width, uint Height, WindowsSupportDisplaySnapshot Display) Capture(Stream jpeg,
        RemoteSupportV3Quality quality, RemoteSupportV3DisplaySelection? selection)
    {
        try { return CaptureOnce(jpeg, quality, selection); }
        catch (WindowsSupportDisplayChangedException) when (selection is not null)
        {
            // The saved image is discarded. Reconcile hotplug once against the original consent scope.
            return CaptureOnce(jpeg, quality, new());
        }
    }

    private (uint Width, uint Height, WindowsSupportDisplaySnapshot Display) CaptureOnce(Stream jpeg,
        RemoteSupportV3Quality quality, RemoteSupportV3DisplaySelection? selection)
    {
        WindowsSupportDisplaySnapshot snapshot;
        lock (_gate) snapshot = _displays.Update(ReadDisplays(), selection);
        var display = snapshot.Display.Bounds;
        var settings = RemoteSupportV3QualitySettings.For(quality);
        var scale = Math.Min(1, Math.Min((double)settings.Width / display.Width, (double)settings.Height / display.Height));
        var width = Math.Max(1, (int)(display.Width * scale));
        var height = Math.Max(1, (int)(display.Height * scale));
        using var bitmap = new Bitmap(width, height, PixelFormat.Format24bppRgb);
        using (var graphics = Graphics.FromImage(bitmap))
        {
            var screen = GetDC(IntPtr.Zero);
            if (screen == IntPtr.Zero) throw new Win32Exception(Marshal.GetLastWin32Error());
            try
            {
                var target = graphics.GetHdc();
                try
                {
                    if (SetStretchBltMode(target, 4) == 0 ||
                        !StretchBlt(target, 0, 0, width, height, screen, display.Left, display.Top,
                            display.Width, display.Height, 0x00CC0020 | 0x40000000))
                        throw new Win32Exception(Marshal.GetLastWin32Error());
                }
                finally { graphics.ReleaseHdc(target); }
            }
            finally { ReleaseDC(IntPtr.Zero, screen); }
        }

        lock (_gate) _displays.RequireCurrent(ReadDisplays(), snapshot.Generation);
        using var parameters = new EncoderParameters(1);
        parameters.Param[0] = new EncoderParameter(System.Drawing.Imaging.Encoder.Quality, settings.JpegQuality);
        bitmap.Save(jpeg, _encoder, parameters);
        return ((uint)width, (uint)height, snapshot);
    }

    public static void EnterPhysicalPixelCoordinates()
    {
        if (OperatingSystem.IsWindowsVersionAtLeast(10, 0, 15063) && SetProcessDpiAwarenessContext(new IntPtr(-4)))
            return; // PER_MONITOR_AWARE_V2
        if (SetProcessDpiAwareness(2) == 0 || GetProcessDpiAwareness(0, out var awareness) == 0 && awareness == 2)
            return; // PROCESS_PER_MONITOR_DPI_AWARE
        throw new IOException("Per-monitor physical pixel coordinates are unavailable.");
    }

    public static bool IsDefaultInputDesktop()
    {
        if (!Environment.UserInteractive || !IsDefaultDesktop(GetThreadDesktop(GetCurrentThreadId()))) return false;
        var desktop = OpenInputDesktop(0, false, 0x0001); // DESKTOP_READOBJECTS
        if (desktop == IntPtr.Zero) return false;
        try { return IsDefaultDesktop(desktop); }
        finally { CloseDesktop(desktop); }
    }

    private static bool IsDefaultDesktop(IntPtr handle)
    {
        var name = new StringBuilder(64);
        return handle != IntPtr.Zero && GetUserObjectInformation(handle, 2, name, name.Capacity * 2, out _) &&
            string.Equals(name.ToString(), "Default", StringComparison.OrdinalIgnoreCase);
    }

    private static WindowsSupportDisplay[] ReadDisplays()
    {
        if (!IsDefaultInputDesktop()) throw new WindowsSupportDesktopUnavailableException();
        var displays = new List<WindowsSupportDisplay>();
        if (!EnumDisplayMonitors(0, 0, (monitor, _, _, _) =>
            {
                if (displays.Count >= 64 || ReadDisplay(monitor) is not { } display) return false;
                displays.Add(display);
                return true;
            }, 0) || displays.Count(display => display.Primary) != 1)
            throw new IOException("The physical monitor topology is unavailable.");
        return displays.OrderBy(display => display.Device, StringComparer.OrdinalIgnoreCase).ToArray();
    }

    private static WindowsSupportDisplay? ReadDisplay(nint monitor)
    {
        var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
        if (!GetMonitorInfo(monitor, ref info) || string.IsNullOrWhiteSpace(info.Device)) return null;
        var width = info.Bounds.Right - info.Bounds.Left;
        var height = info.Bounds.Bottom - info.Bounds.Top;
        if (width is <= 0 or > RemoteSupportV3Protocol.MaximumPhysicalDisplayDimension ||
            height is <= 0 or > RemoteSupportV3Protocol.MaximumPhysicalDisplayDimension) return null;
        var device = new DisplayDevice { Size = Marshal.SizeOf<DisplayDevice>() };
        var identity = EnumDisplayDevices(info.Device, 0, ref device, 1) && !string.IsNullOrWhiteSpace(device.Id)
            ? device.Id : null; // EDD_GET_DEVICE_INTERFACE_NAME avoids connector ordinals.
        var mode = new DisplayMode { Size = 220 };
        uint? rotation = EnumDisplaySettings(info.Device, -1, ref mode) && (mode.Fields & 0x80) != 0
            ? mode.Orientation : null;
        _ = GetDpiForMonitor(monitor, 0, out var dpiX, out var dpiY);
        return new(info.Device, identity, new(info.Bounds.Left, info.Bounds.Top, width, height),
            (info.Flags & 1) != 0, rotation, dpiX, dpiY);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Rectangle { internal int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct MonitorInfo
    {
        internal int Size;
        internal Rectangle Bounds, Work;
        internal int Flags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        internal string Device;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DisplayDevice
    {
        internal int Size;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] internal string Name;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] internal string Description;
        internal int Flags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] internal string Id;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] internal string Key;
    }

    // DEVMODEW's display union. Only dmSize, dmFields and dmDisplayOrientation are consumed.
    [StructLayout(LayoutKind.Explicit, Size = 220)]
    private struct DisplayMode
    {
        [FieldOffset(68)] internal ushort Size;
        [FieldOffset(72)] internal uint Fields;
        [FieldOffset(84)] internal uint Orientation;
    }

    [return: MarshalAs(UnmanagedType.Bool)]
    private delegate bool MonitorCallback(nint monitor, nint dc, nint bounds, nint data);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetProcessDpiAwarenessContext(IntPtr awareness);
    [DllImport("shcore.dll")]
    private static extern int SetProcessDpiAwareness(int awareness);

    [DllImport("shcore.dll")]
    private static extern int GetProcessDpiAwareness(nint process, out int awareness);

    [DllImport("shcore.dll")]
    private static extern int GetDpiForMonitor(nint monitor, int kind, out uint dpiX, out uint dpiY);
    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr OpenInputDesktop(uint flags, [MarshalAs(UnmanagedType.Bool)] bool inherit, uint access);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseDesktop(IntPtr handle);

    [DllImport("user32.dll")]
    private static extern IntPtr GetThreadDesktop(uint threadId);

    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();

    [DllImport("user32.dll", EntryPoint = "GetUserObjectInformationW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetUserObjectInformation(IntPtr handle, int index, StringBuilder information, int size, out int requiredSize);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EnumDisplayMonitors(nint dc, nint bounds, MonitorCallback callback, nint data);

    [DllImport("user32.dll", EntryPoint = "GetMonitorInfoW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetMonitorInfo(IntPtr monitor, ref MonitorInfo info);

    [DllImport("user32.dll", EntryPoint = "EnumDisplayDevicesW", CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EnumDisplayDevices(string device, uint index, ref DisplayDevice info, uint flags);

    [DllImport("user32.dll", EntryPoint = "EnumDisplaySettingsW", CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EnumDisplaySettings(string device, int mode, ref DisplayMode info);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr GetDC(IntPtr window);

    [DllImport("user32.dll")]
    private static extern int ReleaseDC(IntPtr window, IntPtr dc);

    [DllImport("gdi32.dll")]
    private static extern int SetStretchBltMode(IntPtr dc, int mode);

    [DllImport("gdi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool StretchBlt(IntPtr destination, int x, int y, int width, int height,
        IntPtr source, int sourceX, int sourceY, int sourceWidth, int sourceHeight, uint operation);
}
