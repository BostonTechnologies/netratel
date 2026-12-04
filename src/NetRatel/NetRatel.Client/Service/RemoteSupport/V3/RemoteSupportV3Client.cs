using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.Versioning;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using Grpc.Core;
using Grpc.Net.Client;
using NetRatel.AgentGateway.Contracts.V1;
using NetRatel.Client.Service.Gateway;
using NetRatel.Shared.Contracts.RemoteSupport;

namespace NetRatel.Client.Service.RemoteSupport.V3;

[SupportedOSPlatform("windows")]
internal sealed partial class RemoteSupportV3Client(Uri endpoint, string executable, Action<string> log)
{
    private readonly WindowsSupportTarget _targets = new();
    private RemoteSupportV3WindowsInventory _inventory = new();
    private int _helperInUse;

    public async Task RunForPresenceSessionAsync(GatewayPresenceSession presence, string accessToken, CancellationToken ct)
    {
        var retry = new GatewayReconnectPolicy(TimeProvider.System, Random.Shared.NextDouble, TimeSpan.FromSeconds(120));
        var attempt = 0L;
        while (!ct.IsCancellationRequested)
        {
            attempt++;
            retry.BeginAttempt();
            try
            {
                await RunControlAsync(presence, accessToken, retry, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
            catch (Exception exception) when (GatewayReconnectPolicy.IsRecoverable(exception) ||
                exception is RpcException { StatusCode: StatusCode.PermissionDenied, Status.Detail:
                    "tenant_disabled" or "invalid_viewer_origin" or "unsupported_topology" })
            {
                if (ct.IsCancellationRequested) return;
                var delay = retry.FailureDelay();
                var classification = exception is RpcException rpc ? rpc.StatusCode.ToString() : exception.GetType().Name;
                log($"Remote Support V3 control disconnected. connection={presence.ConnectionId:D} epoch={presence.ConnectionEpoch} attempt={attempt} failure={classification} retrySeconds={delay.TotalSeconds:0.###}.");
                await Task.Delay(delay, ct).ConfigureAwait(false);
            }
        }
    }

    private async Task RunControlAsync(GatewayPresenceSession presence, string accessToken, GatewayReconnectPolicy retry,
        CancellationToken ct)
    {
        using var channel = GrpcChannel.ForAddress(endpoint, new GrpcChannelOptions
        {
            MaxReceiveMessageSize = RemoteSupportV3Protocol.MaximumControlBytes,
            MaxSendMessageSize = RemoteSupportV3Protocol.MaximumControlBytes
        });
        using var stopped = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var control = new AgentRemoteSupportV3ControlGateway.AgentRemoteSupportV3ControlGatewayClient(channel);
        using var call = control.Connect(RpcHeaders(presence, accessToken), cancellationToken: stopped.Token);
        using var writer = new RemoteSupportV3ControlWriter(call.RequestStream, stopped.Token);
        await writer.SendAsync(new() { Hello = ToHello(presence) }, stopped.Token).ConfigureAwait(false);
        var publisher = PublishInventoryAsync(writer.SendAsync, presence, stopped.Token);
        ActiveView? view = null;
        Task<bool>? pendingRead = null;
        var admitted = false;
        try
        {
            while (!stopped.IsCancellationRequested)
            {
                pendingRead = call.ResponseStream.MoveNext(stopped.Token);
                Task completed;
                try
                {
                    // Inventory is sent every five seconds and acknowledged by the gateway.
                    completed = await Task.WhenAny(pendingRead, publisher)
                        .WaitAsync(TimeSpan.FromSeconds(20), stopped.Token).ConfigureAwait(false);
                }
                catch (TimeoutException)
                {
                    throw new RpcException(new(StatusCode.DeadlineExceeded, "Remote Support V3 control acknowledgement timed out."));
                }
                if (completed == publisher)
                {
                    await publisher.ConfigureAwait(false);
                    throw new RpcException(new(StatusCode.Unavailable, "Remote Support V3 inventory publisher ended."));
                }
                if (!await pendingRead.ConfigureAwait(false))
                    throw new RpcException(new(StatusCode.Unavailable, "Remote Support V3 control disconnected."));
                pendingRead = null;

                if (view is not null && view.Completion.IsCompleted)
                {
                    var finished = view;
                    view = null;
                    await FinishViewAsync(finished, presence).ConfigureAwait(false);
                }

                var command = call.ResponseStream.Current;
                switch (command.PayloadCase)
                {
                    case RemoteSupportV3GatewayControl.PayloadOneofCase.Accepted when command.Accepted:
                        retry.Acknowledged();
                        if (!admitted) log($"Remote Support V3 control gateway admitted. connection={presence.ConnectionId:D} epoch={presence.ConnectionEpoch}.");
                        admitted = true;
                        break;
                    case RemoteSupportV3GatewayControl.PayloadOneofCase.Request when view is null:
                        var request = command.Request;
                        view = new(request.SessionId, stopped.Token);
                        view.Completion = RunViewAsync(view, request, presence, accessToken, writer.SendAsync, stopped.Token);
                        break;
                    case RemoteSupportV3GatewayControl.PayloadOneofCase.Media when view?.Id == command.Media.SessionId:
                        if (!view.Grants.Writer.TryWrite(command.Media)) view.Cancel();
                        break;
                    case RemoteSupportV3GatewayControl.PayloadOneofCase.InputOffer when view?.Id == command.InputOffer.SessionId:
                        view.QueueInput(command.InputOffer);
                        break;
                    case RemoteSupportV3GatewayControl.PayloadOneofCase.StopControllerId:
                        view?.StopInput(command.StopControllerId);
                        break;
                    case RemoteSupportV3GatewayControl.PayloadOneofCase.StopSessionId when view?.Id == command.StopSessionId:
                        log($"Remote Support V3 stop requested by gateway. session={view.Id} epoch={presence.ConnectionEpoch}.");
                        view.Cancel();
                        // Give an immediately queued request a chance to reuse the helper slot,
                        // while leaving control messages free to progress if cleanup stalls.
                        await Task.WhenAny(view.Completion, Task.Delay(TimeSpan.FromSeconds(2), stopped.Token)).ConfigureAwait(false);
                        break;
                    case RemoteSupportV3GatewayControl.PayloadOneofCase.Request:
                        log($"Remote Support V3 previous view is still active or cleaning up. session={view?.Id} epoch={presence.ConnectionEpoch}.");
                        await ReportAsync(command.Request.SessionId, RemoteSupportV3AgentStage.TargetUnavailable,
                            writer.SendAsync, stopped.Token).ConfigureAwait(false);
                        break;
                }
            }
        }
        finally
        {
            await stopped.CancelAsync().ConfigureAwait(false);
            try
            {
                await Task.WhenAll(
                    ObserveStoppedAsync(publisher, stopped.Token),
                    ObserveStoppedAsync(pendingRead ?? Task.CompletedTask, stopped.Token),
                    ObserveStoppedAsync(view?.Completion ?? Task.CompletedTask, stopped.Token)).ConfigureAwait(false);
            }
            finally { view?.Dispose(); }
        }
    }

    private async Task FinishViewAsync(ActiveView view, GatewayPresenceSession presence)
    {
        try { await view.Completion.ConfigureAwait(false); }
        catch (OperationCanceledException) when (view.Token.IsCancellationRequested)
        {
            log($"Remote Support V3 view cancellation complete. session={view.Id} epoch={presence.ConnectionEpoch}.");
        }
        finally
        {
            if (view.Completion.Exception?.GetBaseException() is { } error)
                log($"Remote Support V3 view task fault escaped cleanup. session={view.Id} connection={presence.ConnectionId:D} epoch={presence.ConnectionEpoch} failure={error.GetType().Name}.");
            view.Dispose();
        }
    }

    private async Task ObserveStoppedAsync(Task task, CancellationToken ct)
    {
        try { await task.ConfigureAwait(false); }
        catch (Exception exception) when (ct.IsCancellationRequested &&
            (exception is OperationCanceledException || GatewayReconnectPolicy.IsRecoverable(exception)))
        {
            log($"Remote Support V3 connection task ended ({exception.GetType().Name}).");
        }
    }

    private async Task PublishInventoryAsync(Func<RemoteSupportV3AgentControl, CancellationToken, Task> send,
        GatewayPresenceSession presence, CancellationToken ct)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(5));
        var firstPublication = true;
        do
        {
            var targets = _targets.Enumerate();
            var before = Volatile.Read(ref _inventory);
            var generation = targets.SequenceEqual(before.Targets) && before.Generation > 0
                ? before.Generation : checked(before.Generation + 1);
            var current = new RemoteSupportV3WindowsInventory { Generation = generation, Targets = { targets } };
            Volatile.Write(ref _inventory, current);
            await send(new() { Inventory = current }, ct).ConfigureAwait(false);
            if (firstPublication || generation != before.Generation)
                log($"Remote Support V3 inventory sent. connection={presence.ConnectionId:D} epoch={presence.ConnectionEpoch} generation={generation} eligibleSessions={targets.Count}.");
            firstPublication = false;
        } while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false));
    }

    private async Task RunViewAsync(ActiveView view, RemoteSupportV3ConsentRequest request,
        GatewayPresenceSession presence, string accessToken, Func<RemoteSupportV3AgentControl, CancellationToken, Task> send,
        CancellationToken controlToken)
    {
        var ct = view.Token;
        if (Interlocked.CompareExchange(ref _helperInUse, 1, 0) != 0)
        {
            await ReportAsync(view.Id, RemoteSupportV3AgentStage.TargetUnavailable, send, ct).ConfigureAwait(false);
            return;
        }

        var confirmed = false;
        try
        {
            var inventory = Volatile.Read(ref _inventory);
            if (request.Target is not { } target || request.InventoryGeneration != inventory.Generation ||
                !inventory.Targets.Contains(target) || !Guid.TryParseExact(view.Id, "D", out var id) || id == Guid.Empty ||
                request.LifetimeSeconds is 0 or > 1800 || request.ConsentTimeoutSeconds is 0 or > 1800 ||
                request.ConsentTimeoutSeconds > request.LifetimeSeconds)
            {
                await ReportAsync(view.Id, RemoteSupportV3AgentStage.TargetUnavailable, send, ct).ConfigureAwait(false);
                return;
            }

            var requestStarted = Stopwatch.GetTimestamp();
            view.SetDeadline(TimeSpan.FromSeconds(request.LifetimeSeconds));
            using var consent = CancellationTokenSource.CreateLinkedTokenSource(ct);
            consent.CancelAfter(TimeSpan.FromSeconds(request.ConsentTimeoutSeconds));

            var pipeName = WindowsSupportViewPipe.NamePrefix + Guid.NewGuid().ToString("N");
            using var image = WindowsSupportPackage.OpenVerified(executable, out var readiness);
            if (image is null)
            {
                log($"Remote Support V3 helper launch rejected. readiness={readiness}.");
                await ReportAsync(view.Id, RemoteSupportV3AgentStage.TargetUnavailable, send, ct).ConfigureAwait(false);
                return;
            }
            consent.Token.ThrowIfCancellationRequested();

            using var targetToken = _targets.OpenMatchingToken(target, out var logonSid);
            if (targetToken is null || logonSid is null)
            {
                await ReportAsync(view.Id, RemoteSupportV3AgentStage.TargetUnavailable, send, ct).ConfigureAwait(false);
                return;
            }
            using var pipe = WindowsSupportProcess.CreatePipe(pipeName, logonSid);
            using var helper = WindowsSupportProcess.Launch(executable, targetToken, pipeName);
            image.Dispose();
            await pipe.WaitForConnectionAsync(consent.Token).ConfigureAwait(false);
            using var current = _targets.OpenMatchingToken(target, out _);
            if (current is null || !helper.IsExpectedPeer(pipe, target.SessionId))
                throw new IOException("The pipe peer is not the launched helper for the approved logon.");

            var spentSeconds = (int)Math.Ceiling(Stopwatch.GetElapsedTime(requestStarted).TotalSeconds);
            var consentSeconds = (int)request.ConsentTimeoutSeconds - spentSeconds;
            var lifetimeSeconds = (int)request.LifetimeSeconds - spentSeconds;
            if (consentSeconds <= 0) return;
            await WindowsSupportViewPipe.WriteRequestAsync(pipe, new(target.SessionId, target.Label, request.OperatorName,
                request.Organization, request.Reason, consentSeconds, lifetimeSeconds, request.InputAvailable), consent.Token).ConfigureAwait(false);
            var reply = new byte[1];
            await pipe.ReadExactlyAsync(reply, consent.Token).ConfigureAwait(false);
            if (reply[0] != (byte)LocalViewReply.Allowed)
            {
                await ReportAsync(view.Id, reply[0] == (byte)LocalViewReply.Denied
                    ? RemoteSupportV3AgentStage.DenyView : RemoteSupportV3AgentStage.TargetUnavailable, send, ct)
                    .ConfigureAwait(false);
                return;
            }

            consent.Token.ThrowIfCancellationRequested();
            await ReportAsync(view.Id, RemoteSupportV3AgentStage.AllowView, send, ct).ConfigureAwait(false);
            await ReportAsync(view.Id, RemoteSupportV3AgentStage.Ready, send, ct).ConfigureAwait(false);
            confirmed = true;
            var stage = await RunApprovedViewAsync(view, helper, pipe, pipeName, logonSid, target, presence, accessToken).ConfigureAwait(false);
            if (stage == RemoteSupportV3AgentStage.Stop)
            {
                log($"Remote Support V3 stopped locally. session={view.Id} epoch={presence.ConnectionEpoch}.");
                await ReportAsync(view.Id, stage, send, controlToken).ConfigureAwait(false);
                log($"Remote Support V3 local Stop report sent. session={view.Id} connection={presence.ConnectionId:D} epoch={presence.ConnectionEpoch}.");
            }
            else if (!ct.IsCancellationRequested)
                await ReportAsync(view.Id, stage, send, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
        catch (Exception exception) when (exception is OperationCanceledException or IOException or RpcException or
            System.ComponentModel.Win32Exception or UnauthorizedAccessException or TimeoutException)
        {
            log($"Remote Support V3 view ended. session={view.Id} epoch={presence.ConnectionEpoch} failure={exception.GetType().Name}.");
            if (!ct.IsCancellationRequested)
            {
                try
                {
                    await ReportAsync(view.Id, confirmed ? RemoteSupportV3AgentStage.CaptureFailed : RemoteSupportV3AgentStage.TargetUnavailable,
                        send, ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    log($"Remote Support V3 failure report superseded by stop. session={view.Id} epoch={presence.ConnectionEpoch}.");
                }
            }
        }
        finally { Volatile.Write(ref _helperInUse, 0); }
    }

    private async Task<RemoteSupportV3AgentStage> RunApprovedViewAsync(ActiveView view, WindowsSupportProcess helper,
        Stream pipe, string pipeName, System.Security.Principal.SecurityIdentifier logonSid,
        RemoteSupportV3WindowsTarget target, GatewayPresenceSession presence, string accessToken)
    {
        using var viewing = CancellationTokenSource.CreateLinkedTokenSource(view.Token);
        var exited = helper.Process.WaitForExitAsync(viewing.Token);
        var routes = RunMediaRoutesAsync(view, presence, accessToken, pipe, TargetIsCurrent, viewing.Token);
        var targetWatch = WatchTargetAsync(TargetIsCurrent, viewing.Token);
        var input = RunControlOffersAsync(view, helper, pipeName, logonSid, target, presence, accessToken, viewing.Token);
        var trigger = "cancellation";
        try
        {
            var completed = await Task.WhenAny(exited, routes, targetWatch).ConfigureAwait(false);
            trigger = completed == exited ? "helper_exit" : completed == routes ? "media_route_end" : "target_check_end";
            await completed.ConfigureAwait(false);
        }
        catch (IOException exception) when (!viewing.IsCancellationRequested)
        {
            // The local Stop can close the pipe just before its exit is observed.
            log($"Remote Support V3 capture pipe ended ({exception.GetType().Name}); checking helper exit. session={view.Id} epoch={presence.ConnectionEpoch}.");
            if (!helper.Process.HasExited)
                await exited.WaitAsync(TimeSpan.FromSeconds(1), viewing.Token).ConfigureAwait(false);
            if (helper.Process.ExitCode != WindowsSupportViewPipe.LocalStopExitCode)
                throw;
        }
        finally
        {
            log($"Remote Support V3 approved view cleanup started. session={view.Id} epoch={presence.ConnectionEpoch} trigger={trigger}.");
            await viewing.CancelAsync().ConfigureAwait(false);
            await Task.WhenAll(ObserveStoppedAsync(exited, viewing.Token), ObserveStoppedAsync(routes, viewing.Token),
                ObserveStoppedAsync(targetWatch, viewing.Token), ObserveStoppedAsync(input, viewing.Token)).ConfigureAwait(false);
            log($"Remote Support V3 approved view tasks stopped. session={view.Id} epoch={presence.ConnectionEpoch}.");
        }

        var exitCode = helper.Process.HasExited ? helper.Process.ExitCode : (int?)null;
        log($"Remote Support V3 helper outcome. session={view.Id} epoch={presence.ConnectionEpoch} exitCode={exitCode?.ToString() ?? "running"}.");
        return exitCode == WindowsSupportViewPipe.LocalStopExitCode
            ? RemoteSupportV3AgentStage.Stop : RemoteSupportV3AgentStage.CaptureFailed;

        bool TargetIsCurrent()
        {
            using var token = _targets.OpenMatchingToken(target, out _);
            return token is not null;
        }
    }

    private async Task RunMediaRoutesAsync(ActiveView view, GatewayPresenceSession presence, string accessToken, Stream pipe,
        Func<bool> targetIsCurrent, CancellationToken ct)
    {
        var previousEpoch = 0L;
        await foreach (var grant in view.Grants.Reader.ReadAllAsync(ct).ConfigureAwait(false))
        {
            if (grant.RouteEpoch <= previousEpoch)
                throw new IOException("The Remote Support route grant is stale.");
            previousEpoch = grant.RouteEpoch;
            view.BeginMediaRoute(grant.RouteEpoch);

            try
            {
                await RemoteSupportV3MediaClient.RunAsync(endpoint, presence, accessToken, grant, pipe, targetIsCurrent, ct)
                    .ConfigureAwait(false);
            }
            catch (RpcException exception) when (!ct.IsCancellationRequested && GatewayReconnectPolicy.IsRecoverable(exception))
            {
                // The relay may replace the route without replacing the native
                // consent or helper. Only the next authenticated grant may use it.
                log($"Remote Support V3 media route retired ({exception.StatusCode}).");
            }
            finally { view.EndMediaRoute(); }
        }
    }

    private static async Task WatchTargetAsync(Func<bool> targetIsCurrent, CancellationToken ct)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(5));
        while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
        {
            if (!targetIsCurrent()) throw new IOException("The exact target is no longer active.");
        }
    }

    internal static RemoteSupportV3Presence ToHello(GatewayPresenceSession presence) => new()
    {
        Version = RemoteSupportV3Protocol.Version,
        ConnectionId = presence.ConnectionId.ToString("D"),
        ConnectionEpoch = presence.ConnectionEpoch,
        ForegroundInput = true,
        AdaptiveCapture = true
    };

    internal static Metadata RpcHeaders(GatewayPresenceSession presence, string accessToken) =>
        new() { { "Authorization", $"Bearer {presence.GetAccessToken(accessToken)}" } };

    private static Task ReportAsync(string id, RemoteSupportV3AgentStage stage,
        Func<RemoteSupportV3AgentControl, CancellationToken, Task> send, CancellationToken ct) =>
        send(new() { Status = new() { SessionId = id, Stage = stage } }, ct);

    private sealed partial class ActiveView(string id, CancellationToken ct) : IDisposable
    {
        private readonly CancellationTokenSource _stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        public string Id { get; } = id;
        public CancellationToken Token => _stop.Token;
        public Channel<RemoteSupportV3MediaGrant> Grants { get; } = Channel.CreateBounded<RemoteSupportV3MediaGrant>(
            new BoundedChannelOptions(1) { SingleReader = true, SingleWriter = true });
        public Task Completion { get; set; } = Task.CompletedTask;
        public void SetDeadline(TimeSpan deadline) => _stop.CancelAfter(deadline);
        public void Cancel() => _stop.Cancel();
        public void Dispose()
        {
            Grants.Writer.TryComplete();
            CompleteInputOffers();
            _stop.Dispose();
        }
    }
}
