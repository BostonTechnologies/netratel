using System;
using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using NetRatel.Shared.Contracts.RemoteSupport;
using Outcome = NetRatel.AgentGateway.Contracts.V1.RemoteSupportV3InputOutcome;

namespace NetRatel.Client.Service.RemoteSupport.V3;

internal sealed partial class WindowsSupportInput
{
    // Retry OpenClipboard only. All mutations and input run on the hook thread.
    // Yield between attempts so physical input and the local Stop always win.
    public async Task<Outcome> PasteAsync(RemoteSupportV3Input input, byte[] body,
        WindowsSupportControlIndicator indicator, CancellationToken ct)
    {
        var issued = BinaryPrimitives.ReadInt64LittleEndian(body);
        if (!RemoteSupportPaste.ValidText(body.AsSpan(8))) return Outcome.ClipboardRefused;
        var text = RemoteSupportPaste.WindowsText(body.AsSpan(8));
        var foreground = GetForegroundWindow();
        var original = GetClipboardSequenceNumber();
        uint written = 0;
        bool Current() => !ct.IsCancellationRequested && indicator.State == WindowsSupportControlState.Active &&
            RemoteSupportPaste.IsFresh(issued, DateTimeOffset.UtcNow) && WindowsSupportCapture.IsDefaultInputDesktop() &&
            foreground != 0 && foreground != indicator.Window && GetForegroundWindow() == foreground &&
            _integrity is { } own && WindowsSupportForegroundIntegrity.ReadForeground() is { } level && level <= own &&
            _activeDisplayGeneration == input.DisplayGeneration;

        for (var retry = 0; retry < 5; retry++)
        {
            var result = await indicator.ApplyAsync(() => capture.ApplyToCurrentDisplay(input, (_, _) =>
            {
                if (!Current() || !TryReleaseHeld() || GetClipboardSequenceNumber() != original)
                    return Outcome.ClipboardRefused;
                if (!OpenClipboard(indicator.Window)) return Outcome.NoOp;
                try
                {
                    if (!Current() || GetClipboardSequenceNumber() != original || !WriteUnicode(text))
                        return Outcome.ClipboardRefused;
                    written = GetClipboardSequenceNumber();
                    return Outcome.ClipboardWritten;
                }
                finally { CloseClipboard(); }
            }), ct).ConfigureAwait(false);
            if (result == Outcome.NoOp)
            {
                await Task.Delay(20, ct).ConfigureAwait(false);
                continue;
            }
            if (result != Outcome.ClipboardWritten || input.Code == 0) return result;
            return await indicator.ApplyAsync(() => capture.ApplyToCurrentDisplay(input, (_, _) =>
            {
                if (!Current() || written == 0 || GetClipboardSequenceNumber() != written)
                    return Outcome.ChordUncertain;
                NativeInput[] chord = [Key(0x1d, false), Key(0x2f, false), Key(0x2f, true), Key(0x1d, true)];
                var count = SendInput(4, chord, Marshal.SizeOf<NativeInput>());
                if (count == 4) return Outcome.ChordSent;
                if (count == 2) _keys.Add(0x2f);
                if (count is > 0 and < 4) _keys.Add(0x1d);
                return TryReleaseHeld() ? Outcome.ChordUncertain : Outcome.HeldReleaseFailed;
            }), ct).ConfigureAwait(false);
        }
        return Outcome.ClipboardRefused;
    }

    private static bool WriteUnicode(string text)
    {
        var memory = GlobalAlloc(0x42, (nuint)((text.Length + 1) * 2)); // movable, zero-terminated
        if (memory == 0) return false;
        try
        {
            var pointer = GlobalLock(memory);
            if (pointer == 0) return false;
            try
            {
                var chars = text.ToCharArray();
                try { Marshal.Copy(chars, 0, pointer, chars.Length); }
                finally { Array.Clear(chars); }
            }
            finally { GlobalUnlock(memory); }
            if (!EmptyClipboard() || SetClipboardData(13, memory) == 0) return false; // CF_UNICODETEXT
            memory = 0; // Windows now owns the allocation.
            return true;
        }
        finally { if (memory != 0) GlobalFree(memory); }
    }

    [DllImport("user32.dll")] private static extern nint GetForegroundWindow();
    [DllImport("user32.dll")] private static extern uint GetClipboardSequenceNumber();
    [DllImport("user32.dll")] private static extern bool OpenClipboard(nint owner);
    [DllImport("user32.dll")] private static extern bool EmptyClipboard();
    [DllImport("user32.dll")] private static extern nint SetClipboardData(uint format, nint data);
    [DllImport("user32.dll")] private static extern bool CloseClipboard();
    [DllImport("user32.dll")] private static extern uint SendInput(uint count, [In] NativeInput[] input, int size);
    [DllImport("kernel32.dll")] private static extern nint GlobalAlloc(uint flags, nuint bytes);
    [DllImport("kernel32.dll")] private static extern nint GlobalLock(nint data);
    [DllImport("kernel32.dll")] private static extern bool GlobalUnlock(nint data);
    [DllImport("kernel32.dll")] private static extern nint GlobalFree(nint data);
}
