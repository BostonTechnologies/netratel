using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.Versioning;
using System.Security.Principal;
using System.Threading;
using System.Threading.Tasks;
using Grpc.Core;
using Grpc.Net.Client;
using NetRatel.AgentGateway.Contracts.V1;
using NetRatel.Client.Service.Gateway;
using NetRatel.Shared.Contracts.RemoteSupport;

namespace NetRatel.Client.Service.RemoteSupport.V3;

[SupportedOSPlatform("windows")]
internal sealed class RemoteSupportV3Client(Uri endpoint, string executable, string publisherSha256, Action<string> log)
{
    private readonly WindowsSupportTarget _targets = new();
    private RemoteSupportV3WindowsInventory _inventory = new();
    private int _helperInUse;

    public static RemoteSupportV3Client? Create(string? gateway, string? publisherSha256, Action<string> log)
    {
        using var identity = WindowsIdentity.GetCurrent();
        if (!identity.IsSystem || !RemoteSupportV3Protocol.ValidFingerprint(publisherSha256) ||
            !Uri.TryCreate(gateway, UriKind.Absolute, out var endpoint) || endpoint.Scheme != Uri.UriSchemeHttps ||
            Environment.ProcessPath is not { } executable ||
            !string.Equals(Path.GetFileName(executable), "NetRatel.Client.exe", StringComparison.OrdinalIgnoreCase))
        {
            log("Remote Support V3 requires the Windows service, an HTTPS gateway and a configured publisher certificate pin.");
            return null;
        }

        return new(endpoint, executable, publisherSha256!, log);
    }

    public async Task RunForPresenceSessionAsync(GatewayPresenceSession presence, string accessToken, CancellationToken ct)
    {
        if (!await Task.Run(() => WindowsSupportPublisher.IsTrusted(executable, publisherSha256), ct).ConfigureAwait(false))
        {
            log("Remote Support V3 could not verify the installed Client publisher. The view-only gateway remains unavailable.");
            return;
        }

        using var channel = GrpcChannel.ForAddress(endpoint, new GrpcChannelOptions
        {
            MaxReceiveMessageSize = RemoteSupportV3Protocol.MaximumControlBytes,
            MaxSendMessageSize = RemoteSupportV3Protocol.MaximumControlBytes
        });
        using var stopped = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var control = new AgentRemoteSupportV3ControlGateway.AgentRemoteSupportV3ControlGatewayClient(channel);
        using var call = control.Connect(RpcHeaders(presence, accessToken), cancellationToken: stopped.Token);
        using var writer = new SemaphoreSlim(1);
        async Task SendAsync(RemoteSupportV3AgentControl frame, CancellationToken token)
        {
            await writer.WaitAsync(token).ConfigureAwait(false);
            try { await call.RequestStream.WriteAsync(frame, token).ConfigureAwait(false); }
            finally { writer.Release(); }
        }

        await SendAsync(new() { Hello = ToHello(presence) }, stopped.Token).ConfigureAwait(false);
        var publisher = PublishInventoryAsync(SendAsync, stopped.Token);
        ActiveView? view = null;
        try
        {
            while (!stopped.IsCancellationRequested)
            {
                var read = call.ResponseStream.MoveNext(stopped.Token);
                if (await Task.WhenAny(read, publisher).ConfigureAwait(false) == publisher)
                    await publisher.ConfigureAwait(false);
                if (!await read.ConfigureAwait(false))
                    throw new RpcException(new(StatusCode.Unavailable, "Remote Support V3 control disconnected."));

                if (view is not null && view.Completion.IsCompleted)
                {
                    await view.Completion.ConfigureAwait(false);
                    view.Dispose();
                    view = null;
                }

                var command = call.ResponseStream.Current;
                switch (command.PayloadCase)
                {
                    case RemoteSupportV3GatewayControl.PayloadOneofCase.Accepted when command.Accepted:
                        log("Remote Support V3 control gateway admitted.");
                        break;
                    case RemoteSupportV3GatewayControl.PayloadOneofCase.Request when view is null:
                        var request = command.Request;
                        view = new(request.SessionId, stopped.Token);
                        view.Completion = RunViewAsync(view, request, presence, accessToken, SendAsync, stopped.Token);
                        break;
                    case RemoteSupportV3GatewayControl.PayloadOneofCase.Media when view?.Id == command.Media.SessionId:
                        view.Grant.TrySetResult(command.Media);
                        break;
                    case RemoteSupportV3GatewayControl.PayloadOneofCase.StopSessionId when view?.Id == command.StopSessionId:
                        view.Cancel();
                        break;
                    case RemoteSupportV3GatewayControl.PayloadOneofCase.Request:
                        await ReportAsync(command.Request.SessionId, RemoteSupportV3AgentStage.TargetUnavailable,
                            SendAsync, stopped.Token).ConfigureAwait(false);
                        break;
                }
            }
        }
        finally
        {
            await stopped.CancelAsync().ConfigureAwait(false);
            if (view is not null)
            {
                try { await view.Completion.ConfigureAwait(false); }
                finally { view.Dispose(); }
            }
            try { await publisher.ConfigureAwait(false); }
            catch (OperationCanceledException) when (stopped.IsCancellationRequested)
            {
                log("Remote Support V3 inventory stopped with its control connection.");
            }
        }
    }

    private async Task PublishInventoryAsync(Func<RemoteSupportV3AgentControl, CancellationToken, Task> send, CancellationToken ct)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(5));
        do
        {
            var targets = _targets.Enumerate();
            var before = Volatile.Read(ref _inventory);
            var generation = targets.SequenceEqual(before.Targets) && before.Generation > 0
                ? before.Generation : checked(before.Generation + 1);
            var current = new RemoteSupportV3WindowsInventory { Generation = generation, Targets = { targets } };
            Volatile.Write(ref _inventory, current);
            await send(new() { Inventory = current }, ct).ConfigureAwait(false);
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

            view.SetDeadline(TimeSpan.FromSeconds(request.LifetimeSeconds));
            using var consent = CancellationTokenSource.CreateLinkedTokenSource(ct);
            consent.CancelAfter(TimeSpan.FromSeconds(request.ConsentTimeoutSeconds));

            var pipeName = WindowsSupportViewPipe.NamePrefix + Guid.NewGuid().ToString("N");
            using var image = File.Open(executable, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (!await Task.Run(() => WindowsSupportPublisher.IsTrusted(executable, publisherSha256), consent.Token).ConfigureAwait(false))
            {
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

            await WindowsSupportViewPipe.WriteRequestAsync(pipe, new(target.SessionId, target.Label, request.OperatorName,
                request.Organization, request.Reason, (int)request.ConsentTimeoutSeconds, (int)request.LifetimeSeconds), consent.Token)
                .ConfigureAwait(false);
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
            using var viewing = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var exited = helper.Process.WaitForExitAsync(viewing.Token);
            try
            {
                if (await Task.WhenAny(exited, view.Grant.Task).WaitAsync(viewing.Token).ConfigureAwait(false) == view.Grant.Task)
                {
                    var grant = await view.Grant.Task.ConfigureAwait(false);
                    var media = RemoteSupportV3MediaClient.RunAsync(endpoint, presence, accessToken, grant, pipe, () =>
                    {
                        using var token = _targets.OpenMatchingToken(target, out _);
                        return token is not null;
                    }, viewing.Token);
                    var finished = await Task.WhenAny(exited, media).ConfigureAwait(false);
                    if (finished == media)
                    {
                        // The local Stop can close the pipe before the process exit is
                        // observed. Read that exact process' exit code first when possible.
                        if (media.IsFaulted && !helper.Process.HasExited)
                            await exited.WaitAsync(TimeSpan.FromSeconds(1), viewing.Token).ConfigureAwait(false);
                        if (!helper.Process.HasExited)
                            await media.ConfigureAwait(false);
                    }
                    await viewing.CancelAsync().ConfigureAwait(false);
                    try { await media.ConfigureAwait(false); }
                    catch (Exception exception) when (exception is OperationCanceledException or IOException or RpcException)
                    {
                        log($"Remote Support V3 media ended ({exception.GetType().Name}).");
                    }
                }

                if (!ct.IsCancellationRequested && !DidStopLocally(helper))
                    await ReportAsync(view.Id, RemoteSupportV3AgentStage.CaptureFailed, send, ct).ConfigureAwait(false);
            }
            finally
            {
                await viewing.CancelAsync().ConfigureAwait(false);
                try { await exited.ConfigureAwait(false); }
                catch (OperationCanceledException) when (viewing.IsCancellationRequested)
                {
                    log("Remote Support V3 is closing its local helper.");
                }
                if (!controlToken.IsCancellationRequested && DidStopLocally(helper))
                    await ReportAsync(view.Id, RemoteSupportV3AgentStage.Stop, send, controlToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
        catch (Exception exception) when (exception is OperationCanceledException or IOException or RpcException or
            System.ComponentModel.Win32Exception or UnauthorizedAccessException or TimeoutException)
        {
            log($"Remote Support V3 view ended ({exception.GetType().Name}).");
            await ReportAsync(view.Id, confirmed ? RemoteSupportV3AgentStage.CaptureFailed : RemoteSupportV3AgentStage.TargetUnavailable,
                send, ct).ConfigureAwait(false);
        }
        finally { Volatile.Write(ref _helperInUse, 0); }
    }

    private static bool DidStopLocally(WindowsSupportProcess helper) =>
        helper.Process.HasExited && helper.Process.ExitCode == WindowsSupportViewPipe.LocalStopExitCode;

    internal static RemoteSupportV3Presence ToHello(GatewayPresenceSession presence) => new()
    {
        Version = RemoteSupportV3Protocol.Version,
        ConnectionId = presence.ConnectionId.ToString("D"),
        ConnectionEpoch = presence.ConnectionEpoch
    };

    internal static Metadata RpcHeaders(GatewayPresenceSession presence, string accessToken) =>
        new() { { "Authorization", $"Bearer {presence.GetAccessToken(accessToken)}" } };

    private static Task ReportAsync(string id, RemoteSupportV3AgentStage stage,
        Func<RemoteSupportV3AgentControl, CancellationToken, Task> send, CancellationToken ct) =>
        send(new() { Status = new() { SessionId = id, Stage = stage } }, ct);

    private sealed class ActiveView(string id, CancellationToken ct) : IDisposable
    {
        private readonly CancellationTokenSource _stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        public string Id { get; } = id;
        public CancellationToken Token => _stop.Token;
        public TaskCompletionSource<RemoteSupportV3MediaGrant> Grant { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task Completion { get; set; } = Task.CompletedTask;
        public void SetDeadline(TimeSpan deadline) => _stop.CancelAfter(deadline);
        public void Cancel() => _stop.Cancel();
        public void Dispose() => _stop.Dispose();
    }
}
