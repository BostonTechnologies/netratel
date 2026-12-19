using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using NAudio.CoreAudioApi;

namespace NetRatel.Client.Service.RemoteSupport.V3;

internal static partial class WindowsSupportUi
{
    private const ushort VoiceMute = 111;
    private const ushort Microphone = 112;
    private const ushort Speakers = 113;
    private const ushort CallStatus = 114;

    internal sealed record Devices(string Input, string Output);
    private sealed record Device(string Id, string Label);

    public static Task<Devices?> AskVoiceAsync(LocalViewRequest request, DateTimeOffset expires, CancellationToken ct) =>
        Task.Run<Devices?>(() =>
        {
            using var devices = new MMDeviceEnumerator();
            var inputs = ListDevices(devices, DataFlow.Capture);
            var outputs = ListDevices(devices, DataFlow.Render);
            var available = inputs.Count > 0 && outputs.Count > 0;
            var remaining = (int)Math.Ceiling((expires - DateTimeOffset.UtcNow).TotalSeconds);
            if (remaining is <= 0 or > 31 || ct.IsCancellationRequested) return null;
            DialogItem[] items =
            [
                new(10, 9, 272, 36, 0, Static, StaticText, $"Voice call from {request.Operator}"),
                new(10, 46, 272, 25, 0, Static, StaticText, request.Organization),
                new(10, 73, 272, 26, 0, Static, StaticText, available
                    ? "Share microphone audio and hear the technician? Use a headset to reduce echo. You can mute or hang up at any time."
                    : "Voice needs an available microphone and speakers. Check your devices and Windows microphone permissions."),
                new(10, 103, 272, 12, 0, Static, StaticText, "Microphone"),
                new(10, 117, 272, 90, Microphone, 0x85, TabStop | 0x00200003, ""),
                new(10, 139, 272, 12, 0, Static, StaticText, "Speakers or headphones"),
                new(10, 153, 272, 90, Speakers, 0x85, TabStop | 0x00200003, ""),
                new(10, 178, 272, 12, Countdown, Static, StaticText, ""),
                new(10, 195, 130, 19, CancelAction, Button, TabStop | 1, "&Decline"),
                new(152, 195, 130, 19, PrimaryAction, Button, TabStop | (available ? 0u : 0x08000000u), "&Accept voice call")
            ];
            Devices? selection = null;
            var answer = RunDialog(292, 222, items, "Invitation expires in", Stopwatch.GetTimestamp(), remaining, null,
                ct, "NetRatel voice invitation", initialize: window =>
                {
                    Populate(window, Microphone, inputs);
                    Populate(window, Speakers, outputs);
                }, accept: window =>
                {
                    var mic = (int)Combo(window, Microphone, 0x147, 0, null);
                    var speaker = (int)Combo(window, Speakers, 0x147, 0, null);
                    if ((uint)mic < inputs.Count && (uint)speaker < outputs.Count)
                        selection = new(inputs[mic].Id, outputs[speaker].Id);
                });
            return answer == PrimaryAction && expires > DateTimeOffset.UtcNow ? selection : null;
        }, ct);

    private static List<Device> ListDevices(MMDeviceEnumerator devices, DataFlow direction)
    {
        var result = new List<Device>();
        foreach (var endpoint in devices.EnumerateAudioEndPoints(direction, DeviceState.Active))
            using (endpoint) result.Add(new(endpoint.ID, endpoint.FriendlyName));
        return result;
    }

    private static void Populate(nint window, ushort id, List<Device> options)
    {
        foreach (var item in options) _ = Combo(window, id, 0x143, 0, item.Label);
        _ = Combo(window, id, 0x14e, 0, null);
    }

    [DllImport("user32.dll", EntryPoint = "SendDlgItemMessageW", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern nint Combo(nint dialog, int id, uint message, nuint index, string? text);

    public static Task ShowCallAsync(LocalViewRequest request, WindowsSupportVoice.Call call,
        TaskCompletionSource shown, WindowsSupportControlIndicator? control, CancellationToken ct) => Task.Run(() =>
    {
        DialogItem[] controls =
        [
            new(6, 6, 160, 14, CallStatus, Static, StaticText, "Starting voice"),
            new(169, 6, 82, 14, Countdown, Static, StaticText, ""),
            new(253, 3, 67, 19, VoiceMute, Button, TabStop, "Mute"),
            new(324, 3, 67, 19, PrimaryAction, Button, TabStop, "Hang up")
        ];
        _ = RunDialog(397, 25, controls, "Limit", Stopwatch.GetTimestamp(), request.LifetimeSeconds,
            shown, ct, $"NetRatel voice · {request.Operator}", update: window =>
            {
                _ = SetDlgItemText(window, CallStatus, call.Muted ? "Voice · microphone muted" :
                    call.Live ? "Voice live · microphone on" : "Starting voice");
                _ = SetDlgItemText(window, VoiceMute, call.Muted ? "Unmute" : "Mute");
            }, toggle: () =>
            {
                // A real local click first trips the local-priority hook. An
                // injected click must not reopen the participant's microphone.
                if (!call.Muted || control is null || control.State == WindowsSupportControlState.ViewOnly)
                    call.Muted = !call.Muted;
            });
    }, ct);
}
