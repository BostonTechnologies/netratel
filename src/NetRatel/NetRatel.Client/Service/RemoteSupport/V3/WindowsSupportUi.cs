using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace NetRatel.Client.Service.RemoteSupport.V3;

[SupportedOSPlatform("windows")]
internal static class WindowsSupportUi
{
    private const int PrimaryAction = 100;
    private const int CancelAction = 2;
    private const int Countdown = 101;
    private const uint Timer = 1;
    private const uint CloseMessage = 0x0010;
    private const uint CancelMessage = 0x8001; // WM_APP + 1
    private const uint Static = 0x0082;
    private const uint Button = 0x0080;
    private const uint StaticText = 0x0080; // SS_NOPREFIX
    private const uint TabStop = 0x00010000;

    public static Task<LocalViewReply> AskAsync(LocalViewRequest request, long started, CancellationToken ct) =>
        Task.Run(() =>
        {
            DialogItem[] controls =
            [
                new(7, 7, 274, 13, 0, Static, StaticText, "Allow remote support?"),
                new(7, 24, 274, 13, 0, Static, StaticText, "A support technician would like to view your screen."),
                new(7, 44, 67, 12, 0, Static, StaticText, "Requested by"),
                new(77, 44, 204, 24, 0, Static, StaticText, request.Operator),
                new(7, 70, 67, 12, 0, Static, StaticText, "Organisation"),
                new(77, 70, 204, 24, 0, Static, StaticText, request.Organization),
                new(7, 96, 67, 12, 0, Static, StaticText, "Access"),
                new(77, 96, 204, 12, 0, Static, StaticText, "View only"),
                new(7, 112, 274, 12, 0, Static, StaticText, "Reason for connection"),
                new(7, 126, 274, 51, 0, Static, StaticText, request.Reason),
                new(7, 180, 274, 13, Countdown, Static, StaticText, ""),
                new(7, 197, 274, 13, 0, Static, StaticText, "You can stop sharing your screen at any time."),
                new(116, 215, 78, 17, CancelAction, Button, TabStop | 1, "&Deny"),
                new(200, 215, 81, 17, PrimaryAction, Button, TabStop, "Allow &viewing")
            ];
            var action = RunDialog(288, 240, controls, "Request expires in", started, request.ConsentTimeoutSeconds, null, ct);
            return action switch
            {
                PrimaryAction => LocalViewReply.Allowed,
                CancelAction => LocalViewReply.Denied,
                _ => LocalViewReply.TargetUnavailable
            };
        }, ct);

    public static Task<bool> ShowSharingAsync(LocalViewRequest request, long started, TaskCompletionSource shown, CancellationToken ct) =>
        Task.Run(() =>
        {
            if (ct.IsCancellationRequested) return false;
            DialogItem[] controls =
            [
                new(7, 7, 218, 14, 0, Static, StaticText, "Sharing your screen · View only"),
                new(7, 23, 218, 26, 0, Static, StaticText, request.Operator),
                new(7, 51, 218, 14, Countdown, Static, StaticText, ""),
                new(141, 69, 84, 17, PrimaryAction, Button, TabStop | 1, "&Stop sharing")
            ];
            var result = RunDialog(232, 93, controls, "Sharing ends in", started, request.LifetimeSeconds, shown, ct);
            return result is PrimaryAction or CancelAction;
        });

    private static int RunDialog(short width, short height, IReadOnlyList<DialogItem> controls,
        string countdownLabel, long started, int seconds, TaskCompletionSource? shown, CancellationToken ct)
    {
        var outcome = 0;
        nint Callback(nint window, uint message, nuint wParam, nint lParam)
        {
            switch (message)
            {
                case 0x0110: // WM_INITDIALOG
                    if (SetTimer(window, Timer, 500, 0) != 0 && Refresh(window)) return 1;
                    _ = PostMessage(window, CancelMessage, 0, 0);
                    return 1;
                case 0x0113 when wParam == Timer: // WM_TIMER
                    if (!Refresh(window)) _ = DestroyWindow(window);
                    return 1;
                case 0x0111 when (int)(wParam & 0xffff) is PrimaryAction or CancelAction: // WM_COMMAND
                    if (Refresh(window)) outcome = (int)(wParam & 0xffff);
                    _ = DestroyWindow(window);
                    return 1;
                case CloseMessage:
                    outcome = CancelAction;
                    _ = DestroyWindow(window);
                    return 1;
                case CancelMessage:
                    _ = DestroyWindow(window);
                    return 1;
                case 0x0002: // WM_DESTROY
                    _ = KillTimer(window, Timer);
                    PostQuitMessage(0);
                    return 1;
                default:
                    return 0;
            }
        }

        bool Refresh(nint window)
        {
            var remaining = (int)Math.Ceiling(seconds - Stopwatch.GetElapsedTime(started).TotalSeconds);
            if (ct.IsCancellationRequested || remaining <= 0 || !WindowsSupportCapture.IsDefaultInputDesktop()) return false;
            _ = SetDlgItemText(window, Countdown, $"{countdownLabel} {remaining / 60:00}:{remaining % 60:00}");
            return true;
        }

        DialogCallback callback = Callback;
        var window = CreateDialogIndirectParam(GetModuleHandle(null), BuildTemplate(width, height, controls, shown is null),
            0, callback, 0);
        if (window == 0) throw new Win32Exception(Marshal.GetLastWin32Error());

        try
        {
            using var onCancel = ct.Register(() => _ = PostMessage(window, CancelMessage, 0, 0));
            _ = ShowWindow(window, shown is null ? 5 : 4); // SW_SHOW / SW_SHOWNOACTIVATE
            if (shown is null) _ = SetForegroundWindow(window);
            else if (IsWindowVisible(window)) shown.TrySetResult();
            int status;
            while ((status = GetMessage(out var message, 0, 0, 0)) > 0)
            {
                if (IsDialogMessage(window, ref message)) continue;
                _ = TranslateMessage(ref message);
                _ = DispatchMessage(ref message);
            }
            if (status < 0) throw new Win32Exception(Marshal.GetLastWin32Error());
            return outcome;
        }
        finally
        {
            if (IsWindow(window)) _ = DestroyWindow(window);
            GC.KeepAlive(callback);
        }
    }

    private static byte[] BuildTemplate(short width, short height, IReadOnlyList<DialogItem> controls, bool centered)
    {
        using var stream = new MemoryStream();
        using var template = new BinaryWriter(stream, Encoding.Unicode);
        const uint dialogStyle = 0x80c800c0; // WS_POPUP | WS_CAPTION | WS_SYSMENU | DS_MODALFRAME | DS_SETFONT
        template.Write(dialogStyle | (centered ? 0x0800u : 0u)); // DS_CENTER
        template.Write(0x00000008u); // WS_EX_TOPMOST
        template.Write((ushort)controls.Count);
        template.Write((short)(centered ? 0 : 8));
        template.Write((short)(centered ? 0 : 8));
        template.Write(width);
        template.Write(height);
        template.Write((ushort)0); // No menu or custom window class.
        template.Write((ushort)0);
        WriteText("NetRatel Remote Support");
        template.Write((ushort)9);
        WriteText("Segoe UI");

        foreach (var control in controls)
        {
            while (stream.Position % sizeof(uint) != 0) template.Write((byte)0);
            template.Write(0x50000000u | control.Style); // WS_CHILD | WS_VISIBLE
            template.Write(0u);
            template.Write(control.X);
            template.Write(control.Y);
            template.Write(control.Width);
            template.Write(control.Height);
            template.Write(control.Id == 0 ? ushort.MaxValue : control.Id);
            template.Write(ushort.MaxValue); // Predefined window class ordinal.
            template.Write((ushort)control.Class);
            WriteText(control.Text);
            template.Write((ushort)0); // No creation data.
        }
        return stream.ToArray();

        void WriteText(string value)
        {
            template.Write(Encoding.Unicode.GetBytes(value));
            template.Write((ushort)0);
        }
    }

    private readonly record struct DialogItem(short X, short Y, short Width, short Height, ushort Id, uint Class, uint Style, string Text);
    private delegate nint DialogCallback(nint window, uint message, nuint wParam, nint lParam);

    [StructLayout(LayoutKind.Sequential)]
    private struct WindowMessage
    {
        internal nint Window;
        internal uint Message;
        internal nuint WParam;
        internal nint LParam;
        internal uint Time;
        internal int X, Y;
        internal uint Private;
    }

    [DllImport("kernel32.dll", EntryPoint = "GetModuleHandleW", CharSet = CharSet.Unicode)]
    private static extern nint GetModuleHandle(string? module);

    [DllImport("user32.dll", EntryPoint = "CreateDialogIndirectParamW", SetLastError = true)]
    private static extern nint CreateDialogIndirectParam(nint instance, byte[] template, nint owner, DialogCallback callback, nint argument);

    [DllImport("user32.dll", EntryPoint = "GetMessageW", SetLastError = true)]
    private static extern int GetMessage(out WindowMessage message, nint window, uint minimum, uint maximum);

    [DllImport("user32.dll", EntryPoint = "IsDialogMessageW")]
    private static extern bool IsDialogMessage(nint window, ref WindowMessage message);

    [DllImport("user32.dll")]
    private static extern bool TranslateMessage(ref WindowMessage message);

    [DllImport("user32.dll", EntryPoint = "DispatchMessageW")]
    private static extern nint DispatchMessage(ref WindowMessage message);

    [DllImport("user32.dll", EntryPoint = "PostMessageW")]
    private static extern bool PostMessage(nint window, uint message, nuint wParam, nint lParam);

    [DllImport("user32.dll")]
    private static extern void PostQuitMessage(int code);

    [DllImport("user32.dll")]
    private static extern bool ShowWindow(nint window, int command);

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(nint window);

    [DllImport("user32.dll")]
    private static extern bool IsWindow(nint window);

    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(nint window);

    [DllImport("user32.dll")]
    private static extern bool DestroyWindow(nint window);

    [DllImport("user32.dll")]
    private static extern nuint SetTimer(nint window, nuint id, uint interval, nint callback);

    [DllImport("user32.dll")]
    private static extern bool KillTimer(nint window, nuint id);

    [DllImport("user32.dll", EntryPoint = "SetDlgItemTextW", CharSet = CharSet.Unicode)]
    private static extern bool SetDlgItemText(nint window, int control, string text);
}
