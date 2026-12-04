using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using NetRatel.Shared.Contracts.RemoteSupport;

namespace NetRatel.Client.Service.RemoteSupport.V3;

[SupportedOSPlatform("windows")]
internal sealed class WindowsSupportInput(WindowsSupportCapture capture) : IDisposable
{
    private readonly HashSet<ushort> _keys = [];
    private readonly HashSet<ushort> _buttons = [];

    public void Apply(RemoteSupportV3Input input)
    {
        if (input.Kind == RemoteSupportV3InputKind.Pause)
        {
            if (!TryReleaseHeld()) throw new IOException("Windows did not release held remote input.");
            return;
        }

        // The helper runs under the approved interactive logon. Refuse
        // desktop changes and hotplug rather than retargeting this grant.
        capture.EnsureCurrent();
        switch (input.Kind)
        {
            case RemoteSupportV3InputKind.Heartbeat:
            case RemoteSupportV3InputKind.Activate:
                return;
            case RemoteSupportV3InputKind.KeyDown:
                Inject(Key(input.Code, false));
                _keys.Add(input.Code);
                break;
            case RemoteSupportV3InputKind.KeyUp:
                if (_keys.Contains(input.Code))
                {
                    Inject(Key(input.Code, true));
                    _keys.Remove(input.Code);
                }
                break;
            case RemoteSupportV3InputKind.ButtonDown:
                if (!_buttons.Contains(input.Code))
                {
                    Inject(Pointer(input, down: true));
                    _buttons.Add(input.Code);
                }
                break;
            case RemoteSupportV3InputKind.ButtonUp:
                if (_buttons.Contains(input.Code))
                {
                    Inject(Pointer(input, down: false));
                    _buttons.Remove(input.Code);
                }
                break;
            default:
                Inject(Pointer(input));
                break;
        }
    }

    private bool TryReleaseHeld()
    {
        if ((_keys.Count != 0 || _buttons.Count != 0) && WindowsSupportCapture.IsDefaultInputDesktop())
        {
            _keys.RemoveWhere(code => TryInject(Key(code, true)));
            _buttons.RemoveWhere(button => TryInject(ButtonRelease(button)));
        }
        return _keys.Count == 0 && _buttons.Count == 0;
    }

    public void Dispose() => _ = TryReleaseHeld();

    private static void Inject(NativeInput input)
    {
        if (TryInject(input)) return;
        var error = Marshal.GetLastWin32Error();
        if (error != 0) throw new Win32Exception(error);
        throw new IOException("Windows rejected injected input. Check the controlled application integrity level.");
    }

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

    private static NativeInput Pointer(RemoteSupportV3Input input, bool? down = null)
    {
        var (flags, data) = input.Kind switch
        {
            RemoteSupportV3InputKind.Wheel => (0x0800u, unchecked((uint)input.Delta)),
            RemoteSupportV3InputKind.HorizontalWheel => (0x1000u, unchecked((uint)input.Delta)),
            _ when down.HasValue => Button(input.Code, down.Value),
            _ => (0u, 0u)
        };
        // Without VIRTUALDESK, ABSOLUTE addresses the primary monitor, exactly
        // the single display this provider captures and the operator can see.
        return Mouse(input.X, input.Y, 0x8001u | flags, data);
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
