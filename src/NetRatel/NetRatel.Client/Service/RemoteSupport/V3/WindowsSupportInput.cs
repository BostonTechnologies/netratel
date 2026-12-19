using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Win32.SafeHandles;
using NetRatel.AgentGateway.Contracts.V1;
using NetRatel.Shared.Contracts.RemoteSupport;

namespace NetRatel.Client.Service.RemoteSupport.V3;

[SupportedOSPlatform("windows")]
internal sealed partial class WindowsSupportInput(WindowsSupportCapture capture) : IDisposable
{
    private readonly HashSet<ushort> _keys = [];
    private readonly HashSet<ushort> _buttons = [];
    private readonly uint? _integrity = WindowsSupportForegroundIntegrity.ReadCurrent();
    private long _activeDisplayGeneration;

    public RemoteSupportV3InputOutcome Apply(RemoteSupportV3Input input)
    {
        if (input.Kind == RemoteSupportV3InputKind.Pause)
        {
            _activeDisplayGeneration = 0;
            return TryReleaseHeld() ? RemoteSupportV3InputOutcome.Lifecycle : RemoteSupportV3InputOutcome.HeldReleaseFailed;
        }

        try { return capture.ApplyToCurrentDisplay(input, ApplyToDisplay); }
        catch (WindowsSupportDesktopUnavailableException) { return RemoteSupportV3InputOutcome.DesktopUnavailable; }
        catch (IOException) { return RemoteSupportV3InputOutcome.TargetChanged; }
    }

    private RemoteSupportV3InputOutcome ApplyToDisplay(RemoteSupportV3Input input, WindowsSupportDisplaySnapshot display)
    {
        if (input.Kind == RemoteSupportV3InputKind.Activate)
        {
            _activeDisplayGeneration = display.Generation;
            return RemoteSupportV3InputOutcome.Lifecycle;
        }
        if (_activeDisplayGeneration != display.Generation) return RemoteSupportV3InputOutcome.TargetChanged;

        switch (input.Kind)
        {
            case RemoteSupportV3InputKind.Heartbeat:
                return RemoteSupportV3InputOutcome.Lifecycle;
            case RemoteSupportV3InputKind.KeyDown:
                if (_integrity is { } own && WindowsSupportForegroundIntegrity.ReadForeground() is { } foreground && foreground > own)
                    return RemoteSupportV3InputOutcome.HigherIntegrity;
                if (!TryInject(Key(input.Code, false))) return RemoteSupportV3InputOutcome.NativeRefused;
                _keys.Add(input.Code);
                break;
            case RemoteSupportV3InputKind.KeyUp:
                if (!_keys.Contains(input.Code)) return RemoteSupportV3InputOutcome.NoOp;
                if (!TryInject(Key(input.Code, true))) return RemoteSupportV3InputOutcome.NativeRefused;
                _keys.Remove(input.Code);
                break;
            case RemoteSupportV3InputKind.ButtonDown:
                if (_buttons.Contains(input.Code)) return RemoteSupportV3InputOutcome.NoOp;
                if (!TryInject(Pointer(input, display, down: true))) return RemoteSupportV3InputOutcome.NativeRefused;
                _buttons.Add(input.Code);
                break;
            case RemoteSupportV3InputKind.ButtonUp:
                if (!_buttons.Contains(input.Code)) return RemoteSupportV3InputOutcome.NoOp;
                if (!TryInject(Pointer(input, display, down: false))) return RemoteSupportV3InputOutcome.NativeRefused;
                _buttons.Remove(input.Code);
                break;
            default:
                if (!TryInject(Pointer(input, display))) return RemoteSupportV3InputOutcome.NativeRefused;
                break;
        }
        return RemoteSupportV3InputOutcome.Injected;
    }

    public bool TryReleaseHeld()
    {
        if ((_keys.Count != 0 || _buttons.Count != 0) && WindowsSupportCapture.IsDefaultInputDesktop())
        {
            _keys.RemoveWhere(code => TryInject(Key(code, true)));
            _buttons.RemoveWhere(button => TryInject(ButtonRelease(button)));
        }
        return _keys.Count == 0 && _buttons.Count == 0;
    }

    public void Dispose() => _ = TryReleaseHeld();

    private static bool TryInject(NativeInput input) =>
        SendInput(1, ref input, Marshal.SizeOf<NativeInput>()) == 1;

    private static NativeInput Key(ushort code, bool up) => new()
    {
        Type = 1, // INPUT_KEYBOARD
        Value = new()
        {
            Keyboard = new()
            {
                Scan = (ushort)(code & 0xff),
                Flags = 0x0008u | ((code & 0x100) != 0 ? 0x0001u : 0) | (up ? 0x0002u : 0)
            }
        }
    };

    private static NativeInput Pointer(RemoteSupportV3Input input, WindowsSupportDisplaySnapshot display, bool? down = null)
    {
        var (flags, data) = input.Kind switch
        {
            RemoteSupportV3InputKind.Wheel => (0x0800u, unchecked((uint)input.Delta)),
            RemoteSupportV3InputKind.HorizontalWheel => (0x1000u, unchecked((uint)input.Delta)),
            _ when down.HasValue => Button(input.Code, down.Value),
            _ => (0u, 0u)
        };
        if (display.Topology is null) return Mouse(input.X, input.Y, 0x8001u | flags, data);
        var (x, y) = display.Display.Bounds.MapPointer(input.X, input.Y, display.Desktop);
        return Mouse(x, y, 0xC001u | flags, data); // MOVE | ABSOLUTE | VIRTUALDESK
    }

    private static NativeInput ButtonRelease(ushort button)
    {
        var (flags, data) = Button(button, false);
        return Mouse(0, 0, flags, data);
    }

    private static (uint Flags, uint Data) Button(ushort button, bool down) => button switch
    {
        0 => (down ? 0x0002u : 0x0004u, 0u),
        1 => (down ? 0x0020u : 0x0040u, 0u),
        2 => (down ? 0x0008u : 0x0010u, 0u),
        3 or 4 => (down ? 0x0080u : 0x0100u, (uint)(button - 2)),
        _ => throw new IOException("Unknown remote mouse button.")
    };

    private static NativeInput Mouse(int x, int y, uint flags, uint data) => new()
    {
        Type = 0,
        Value = new() { Mouse = new() { X = x, Y = y, Flags = flags, Data = data } }
    };

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeInput
    {
        internal uint Type;
        internal InputUnion Value;
    }

    [StructLayout(LayoutKind.Explicit)]
    private struct InputUnion
    {
        [FieldOffset(0)] internal MouseInput Mouse;
        [FieldOffset(0)] internal KeyboardInput Keyboard;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MouseInput
    {
        internal int X, Y;
        internal uint Data, Flags, Time;
        internal nuint ExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct KeyboardInput
    {
        internal ushort VirtualKey, Scan;
        internal uint Flags, Time;
        internal nuint ExtraInfo;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint SendInput(uint count, ref NativeInput input, int size);
}

[SupportedOSPlatform("windows")]
internal static class WindowsSupportForegroundIntegrity
{
    public static uint? ReadCurrent() => ReadIntegrity(GetCurrentProcess());

    public static uint? ReadForeground()
    {
        var window = GetForegroundWindow();
        if (window == 0 || GetWindowThreadProcessId(window, out var processId) == 0) return null;
        using var process = OpenProcess(0x1000, false, processId); // PROCESS_QUERY_LIMITED_INFORMATION
        if (process.IsInvalid) return null;
        var integrity = ReadIntegrity(process.DangerousGetHandle());
        // Focus and window ownership can change during the token query.
        return GetForegroundWindow() == window &&
               GetWindowThreadProcessId(window, out var currentId) != 0 && currentId == processId ? integrity : null;
    }

    private static uint? ReadIntegrity(nint process)
    {
        if (!OpenProcessToken(process, 0x0008, out var token)) return null; // TOKEN_QUERY
        using (token)
        {
            const int size = 96; // TOKEN_MANDATORY_LABEL and a maximum-length SID
            var buffer = Marshal.AllocHGlobal(size);
            try
            {
                if (!GetTokenInformation(token, 25, buffer, size, out _)) return null; // TokenIntegrityLevel
                var sid = Marshal.ReadIntPtr(buffer);
                var count = Marshal.ReadByte(GetSidSubAuthorityCount(sid));
                return count == 0 ? null : unchecked((uint)Marshal.ReadInt32(GetSidSubAuthority(sid, (uint)count - 1)));
            }
            finally { Marshal.FreeHGlobal(buffer); }
        }
    }

    [DllImport("kernel32.dll")]
    private static extern nint GetCurrentProcess();

    [DllImport("kernel32.dll")]
    private static extern SafeProcessHandle OpenProcess(uint access, [MarshalAs(UnmanagedType.Bool)] bool inherit, uint processId);

    [DllImport("user32.dll")]
    private static extern nint GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(nint window, out uint processId);

    [DllImport("advapi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool OpenProcessToken(nint process, uint access, out SafeAccessTokenHandle token);

    [DllImport("advapi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetTokenInformation(SafeAccessTokenHandle token, int information, nint buffer, int size, out int needed);

    [DllImport("advapi32.dll")]
    private static extern nint GetSidSubAuthorityCount(nint sid);

    [DllImport("advapi32.dll")]
    private static extern nint GetSidSubAuthority(nint sid, uint index);
}
