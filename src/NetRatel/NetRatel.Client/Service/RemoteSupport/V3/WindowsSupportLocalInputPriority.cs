using System;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using NetRatel.AgentGateway.Contracts.V1;

namespace NetRatel.Client.Service.RemoteSupport.V3;

[SupportedOSPlatform("windows")]
internal sealed class WindowsSupportLocalInputPriority : IDisposable
{
    private readonly Hook _keyboard, _mouse;
    private readonly nint _keyboardHandle, _mouseHandle;

    private WindowsSupportLocalInputPriority(WindowsSupportControlIndicator control)
    {
        // Always forward local events without recording scan codes, coordinates or text.
        _keyboard = (code, message, info) =>
        {
            if (code == 0 && message is (0x0100 or 0x0104) &&
                (Marshal.ReadInt32(info, 8) & 0x10) == 0) control.Stop(RemoteSupportV3InputOutcome.LocalPriority);
            return CallNextHookEx(0, code, message, info);
        };

        _mouse = (code, message, info) =>
        {
            if (code == 0 && message is (0x0201 or 0x0204 or 0x0207 or 0x020a or 0x020b or 0x020e) &&
                (Marshal.ReadInt32(info, 12) & 1) == 0) control.Stop(RemoteSupportV3InputOutcome.LocalPriority);
            return CallNextHookEx(0, code, message, info);
        };

        var module = GetModuleHandle(null);
        _keyboardHandle = SetWindowsHookEx(13, _keyboard, module, 0); // WH_KEYBOARD_LL
        _mouseHandle = SetWindowsHookEx(14, _mouse, module, 0);       // WH_MOUSE_LL
    }

    public static WindowsSupportLocalInputPriority? Install(WindowsSupportControlIndicator control)
    {
        var priority = new WindowsSupportLocalInputPriority(control);
        if (priority._keyboardHandle != 0 && priority._mouseHandle != 0)
        {
            control.MarkLocalPriorityReady();
            return priority;
        }

        priority.Dispose();
        return null;
    }

    public void Dispose()
    {
        if (_keyboardHandle != 0) _ = UnhookWindowsHookEx(_keyboardHandle);
        if (_mouseHandle != 0) _ = UnhookWindowsHookEx(_mouseHandle);
        GC.KeepAlive(_keyboard);
        GC.KeepAlive(_mouse);
    }

    private delegate nint Hook(int code, nuint message, nint info);

    [DllImport("user32.dll", EntryPoint = "SetWindowsHookExW")]
    private static extern nint SetWindowsHookEx(int type, Hook callback, nint module, uint thread);

    [DllImport("user32.dll")]
    private static extern nint CallNextHookEx(nint hook, int code, nuint message, nint info);

    [DllImport("user32.dll")]
    private static extern bool UnhookWindowsHookEx(nint hook);

    [DllImport("kernel32.dll", EntryPoint = "GetModuleHandleW", CharSet = CharSet.Unicode)]
    private static extern nint GetModuleHandle(string? module);
}
