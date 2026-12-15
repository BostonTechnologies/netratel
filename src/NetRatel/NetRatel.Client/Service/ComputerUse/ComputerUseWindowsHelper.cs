using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Linq;
using System.Runtime.Versioning;
using System.Security.Principal;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32.SafeHandles;
using NetRatel.Client.Service.RemoteSupport.V3;
using NetRatel.Shared.Contracts.ComputerUse;

namespace NetRatel.Client.Service.ComputerUse;

/// <summary>One locally approved request or one exact application lease per child process.</summary>
[SupportedOSPlatform("windows")]
internal static class ComputerUseWindowsHelper
{
    internal const string PipePrefix = "NetRatelComputerUse-";

    internal static async Task<int> RunAsync(string name, CancellationToken ct)
    {
        using var process = Process.GetCurrentProcess();
        if (process.SessionId <= 0 || !name.StartsWith(PipePrefix, StringComparison.Ordinal) ||
            !Guid.TryParseExact(name.AsSpan(PipePrefix.Length), "N", out _)) return 2;
        using var pipe = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous,
            TokenImpersonationLevel.Identification);
        using var session = CancellationTokenSource.CreateLinkedTokenSource(ct);
        session.CancelAfter(TimeSpan.FromSeconds(10));
        try
        {
            WindowsSupportCapture.EnterPhysicalPixelCoordinates();
            await pipe.ConnectAsync(session.Token).ConfigureAwait(false);
            if (!ComputerUsePipeSecurity.IsVerifiedSupportService(pipe)) return 2;

            var first = await ReadAsync(pipe, session.Token).ConfigureAwait(false);
            var command = first.Command;
            if (ComputerUseValidation.ValidateCommand(command) is not null || !command.Target.IsExactLogon ||
                command.Operation is not (ComputerUseOperations.Capabilities or ComputerUseOperations.ListWindows or ComputerUseOperations.Open) ||
                command.Target.WindowsSessionId != process.SessionId || first.LogonSid is null || !first.Options.Enabled ||
                command.Consent is not { TenantId: > 0, Operator.Length: > 0 and <= 128 } consent ||
                consent.Operator.Any(character => char.IsControl(character) ||
                    char.GetUnicodeCategory(character) == System.Globalization.UnicodeCategory.Format) ||
                consent.EndsAtUtc < command.ExpiresAtUtc ||
                consent.EndsAtUtc > DateTimeOffset.UtcNow.AddMinutes(6))
                return 2;

            bool MatchesLogon(SafeAccessTokenHandle token) =>
                WindowsSupportTarget.ReadLogon(token)?.LogonSid.Value == first.LogonSid;
            var desktop = new WindowsComputerUseDesktop(command.Target.LogonReference, MatchesLogon);
            try
            {
                desktop.Validate(command.Target, command.Operation == ComputerUseOperations.Open);
                var approvalSeconds = Math.Min(20, SecondsLeft(command.ExpiresAtUtc) - 1);
                if (approvalSeconds <= 0) return 2;
                session.CancelAfter(TimeSpan.FromSeconds(approvalSeconds + 1));
                var fingerprint = command.Target.IsWindowTarget ? desktop.Fingerprint(command.Target) : null;
                if (!await WindowsSupportUi.ApproveAutomationAsync(command, Describe(command), approvalSeconds, session.Token).ConfigureAwait(false))
                    return await RejectAsync(pipe, command, "local_consent_denied", session.Token).ConfigureAwait(false);
                desktop.Validate(command.Target, command.Operation == ComputerUseOperations.Open);
                if (fingerprint is not null && fingerprint != desktop.Fingerprint(command.Target))
                    return await RejectAsync(pipe, command, "target_identity_changed", session.Token).ConfigureAwait(false);
            }
            catch (ComputerUseRefusalException refusal)
            {
                return await RejectAsync(pipe, command, refusal.Code, session.Token).ConfigureAwait(false);
            }
            await ServeAsync(pipe, first, desktop, session).ConfigureAwait(false);
            return 0;
        }
        catch (Exception error) when (error is OperationCanceledException or IOException or InvalidOperationException or
            Win32Exception or UnauthorizedAccessException or JsonException or ArgumentException or System.Security.SecurityException)
        {
            // Never forward window titles, account names, typed text or exception messages to the service log.
            return 2;
        }
    }

    private static async Task ServeAsync(Stream pipe, ComputerUsePipeRequest first, WindowsComputerUseDesktop desktop,
        CancellationTokenSource session)
    {
        var command = first.Command;
        var remaining = SecondsLeft(command.Consent!.EndsAtUtc);
        if (remaining <= 0) return;
        session.CancelAfter(TimeSpan.FromSeconds(remaining));
        var visible = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var indicator = WindowsSupportUi.ShowAutomationAsync(command.ControlAllowed, remaining, visible, session);
        try
        {
            await visible.Task.WaitAsync(TimeSpan.FromSeconds(3), session.Token).ConfigureAwait(false);
            await using var host = ComputerUseInteractiveHost.Create(true, () => session.IsCancellationRequested, desktop);
            var request = first;
            while (!session.IsCancellationRequested)
            {
                var current = request.Command;
                if (request.LogonSid != first.LogonSid || request.Options != first.Options ||
                    current.Consent != command.Consent || current.Target != command.Target ||
                    current.Provider != command.Provider || current.SessionId != command.SessionId ||
                    current.ControlAllowed != command.ControlAllowed || current.ExpiresAtUtc > command.Consent.EndsAtUtc)
                    return;

                var result = await host.ExecuteAsync(request, session.Token).ConfigureAwait(false);
                if (result.Windows is { } windows)
                {
                    try { result = result with { Windows = EligibleWindows(desktop, command.Target, windows, session.Token) }; }
                    catch (ComputerUseRefusalException refusal) { result = ComputerUseResult.Refused(current, refusal.Code); }
                }
                await ComputerUsePipe.WriteAsync(pipe, result, ComputerUseContract.MaximumResponseBytes, session.Token).ConfigureAwait(false);
                if (command.Operation != ComputerUseOperations.Open || current.Operation == ComputerUseOperations.Close) return;

                using var idle = CancellationTokenSource.CreateLinkedTokenSource(session.Token);
                var left = current.ExpiresAtUtc - DateTimeOffset.UtcNow;
                if (left <= TimeSpan.Zero) return;
                idle.CancelAfter(left);
                request = await ReadAsync(pipe, idle.Token).ConfigureAwait(false);
                if (request.Command.Operation is ComputerUseOperations.Discover or ComputerUseOperations.Open or
                    ComputerUseOperations.ListWindows or ComputerUseOperations.Capabilities) return;
            }
        }
        finally
        {
            await session.CancelAsync().ConfigureAwait(false);
            await indicator.ConfigureAwait(false);
        }
    }

    private static IReadOnlyList<ComputerUseWindow> EligibleWindows(WindowsComputerUseDesktop desktop,
        ComputerUseTarget logon, IReadOnlyList<ComputerUseWindow> windows, CancellationToken ct)
    {
        var eligible = new List<ComputerUseWindow>();
        foreach (var window in windows)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                desktop.Validate(logon with { ProcessId = window.ProcessId, WindowId = window.WindowId }, true);
                eligible.Add(window);
            }
            catch (ComputerUseRefusalException) { continue; }
        }
        desktop.Validate(logon, false);
        return eligible;
    }

    private static int SecondsLeft(DateTimeOffset deadline) => (int)Math.Floor((deadline - DateTimeOffset.UtcNow).TotalSeconds);

    private static string Describe(ComputerUseCommand command)
    {
        if (command.Target.ProcessId is not { } id) return $"Current Windows session · {command.Provider}";
        using var process = Process.GetProcessById(id);
        return $"{process.ProcessName} · PID {id} · window {command.Target.WindowId}";
    }

    private static Task<ComputerUsePipeRequest> ReadAsync(Stream pipe, CancellationToken ct) =>
        ComputerUsePipe.ReadAsync<ComputerUsePipeRequest>(pipe, ComputerUseContract.MaximumRequestBytes, ct);

    private static async Task<int> RejectAsync(Stream pipe, ComputerUseCommand command, string reason, CancellationToken ct)
    {
        await ComputerUsePipe.WriteAsync(pipe, ComputerUseResult.Refused(command, reason),
            ComputerUseContract.MaximumResponseBytes, ct).ConfigureAwait(false);
        return 2;
    }
}
