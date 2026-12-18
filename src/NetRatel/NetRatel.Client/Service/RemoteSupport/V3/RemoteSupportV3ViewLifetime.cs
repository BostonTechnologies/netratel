using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Grpc.Core;
using NetRatel.AgentGateway.Contracts.V1;
using NetRatel.Client.Service.Gateway;

namespace NetRatel.Client.Service.RemoteSupport.V3;

internal sealed record RemoteSupportV3ViewOutcome(RemoteSupportV3ViewEndReason Reason,
    int? HelperExitCode = null, Exception? FirstFailure = null);

internal static class RemoteSupportV3ViewLifetime
{
    internal static async Task<RemoteSupportV3ViewOutcome> CompleteAsync(Task helperExit, Task media, Task target,
        Task input, Func<int?> exitCode, CancellationTokenSource scope, Action<string> log)
    {
        Task[] operations = [helperExit, media, target, input];
        var token = scope.Token;
        Task? completed = null;
        Exception? failure = null;
        try
        {
            completed = await Task.WhenAny(operations).WaitAsync(token).ConfigureAwait(false);
            await completed.ConfigureAwait(false);
        }
        catch (Exception error) when (!GatewayFailure.IsOwnerCancellation(error, token)) { failure = error; }
        catch (Exception error) when (GatewayFailure.IsOwnerCancellation(error, token))
        {
            return await StopAndReturnAsync(RemoteSupportV3ViewEndReason.Cancelled).ConfigureAwait(false);
        }

        if (completed == media && failure is not null && GatewayFailure.AllLeaves(failure, leaf => leaf is IOException))
        {
            // Closing a pipe can be observed before the helper's real exit code.
            await ObserveAsync(helperExit.WaitAsync(TimeSpan.FromSeconds(1), token), token, log, "helper exit wait")
                .ConfigureAwait(false);
        }

        int? code = null;
        try { code = exitCode(); }
        catch (Exception error)
        {
            log($"Remote Support V3 helper exit inspection failed. failure={GatewayFailure.Describe(error)}.");
            failure ??= error;
        }
        var outcome = token.IsCancellationRequested && failure is null && code != WindowsSupportViewPipe.LocalStopExitCode
            ? RemoteSupportV3ViewEndReason.Cancelled : Classify(code, failure);
        // The helper and the target watcher can finish in either order.
        if (NeedsLogonCheck(outcome) && (failure is WindowsSupportLogonChangedException ||
            target.Exception?.GetBaseException() is WindowsSupportLogonChangedException))
            outcome = RemoteSupportV3ViewEndReason.LogonChanged;
        return await StopAndReturnAsync(outcome, code).ConfigureAwait(false);

        async Task<RemoteSupportV3ViewOutcome> StopAndReturnAsync(RemoteSupportV3ViewEndReason reason, int? code = null)
        {
            var shuttingDown = Task.WhenAll(
                operations.Where(task => task != completed)
                    .Select(task => ObserveAsync(task, token, log, "view task"))
                    .Append(ObserveAsync(scope.CancelAsync(), token, log, "view cancellation")));
            try { await shuttingDown.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false); }
            catch (TimeoutException)
            {
                log("Warning: Remote Support V3 view cleanup exceeded its deadline. Closing the owned helper and capture pipe.");
            }
            return new(reason, code, failure);
        }
    }

    internal static bool NeedsLogonCheck(RemoteSupportV3ViewEndReason reason) =>
        reason is RemoteSupportV3ViewEndReason.CaptureFailure or RemoteSupportV3ViewEndReason.PipeEof or
            RemoteSupportV3ViewEndReason.PipeFailure or RemoteSupportV3ViewEndReason.HelperUnavailable or
            RemoteSupportV3ViewEndReason.DesktopUnavailable;

    private static RemoteSupportV3ViewEndReason Classify(int? exitCode, Exception? error) => exitCode switch
    {
        WindowsSupportViewPipe.LocalStopExitCode => RemoteSupportV3ViewEndReason.LocalStop,
        WindowsSupportViewPipe.DesktopUnavailableExitCode => RemoteSupportV3ViewEndReason.DesktopUnavailable,
        WindowsSupportViewPipe.TargetUnavailableExitCode => RemoteSupportV3ViewEndReason.HelperUnavailable,
        _ => error switch
        {
            WindowsSupportLogonChangedException => RemoteSupportV3ViewEndReason.LogonChanged,
            EndOfStreamException => RemoteSupportV3ViewEndReason.PipeEof,
            IOException => RemoteSupportV3ViewEndReason.PipeFailure,
            RpcException { StatusCode: StatusCode.PermissionDenied or StatusCode.Unauthenticated }
                => RemoteSupportV3ViewEndReason.AccessRefused,
            RpcException => RemoteSupportV3ViewEndReason.MediaTransport,
            _ => RemoteSupportV3ViewEndReason.CaptureFailure
        }
    };

    private static async Task ObserveAsync(Task task, CancellationToken owner, Action<string> log, string operation)
    {
        try { await task.ConfigureAwait(false); }
        catch (Exception error)
        {
            if (!GatewayFailure.IsOwnerCancellation(error, owner))
                log($"Remote Support V3 {operation} cleanup failed. failure={GatewayFailure.Describe(error)}.");
        }
    }
}

internal sealed class WindowsSupportLogonChangedException() : IOException("The approved Windows logon changed.");

internal sealed class WindowsSupportDesktopUnavailableException() : IOException("The Windows input desktop is unavailable.");
