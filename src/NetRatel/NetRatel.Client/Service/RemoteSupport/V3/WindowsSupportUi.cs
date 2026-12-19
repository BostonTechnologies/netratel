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
using NetRatel.AgentGateway.Contracts.V1;

namespace NetRatel.Client.Service.RemoteSupport.V3;

[SupportedOSPlatform("windows")]
internal static partial class WindowsSupportUi
{
    private const int PrimaryAction = 100;
    private const int CancelAction = 2;
    private const int Countdown = 101;
    private const int AccessMode = 102;
    private const int ReleaseControl = 103;
    private const int DesktopUnavailableAction = -1;
    private const uint Timer = 1;
    private const uint CloseMessage = 0x0010;
    private const uint CancelMessage = 0x8001; // WM_APP + 1
    private const uint Static = 0x0082;
    private const uint Button = 0x0080;
    private const uint StaticText = 0x0080; // SS_NOPREFIX
    private const uint EndEllipsis = 0x4000; // SS_ENDELLIPSIS
    private const uint TabStop = 0x00010000;

    public static Task<LocalViewReply> AskAsync(LocalViewRequest request, long started, CancellationToken ct, bool control = false,
        int displays = 1, bool paste = false) =>
        Task.Run(() =>
        {
            DialogItem[] controls =
            [
                new(9, 9, 270, 14, 0, Static, StaticText | EndEllipsis, request.Organization),
                new(9, 25, 270, 12, 0, Static, StaticText, "NetRatel Remote Support"),
                new(9, 44, 270, 14, 0, Static, StaticText, control ? "Allow remote control?" : "Allow remote support?"),
                new(9, 61, 270, 13, 0, Static, StaticText, control
                    ? "Allow this technician to use your keyboard and mouse." : ViewConsentText(displays)),
                new(9, 80, 103, 36, 0, Static, StaticText, "Requested by"),
                new(112, 80, 167, 36, 0, Static, StaticText, request.Operator),
                new(9, 119, 103, 36, 0, Static, StaticText, "Support organisation"),
                new(112, 119, 167, 36, 0, Static, StaticText, request.Organization),
                new(9, 158, 103, 12, 0, Static, StaticText, "Access"),
                new(112, 158, 167, 12, 0, Static, StaticText, paste ? "Control and replace clipboard text" : control ? "Remote control" : "View only"),
                new(9, 177, 270, 12, 0, Static, StaticText, "Reason for connection"),
                new(9, 191, 270, 51, 0, Static, StaticText, request.Reason),
                new(9, 245, 270, 13, Countdown, Static, StaticText, ""),
                new(9, 263, 132, 19, CancelAction, Button, TabStop | 1, "&Deny"),
                new(148, 263, 131, 19, PrimaryAction, Button, TabStop, paste ? "Allow control + &paste" : control ? "Allow &control" : "Allow &viewing"),
                new(9, 289, 270, 13, 0, Static, StaticText, control
                    ? "You can stop control from the sharing toolbar." : "You can stop sharing from the sharing toolbar.")
            ];
            var action = RunDialog(288, 309, controls, "Request expires in", started, request.ConsentTimeoutSeconds, null, ct);
            return action switch
            {
                PrimaryAction => LocalViewReply.Allowed,
                CancelAction => LocalViewReply.Denied,
                DesktopUnavailableAction => LocalViewReply.DesktopUnavailable,
                _ => LocalViewReply.TargetUnavailable
            };
        }, ct);

    private static string ViewConsentText(int displays) => displays == 1
        ? "Allow this technician to view your primary display."
        : $"Allow this technician to view these {displays} connected displays.";

    public static Task<bool> ShowSharingAsync(LocalViewRequest request, long started, TaskCompletionSource shown,
        CancellationToken ct, WindowsSupportControlIndicator? control) =>
        Task.Run(() =>
        {
            if (ct.IsCancellationRequested) return false;
            var controls = new List<DialogItem>
            {
                new(7, 7, 150, 13, 0, Static, StaticText | EndEllipsis,
                    request.IsManagedDesktop ? $"Managed desktop · {request.Operator}" : request.Operator),
                new(161, 7, 62, 13, AccessMode, Static, StaticText, "View only"),
                new(225, 7, 78, 13, Countdown, Static, StaticText, "")
            };
            if (control is not null)
                controls.Add(new(309, 4, 76, 17, ReleaseControl, Button, TabStop, "Stop &control"));
            controls.Add(new(control is null ? (short)312 : (short)391, 4, 75, 17, PrimaryAction, Button, TabStop | 1, "&Stop sharing"));
            var result = RunDialog(control is null ? (short)394 : (short)473, 25, controls, "Ends in", started,
                request.LifetimeSeconds, shown, ct, $"{request.Organization} · NetRatel Screen Sharing", control);
            if (result == DesktopUnavailableAction) throw new WindowsSupportDesktopUnavailableException();
            return result is PrimaryAction or CancelAction;
        });

    private static int RunDialog(short width, short height, IReadOnlyList<DialogItem> controls,
        string countdownLabel, long started, int seconds, TaskCompletionSource? shown, CancellationToken ct, string title = "NetRatel Remote Support",
        WindowsSupportControlIndicator? control = null, bool automation = false,
        Action<nint>? initialize = null, Action<nint>? accept = null, Action<nint>? update = null, Action? toggle = null)
    {
        const uint inputMessage = 0x8002; // WM_APP + 2
        var outcome = 0;
        nint Callback(nint window, uint message, nuint wParam, nint lParam)
        {
            switch (message)
            {
                case inputMessage:
                    control?.Dispatch();
                    return 1;
                case 0x0110: // WM_INITDIALOG
                    initialize?.Invoke(window);
                    if (SetTimer(window, Timer, 500, 0) != 0 && Refresh(window)) return 1;
                    _ = PostMessage(window, CancelMessage, 0, 0);
                    return 1;
                case 0x0113 when wParam == Timer: // WM_TIMER
                    if (!Refresh(window)) _ = DestroyWindow(window);
                    return 1;
                case 0x0111 when (int)(wParam & 0xffff) == VoiceMute:
                    toggle?.Invoke();
                    update?.Invoke(window);
                    return 1;
                case 0x0111 when (int)(wParam & 0xffff) == ReleaseControl:
                    control?.Stop();
                    _ = Refresh(window);
                    return 1;
                case 0x0111 when (int)(wParam & 0xffff) is PrimaryAction or CancelAction: // WM_COMMAND
                    control?.Stop();
                    if (Refresh(window)) outcome = (int)(wParam & 0xffff);
                    if (outcome == PrimaryAction) accept?.Invoke(window);
                    _ = DestroyWindow(window);
                    return 1;
                case CloseMessage:
                    control?.Stop();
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
            if (ct.IsCancellationRequested || remaining <= 0) return false;
            if (!WindowsSupportCapture.IsDefaultInputDesktop())
            {
                control?.Stop(RemoteSupportV3InputOutcome.DesktopUnavailable);
                outcome = DesktopUnavailableAction;
                return false;
            }
            update?.Invoke(window);
            _ = SetDlgItemText(window, Countdown, $"{countdownLabel} {remaining / 60:00}:{remaining % 60:00}");
            if (control is not null && !automation)
            {
                var state = control.State;
                _ = SetDlgItemText(window, AccessMode, state switch
                {
                    WindowsSupportControlState.Active => "Remote control",
                    WindowsSupportControlState.Paused => "Control paused",
                    _ => "View only"
                });
                _ = ShowWindow(GetDlgItem(window, ReleaseControl), state != WindowsSupportControlState.ViewOnly ? 4 : 0);
            }
            return true;
        }

        DialogCallback callback = Callback;
        var window = CreateDialogIndirectParam(GetModuleHandle(null), BuildTemplate(width, height, controls, shown is null, title),
            0, callback, 0);
        if (window == 0) throw new Win32Exception(Marshal.GetLastWin32Error());

        try
        {
            using var onCancel = ct.Register(() => _ = PostMessage(window, CancelMessage, 0, 0));
            if (control is not null) control.Window = window;
            control?.SetDispatcher(() => PostMessage(window, inputMessage, 0, 0));
            using var localInput = control is not null ? WindowsSupportLocalInputPriority.Install(control) : null;
            if (shown is not null &&
                SystemParametersInfo(0x0030, 0, out var workArea, 0) && // SPI_GETWORKAREA, primary display
                GetWindowRect(window, out var bounds))
            {
                var x = Math.Max(workArea.Left, workArea.Left + (workArea.Right - workArea.Left - (bounds.Right - bounds.Left)) / 2);
                _ = SetWindowPos(window, 0, x, workArea.Top + 8 + (toggle is null ? 0 : bounds.Bottom - bounds.Top + 4), 0, 0, 0x0015); // NOSIZE | NOZORDER | NOACTIVATE
            }
            _ = ShowWindow(window, shown is null ? 5 : 4); // SW_SHOW / SW_SHOWNOACTIVATE
            if (shown is null) _ = SetForegroundWindow(window);
            else if (automation && control is { LocalPriorityReady: false }) return CancelAction;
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
            control?.Stop();
            if (IsWindow(window)) _ = DestroyWindow(window);
            GC.KeepAlive(callback);
        }
    }

    private static byte[] BuildTemplate(short width, short height, IReadOnlyList<DialogItem> controls, bool centered, string title)
    {
        using var stream = new MemoryStream();
        using var template = new BinaryWriter(stream, Encoding.Unicode);
        const uint dialogStyle = 0x80c800c0; // WS_POPUP | WS_CAPTION | WS_SYSMENU | DS_MODALFRAME | DS_SETFONT
        template.Write(dialogStyle | (centered ? 0x0800u : 0u)); // DS_CENTER
        // The toolbar keeps its native caption for dragging and closing.
        template.Write(centered ? 0x00000008u : 0x08000088u); // TOPMOST, plus NOACTIVATE and TOOLWINDOW
        template.Write((ushort)controls.Count);
        template.Write((short)(centered ? 0 : 8));
        template.Write((short)(centered ? 0 : 8));
        template.Write(width);
        template.Write(height);
        template.Write((ushort)0); // No menu or custom window class.
        template.Write((ushort)0);
        WriteText(title);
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
    private struct WindowRect
    {
        internal int Left, Top, Right, Bottom;
    }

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
    private static extern nint GetDlgItem(nint window, int item);

    [DllImport("user32.dll")]
    private static extern bool ShowWindow(nint window, int command);

    [DllImport("user32.dll", EntryPoint = "SystemParametersInfoW")]
    private static extern bool SystemParametersInfo(uint action, uint parameter, out WindowRect value, uint flags);

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(nint window, out WindowRect bounds);

    [DllImport("user32.dll")]
    private static extern bool SetWindowPos(nint window, nint insertAfter, int x, int y, int width, int height, uint flags);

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
