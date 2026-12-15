using System;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using NetRatel.Shared.Contracts.ComputerUse;

namespace NetRatel.Client.Service.RemoteSupport.V3;

// Only the native dialog primitive and physical input priority are shared.
// There is intentionally no managed or attended support decision in this UI.
internal static partial class WindowsSupportUi
{
    internal static Task<bool> ApproveAutomationAsync(ComputerUseCommand command, string application, int seconds, CancellationToken ct) =>
        Task.Run(() =>
        {
            var consent = command.Consent!;
            var action = command.Operation switch
            {
                ComputerUseOperations.Capabilities => "Check the automation provider on this desktop.",
                ComputerUseOperations.ListWindows => "List visible application names and window titles.",
                _ when command.ControlAllowed => "View this window and send automated input.",
                _ => "View this window and read its contents."
            };
            var access = command.Operation == ComputerUseOperations.Open
                ? $"Until {consent.EndsAtUtc.ToLocalTime():T} or earlier if you stop."
                : "One request only.";
            DialogItem[] controls =
            [
                new(10, 10, 285, 15, 0, Static, StaticText, "Allow Computer Use automation?"),
                new(10, 29, 285, 25, 0, Static, StaticText, action),
                new(10, 58, 285, 15, 0, Static, StaticText | EndEllipsis, application),
                new(10, 76, 285, 27, 0, Static, StaticText, $"Requested by {consent.Operator} · Tenant {consent.TenantId}"),
                new(10, 108, 285, 15, 0, Static, StaticText, access),
                new(10, 127, 285, 15, Countdown, Static, StaticText, ""),
                new(10, 146, 136, 20, CancelAction, Button, TabStop | 1, "&Deny"),
                new(158, 146, 137, 20, PrimaryAction, Button, TabStop,
                    command.ControlAllowed ? "Allow automated &control" : "&Allow read access")
            ];
            return RunDialog(305, 176, controls, "Request expires in", Stopwatch.GetTimestamp(), seconds,
                null, ct, "NetRatel Computer Use") == PrimaryAction;
        }, ct);

    internal static Task ShowAutomationAsync(bool control, int seconds, TaskCompletionSource visible,
        CancellationTokenSource session) =>
        Task.Run(() =>
        {
            var priority = control ? new WindowsSupportControlIndicator() : null;
            priority?.Begin(session);
            priority?.SetActive(true);
            try
            {
                DialogItem[] controls =
                [
                    new(7, 7, 115, 13, 0, Static, StaticText, control ? "Automated control" : "Automated viewing"),
                    new(127, 7, 86, 13, Countdown, Static, StaticText, ""),
                    new(215, 4, 83, 17, PrimaryAction, Button, TabStop | 1, "&Stop automation")
                ];
                RunDialog(305, 25, controls, "Ends in", Stopwatch.GetTimestamp(), seconds,
                    visible, session.Token, "NetRatel Computer Use", priority, automation: true);
            }
            finally
            {
                priority?.End();
                session.Cancel();
                visible.TrySetCanceled();
            }
        });
}
