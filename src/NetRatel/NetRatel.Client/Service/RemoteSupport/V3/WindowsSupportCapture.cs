using System;
using System.ComponentModel;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using NetRatel.Shared.Contracts.RemoteSupport;

namespace NetRatel.Client.Service.RemoteSupport.V3;

internal interface ISupportDesktopCapture
{
    void Capture(Stream jpeg);
    uint Width { get; }
    uint Height { get; }
}

[SupportedOSPlatform("windows")]
internal sealed class WindowsSupportCapture : ISupportDesktopCapture
{
    private readonly PrimaryDisplay _display;
    private readonly ImageCodecInfo _encoder = ImageCodecInfo.GetImageEncoders()
        .Single(encoder => encoder.FormatID == ImageFormat.Jpeg.Guid);

    public WindowsSupportCapture()
    {
        _display = ReadPrimaryDisplay();
        var scale = Math.Min(1, Math.Min(1920d / _display.Width, 1080d / _display.Height));
        Width = (uint)Math.Max(1, (int)(_display.Width * scale));
        Height = (uint)Math.Max(1, (int)(_display.Height * scale));
        if (!RemoteSupportV3Protocol.ValidDimensions(Width, Height))
            throw new IOException("The display size is unsupported.");
    }

    public uint Width { get; }
    public uint Height { get; }

    public void Capture(Stream jpeg)
    {
        if (ReadPrimaryDisplay() != _display) throw new IOException("The approved display changed.");

        using var bitmap = new Bitmap((int)Width, (int)Height, PixelFormat.Format24bppRgb);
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
                        !StretchBlt(target, 0, 0, (int)Width, (int)Height, screen, _display.Left, _display.Top,
                            _display.Width, _display.Height, 0x00CC0020 | 0x40000000))
                        throw new Win32Exception(Marshal.GetLastWin32Error());
                }
                finally { graphics.ReleaseHdc(target); }
            }
            finally { ReleaseDC(IntPtr.Zero, screen); }
        }

        if (ReadPrimaryDisplay() != _display) throw new IOException("The approved display changed.");
        using var parameters = new EncoderParameters(1);
        // The repository already ships the Windows Imaging stack. Start with
        // independent, low-latency JPEG snapshots and measure before tuning.
        parameters.Param[0] = new EncoderParameter(System.Drawing.Imaging.Encoder.Quality, 70L);
        bitmap.Save(jpeg, _encoder, parameters);
    }

    public static void EnterPhysicalPixelCoordinates()
    {
        if (OperatingSystem.IsWindowsVersionAtLeast(10, 0, 15063) && SetProcessDpiAwarenessContext(new IntPtr(-4)))
            return; // PER_MONITOR_AWARE_V2
        _ = SetProcessDPIAware();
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

    private static PrimaryDisplay ReadPrimaryDisplay()
    {
        if (!IsDefaultInputDesktop()) throw new IOException("The input desktop is unavailable.");
        var monitor = MonitorFromPoint(default, 1); // MONITOR_DEFAULTTOPRIMARY
        var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
        if (monitor == IntPtr.Zero || !GetMonitorInfo(monitor, ref info) || (info.Flags & 1) == 0 ||
            string.IsNullOrWhiteSpace(info.Device))
            throw new IOException("The primary display is unavailable.");
        var width = info.Bounds.Right - info.Bounds.Left;
        var height = info.Bounds.Bottom - info.Bounds.Top;
        if (width is <= 0 or > 16384 || height is <= 0 or > 16384)
            throw new IOException("The display size is unsupported.");
        return new(info.Device, info.Bounds.Left, info.Bounds.Top, width, height);
    }

    private sealed record PrimaryDisplay(string Device, int Left, int Top, int Width, int Height);

    [StructLayout(LayoutKind.Sequential)]
    private struct Point { internal int X, Y; }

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

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetProcessDpiAwarenessContext(IntPtr awareness);
    [DllImport("user32.dll")]
    private static extern bool SetProcessDPIAware();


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
    private static extern IntPtr MonitorFromPoint(Point point, uint flags);

    [DllImport("user32.dll", EntryPoint = "GetMonitorInfoW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetMonitorInfo(IntPtr monitor, ref MonitorInfo info);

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
