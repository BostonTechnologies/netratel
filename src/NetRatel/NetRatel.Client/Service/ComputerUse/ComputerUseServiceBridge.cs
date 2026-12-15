using System;
using System.ComponentModel;
using System.IO;
using System.IO.Pipes;
using System.Linq;
using System.Runtime.Versioning;
using System.Security.Principal;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32.SafeHandles;
using NetRatel.AgentGateway.Contracts.V1;
using NetRatel.Client.Service.RemoteSupport.V3;
using NetRatel.Client.Service.Updates;
using NetRatel.Shared.Contracts.ComputerUse;

namespace NetRatel.Client.Service.ComputerUse;

internal static partial class ComputerUseHost
{
    [SupportedOSPlatform("windows")]
    private static ComputerUseBinding BindInstalled(ComputerUseOptions settings, int tenantId)
    {
        using var identity = WindowsIdentity.GetCurrent();
        if (!identity.IsSystem || tenantId <= 0 || RemoteSupportV3Host.GetWindowsInstallationBlocker(out _) is not null)
            return new(null, null, ComputerUseContract.Unsupported);
        using var image = WindowsSupportPackage.OpenVerified(Environment.ProcessPath, out _);
        if (image is null || !WindowsSupportPackage.AllowDesktopExecution(image))
            return new(null, null, ComputerUseContract.HelperUnavailable);

        var bridge = new ComputerUseServiceBridge(settings, tenantId);
        return new(bridge.ExecuteAsync, bridge.RevokeAsync);
    }

    internal static Task<int> RunHelperAsync(string name, CancellationToken token) => OperatingSystem.IsWindows()
        ? ComputerUseWindowsHelper.RunAsync(name, token) : Task.FromResult(2);
}

/// <summary>
/// One bridge per admitted control stream, with a private inventory nonce.
/// The service only validates the logon and supervises the user process.
/// All desktop operations and consent occur in that interactive process.
/// </summary>
[SupportedOSPlatform("windows")]
internal sealed class ComputerUseServiceBridge(ComputerUseOptions settings, int tenantId)
{
    private readonly WindowsSupportTarget _targets = new();
    private readonly object _gate = new();
    private ComputerUseCommand? _pending;
    private CancellationTokenSource? _interrupt;
    private volatile Helper? _active;
    private volatile bool _closed;

    internal Task<ComputerUseResult> ExecuteAsync(ComputerUseCommand command, CancellationToken token)
    {
        if (ComputerUseValidation.ValidateCommand(command) is { } failure)
            return Task.FromResult(ComputerUseResult.Refused(command, failure));
        lock (_gate)
        {
            if (_closed || !settings.Enabled)
                return Task.FromResult(ComputerUseResult.Refused(command, "computer_use_disabled"));
            if (command.ExpiresAtUtc <= DateTimeOffset.UtcNow)
                return Task.FromResult(ComputerUseResult.Refused(command, "lease_expired"));
            if (_pending is { } current)
            {
                // Fence a pending launch as well as an in-flight provider call.
                if (command.Operation is ComputerUseOperations.Close or ComputerUseOperations.Pause)
                {
                    var matching = current.SessionId == command.SessionId && current.SessionRevision < command.SessionRevision &&
                        current.Target == command.Target && current.Consent == command.Consent &&
                        current.ControlAllowed == command.ControlAllowed && current.Provider == command.Provider;
                    if (matching) _interrupt?.Cancel();
                    // A separate logon scan can be in progress while an idle
                    // helper owns the desktop. Stop must still reach that lease.
                    if (_active is { } helper && helper.Matches(command) && (matching || current.SessionId != command.SessionId))
                    {
                        helper.Dispose();
                        return Task.FromResult(Closed(command));
                    }
                    if (matching) return Task.FromResult(Closed(command));
                }
                return Task.FromResult(ComputerUseResult.Refused(command, "agent_busy"));
            }
            _pending = command;
            _interrupt = CancellationTokenSource.CreateLinkedTokenSource(token);
            var cancellation = _interrupt.Token;
            // Keep synchronous package checks and WTS calls off the gateway receive loop.
            return Task.Run(() => DispatchAsync(command, cancellation));
        }
    }

    internal Task RevokeAsync(CancellationToken token)
    {
        lock (_gate)
        {
            _closed = true;
            _interrupt?.Cancel();
            _active?.Dispose();
        }
        return Task.CompletedTask;
    }

    private async Task<ComputerUseResult> DispatchAsync(ComputerUseCommand command, CancellationToken token)
    {
        try
        {
            token.ThrowIfCancellationRequested();
            if (_closed) return ComputerUseResult.Refused(command, "session_revoked");
            if (command.Operation == ComputerUseOperations.Discover) return Discover(command);
            if (!command.Target.IsExactLogon || command.Consent is not { } consent || consent.TenantId != tenantId)
                return ComputerUseResult.Refused(command, "computer_use_discovery_required");
            return await ExchangeAsync(command, token).ConfigureAwait(false);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException or
            Win32Exception or System.Security.SecurityException or JsonException or TimeoutException)
        {
            ComputerUseDiagnostics.Record("computer_use_helper_unavailable", error);
            return new(ComputerUseContract.Version, command.OperationId, command.SessionId, ComputerUseStatuses.Unknown,
                "computer_use_helper_unavailable", Provider: command.Provider, MayHaveApplied: command.Operation == ComputerUseOperations.Act);
        }
        finally
        {
            lock (_gate)
            {
                _pending = null;
                _interrupt?.Dispose();
                _interrupt = null;
            }
        }
    }

    private ComputerUseResult Discover(ComputerUseCommand command)
    {
        var logons = _targets.Enumerate().Take(ComputerUseContract.MaximumLogons)
            .Select(item => new ComputerUseLogon(item.SessionId, "cua2_" + item.LogonFingerprint)).ToArray();
        return logons.Length == 0 ? ComputerUseResult.Refused(command, "no_interactive_logon") :
            new(ComputerUseContract.Version, command.OperationId, Guid.Empty, ComputerUseStatuses.Observed,
                "logons_discovered", Logons: logons);
    }

    private async Task<ComputerUseResult> ExchangeAsync(ComputerUseCommand command, CancellationToken token)
    {
        var starting = command.Operation is ComputerUseOperations.Open or ComputerUseOperations.Capabilities or ComputerUseOperations.ListWindows;
        var helper = _active;
        if (helper is { Stopped: true }) helper = null;
        if (helper is not null && (starting || !helper.Matches(command)))
            return ComputerUseResult.Refused(command, "controller_conflict");
        if (helper is null && !starting)
            return command.Operation == ComputerUseOperations.Close ? Closed(command) :
                ComputerUseResult.Refused(command, "session_revoked");

        var target = new RemoteSupportV3WindowsTarget
        {
            SessionId = command.Target.WindowsSessionId!.Value,
            LogonFingerprint = command.Target.LogonReference![5..]
        };
        var keep = false;
        try
        {
            using var userToken = _targets.OpenMatchingToken(target, out var logonSid, out var changed);
            if (userToken is null || logonSid is null)
                return ComputerUseResult.Refused(command, changed ? "logon_changed" : "session_disconnected");

            if (helper is null)
            {
                if (command.Provider == ComputerUseProviders.NativeWindows && !settings.EnableNativeProvider)
                    return ComputerUseResult.Refused(command, "provider_disabled");
                if (command.Provider == ComputerUseProviders.CuaDriver && CheckDriverPath(settings.CuaDriverPath) is { } driverError)
                    return ComputerUseResult.Refused(command, driverError);
                using var image = WindowsSupportPackage.OpenVerified(Environment.ProcessPath, out _);
                if (image is null) return ComputerUseResult.Refused(command, "helper_integrity_failed");
                helper = new Helper(command);
                _active = helper;
                token.ThrowIfCancellationRequested();
                if (_closed || !helper.Start(image.Name, userToken, logonSid))
                    return ComputerUseResult.Refused(command, "manual_support_active");
                using var startup = CancellationTokenSource.CreateLinkedTokenSource(token);
                startup.CancelAfter(TimeSpan.FromSeconds(8));
                if (!await helper.AuthenticateAsync(target.SessionId, startup.Token).ConfigureAwait(false))
                    return ComputerUseResult.Refused(command, "helper_not_authenticated");
            }
            token.ThrowIfCancellationRequested();
            if (_closed || helper.Stopped) return ComputerUseResult.Refused(command, "session_revoked");
            using var current = _targets.OpenMatchingToken(target, out var currentSid);
            if (current is null || currentSid is null || !logonSid.Equals(currentSid)) return ComputerUseResult.Refused(command, "logon_changed");

            var result = await helper.SendAsync(new(command, settings, logonSid.Value), token).ConfigureAwait(false);
            if (!ComputerUseValidation.IsMatchingResult(command, result))
                return new(ComputerUseContract.Version, command.OperationId, command.SessionId,
                    ComputerUseStatuses.Unknown, "invalid_helper_result", Provider: command.Provider,
                    MayHaveApplied: command.Operation == ComputerUseOperations.Act);

            keep = command.SessionId != Guid.Empty && command.Operation != ComputerUseOperations.Close &&
                result.Status is not (ComputerUseStatuses.Failed or ComputerUseStatuses.Cancelled or ComputerUseStatuses.Unknown) &&
                (result.Status != ComputerUseStatuses.Refused || command.Operation == ComputerUseOperations.Act &&
                    result.Code is "stale_observation" or "stale_element" or "unsupported_action" or "user_interference");
            return result;
        }
        finally
        {
            if (!keep)
            {
                helper?.Dispose();
                _active = null;
            }
        }
    }

    private static string? CheckDriverPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return "driver_not_installed";
        if (!Path.IsPathFullyQualified(path) || path.Length < 3 || path[1] != ':' ||
            path.AsSpan(2).Contains(':') || !char.IsAsciiLetter(path[0]) ||
            new DriveInfo(path[..3]).DriveType != DriveType.Fixed) return "driver_path_unsafe";
        if (!File.Exists(path)) return "driver_not_installed";
        // Check the ACL as SYSTEM. The user process pins the digest and holds
        // the verified executable open without write or delete sharing.
        return ProtectedUpdateState.IsProtectedFile(path, protectContainingDirectory: true) ? null : "driver_path_unsafe";
    }

    private static ComputerUseResult Closed(ComputerUseCommand command) =>
        new(ComputerUseContract.Version, command.OperationId, command.SessionId, ComputerUseStatuses.Completed,
            "session_revoked", Provider: command.Provider);

    private sealed class Helper(ComputerUseCommand first) : IDisposable
    {
        private readonly object _gate = new();
        private WindowsSupportProcess? _process;
        private NamedPipeServerStream? _pipe;
        private IDisposable? _reservation;
        private volatile bool _stopped;
        private bool _reading;
        private bool _exited;
        public bool Stopped => _stopped;

        public bool Matches(ComputerUseCommand command) =>
            command.SessionId == first.SessionId && command.Target == first.Target && command.Provider == first.Provider &&
            command.ControlAllowed == first.ControlAllowed && command.Consent == first.Consent;

        public bool Start(string executable, SafeAccessTokenHandle token, SecurityIdentifier logonSid)
        {
            lock (_gate)
            {
                if (_stopped) return false;
                _reservation = DesktopPriority.Installed.TryBeginAutomation(Dispose);
                if (_reservation is null) return false;
                var name = ComputerUseWindowsHelper.PipePrefix + Guid.NewGuid().ToString("N");
                _pipe = WindowsSupportProcess.CreatePipe(name, logonSid);
                _process = WindowsSupportProcess.Launch(executable, token, name, computerUse: true);
                _process.Process.Exited += (_, _) =>
                {
                    lock (_gate)
                    {
                        // A short-lived helper may have already written a final reply.
                        _exited = true;
                        if (!_reading) Dispose();
                    }
                };
                _process.Process.EnableRaisingEvents = true;
                return !_stopped;
            }
        }

        public async Task<bool> AuthenticateAsync(int sessionId, CancellationToken ct)
        {
            var pipe = _pipe!;
            await pipe.WaitForConnectionAsync(ct).ConfigureAwait(false);
            lock (_gate) return !_stopped && _process!.IsExpectedPeer(pipe, sessionId);
        }

        public async Task<ComputerUseResult> SendAsync(ComputerUsePipeRequest request, CancellationToken ct)
        {
            lock (_gate)
            {
                ObjectDisposedException.ThrowIf(_stopped, this);
                _reading = true;
            }
            try
            {
                await ComputerUsePipe.WriteAsync(_pipe!, request, ComputerUseContract.MaximumRequestBytes, ct).ConfigureAwait(false);
                return await ComputerUsePipe.ReadAsync<ComputerUseResult>(_pipe!, ComputerUseContract.MaximumResponseBytes, ct).ConfigureAwait(false);
            }
            finally
            {
                lock (_gate)
                {
                    _reading = false;
                    if (_exited) Dispose();
                }
            }
        }

        public void Dispose()
        {
            lock (_gate)
            {
                if (_stopped) return;
                _stopped = true;
                _process?.Dispose(); // kill-on-close also owns the optional driver
                _pipe?.Dispose();
                _reservation?.Dispose();
            }
        }
    }
}
