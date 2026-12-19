using NetRatel.Shared.Contracts.RemoteSupport;
using System.Text;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using Microsoft.EntityFrameworkCore;
using NetRatel.API.Services.Secrets;
using NetRatel.Application.RemoteSupport;
using NetRatel.Application.Secrets;
using NetRatel.Infrastructure.Persistence;

namespace NetRatel.API.Services.RemoteSupport;

internal sealed class WindowsDesktopRelay(IServiceScopeFactory scopes, RemoteSupportV3RdpTunnels tunnels,
    WindowsAccess access, TimeProvider clock, ILogger<WindowsDesktopRelay> log)
{
    public async Task RunAsync(HttpContext http, RemoteSupportSessionKey key, RemoteSupportV3Login login,
        RemoteSupportV3ControlEdge edge, CancellationToken ct)
    {
        var started = clock.GetTimestamp();
        void Stage(string stage)
        {
            var elapsed = clock.GetElapsedTime(started).TotalMilliseconds;
            RemoteSupportV3Diagnostics.WindowsStage.Record(elapsed, new KeyValuePair<string, object?>("stage", stage));
            log.LogInformation("Windows session {SessionId} reached {Stage} after {ElapsedMs} ms.", key.RemoteSupportSessionId, stage, (long)elapsed);
        }
        Stage("initial_attempt");
        var owner = Guid.NewGuid();
        var row = await ChangeAsync(key, login, owner, "claim", ct);
        if (row is null)
        {
            http.Response.StatusCode = StatusCodes.Status403Forbidden;
            return;
        }

        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(ct, edge.Token);
        var outcome = "authorization_revoked";
        WebSocket? socket = null;
        Task<string?>? monitor = null;
        Stage("admitted");
        try
        {
            Deadline(row, lifetime);
            if (await access.FailureAsync(row, login, edge, true, lifetime.Token) is { } blocked)
            {
                outcome = blocked;
                return;
            }
            Stage("authorized");
            socket = await http.WebSockets.AcceptWebSocketAsync(new WebSocketAcceptContext
            {
                SubProtocol = "netratel.windows.v1", KeepAliveInterval = TimeSpan.FromSeconds(10),
                KeepAliveTimeout = TimeSpan.FromSeconds(10)
            });
            var displayed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var extensions = new WindowsDesktopStreams(clock, async token =>
            {
                if (!await access.PasteAsync(login, edge, token) || !await access.CurrentAsync(row, login, edge, false, token) ||
                    await ChangeAsync(key, login, owner, "renew", token) is null)
                    throw new GuacamoleSession.ProviderException("authorization_revoked");
            }, code => log.LogInformation("Windows sign-in session {SessionId} extension {Outcome}.", row.Id, code),
            async token =>
            {
                if (!await access.MicrophoneAsync(login, edge, token) ||
                    !await access.CurrentAsync(row, login, edge, false, token) ||
                    await ChangeAsync(key, login, owner, "renew", token) is null)
                    throw new GuacamoleSession.ProviderException("authorization_revoked");
            });
            monitor = MonitorAsync(row, key, login, owner, edge, lifetime, displayed.Task, extensions);
            Stage("viewer_attached");
            outcome = await RunProviderAsync(socket, row, login, edge, displayed, key, owner, Stage, lifetime.Token, extensions);
            if (displayed.Task.IsCompleted && outcome == "transport_interrupted") Stage("established_interruption");
        }
        catch (Exception error)
        {
            outcome = error switch
            {
                GuacamoleSession.ProviderException provider => provider.Code,
                ExecutionAccountException { StatusCode: 403 } => "authorization_revoked",
                ExecutionAccountException => "profile_unavailable",
                SecretProviderException => "secret_provider_unavailable",
                RemoteSupportV3RdpTunnels.UnclaimedOfferException => "tunnel_attach_timeout",
                Grpc.Core.RpcException => "tunnel_unavailable",
                _ when ct.IsCancellationRequested => "transport_interrupted",
                _ when edge.Token.IsCancellationRequested => "tunnel_unavailable",
                _ when lifetime.IsCancellationRequested => "lease_lost",
                OperationCanceledException => "startup_timeout",
                WebSocketException => socket is null ? "viewer_unavailable" : "transport_interrupted",
                EndOfStreamException => "disconnected",
                _ => "gateway_unavailable"
            };
            log.LogInformation("Windows session {SessionId} failed ({FailureType}).", row.Id, error.GetType().Name);
        }
        finally
        {
            await lifetime.CancelAsync();
            var monitored = monitor is null ? null : await monitor;
            if (WindowsAccessFailure.IsSecondary(outcome))
            {
                if (monitored is not null) outcome = monitored;
                else if (row.ExpiresAtUtc <= clock.GetUtcNow()) outcome = "session_expired";
                else if (edge.Token.IsCancellationRequested) outcome = "tunnel_unavailable";
                else if (ct.IsCancellationRequested) outcome = "transport_interrupted";
            }
            RemoteSupportV3Diagnostics.WindowsDuration.Record(clock.GetElapsedTime(started).TotalSeconds,
                new KeyValuePair<string, object?>("outcome", outcome));
            log.LogInformation("Windows session {SessionId} ended {Outcome} after {ElapsedMs} ms.",
                row.Id, outcome, (long)clock.GetElapsedTime(started).TotalMilliseconds);
            using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(1));
            try
            {
                if (socket is { State: WebSocketState.Open or WebSocketState.CloseReceived })
                    await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, outcome, cleanup.Token);
            }
            catch (Exception error) when (error is WebSocketException or OperationCanceledException)
            {
                log.LogDebug("Managed desktop socket closed during cleanup.");
            }
            finally { socket?.Dispose(); }
            // A stalled browser close must not spend the database cleanup budget.
            using var release = new CancellationTokenSource(TimeSpan.FromSeconds(4));
            await ChangeAsync(key, login, owner, outcome, release.Token);
            Stage("cleanup");
        }
    }

    private async Task<string> RunProviderAsync(WebSocket socket, RemoteSupportSessionRecord row, RemoteSupportV3Login login,
        RemoteSupportV3ControlEdge edge, TaskCompletionSource displayed, RemoteSupportSessionKey key, Guid owner,
        Action<string> stage, CancellationToken ct, WindowsDesktopStreams extensions)
    {
        using var startup = CancellationTokenSource.CreateLinkedTokenSource(ct);
        startup.CancelAfter(TimeSpan.FromSeconds(30));
        var credentials = await GuacamoleSession.ReadLoginAsync(socket, row.V3WindowsProfileId.HasValue, startup.Token);
        async Task FenceAsync(CancellationToken token)
        {
            if (await access.FailureAsync(row, login, edge, true, token) is { } blocked)
                throw new GuacamoleSession.ProviderException(blocked);
            if (await ChangeAsync(key, login, owner, "renew", token) is null)
                throw new GuacamoleSession.ProviderException("lease_lost");
        }
        async Task ReportAsync(string state, CancellationToken token)
        {
            stage(state);
            await socket.SendAsync(Encoding.UTF8.GetBytes(GuacamoleSession.Encode("nr-state", state)),
                WebSocketMessageType.Text, true, token);
        }
        var waitingForTunnel = true;
        try
        {
            await FenceAsync(startup.Token);
            stage("tunnel_requested");
            using var tunnel = await tunnels.OpenForDesktopAsync(edge, row.Id, FenceAsync,
                token => ReportAsync("retrying", token), startup.Token);
            waitingForTunnel = false;
            await ReportAsync("tunnel_ready", startup.Token);
            if (row.V3WindowsProfileId is { } id)
            {
                await using var scope = scopes.CreateAsyncScope();
                var accounts = scope.ServiceProvider.GetRequiredService<ExecutionAccountService>();
                var resolved = await accounts.ResolveWindowsAsync(login.Principal, edge.Client, id,
                    row.V3WindowsMappingRevision!.Value, startup.Token);
                credentials.Username = resolved.Username;
                credentials.Password = resolved.Password;
                credentials.Domain = resolved.Domain;
                stage("profile_resolved");
            }
            await FenceAsync(startup.Token);
            if (tunnel.Disconnected.IsCancellationRequested) return "tunnel_unavailable";

            using var guacd = new TcpClient(AddressFamily.InterNetwork) { NoDelay = true };
            await guacd.ConnectAsync(IPAddress.Loopback, BrowserRdpHost.Port, startup.Token);
            using var stream = guacd.GetStream();
            using var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start(1);
            var port = ((IPEndPoint)listener.LocalEndpoint).Port;
            stage("provider_handshake");
            extensions.Paste = credentials.Paste && await access.PasteAsync(login, edge, startup.Token);
            extensions.Microphone = credentials.Microphone && await access.MicrophoneAsync(login, edge, startup.Token);
            using var reader = await GuacamoleSession.ConnectAsync(stream, port, edge.ListenerPin!, credentials,
                startup.Token, () => stage("provider_submission"), extensions);
            if (extensions.Paste) await ReportAsync("paste_enabled", startup.Token);
            if (credentials.Microphone)
                await ReportAsync(extensions.Microphone ? "mic_redirected" : "mic_unavailable", startup.Token);
            await ReportAsync("provider_attached", startup.Token);
            return await StreamDesktopAsync(socket, listener, stream, reader, tunnel, displayed, stage, startup.Token, ct, extensions);
        }
        catch (IOException error) when (error is not GuacamoleSession.ProviderException && error is not RemoteSupportV3RdpTunnels.UnclaimedOfferException)
        {
            return waitingForTunnel ? "tunnel_unavailable" : "provider_failure";
        }
        finally { credentials.Username = credentials.Password = credentials.Domain = null; }
    }

    private async Task<string> StreamDesktopAsync(WebSocket socket, TcpListener listener, Stream stream, StreamReader reader,
        RemoteSupportV3RdpTunnels.ReadyTunnel tunnel, TaskCompletionSource displayed, Action<string> stage,
        CancellationToken startup, CancellationToken ct, WindowsDesktopStreams extensions)
    {
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var output = GuacamoleSession.DisplayAsync(reader, socket, () =>
        {
            stage("first_display");
            displayed.TrySetResult();
            return Task.CompletedTask;
        }, lifetime.Token, extensions);
        using var pending = CancellationTokenSource.CreateLinkedTokenSource(startup);
        var accept = listener.AcceptTcpClientAsync(pending.Token).AsTask();
        TcpClient? client = null;
        Task input = Task.CompletedTask, relay = Task.CompletedTask;
        try
        {
            // Some providers return ready then reject setup without ever opening the loopback stream.
            if (await Task.WhenAny(output, accept) == output)
                return output.IsCompletedSuccessfully ? await output : "provider_failure";
            client = await accept;
            listener.Stop();
            client.NoDelay = true;
            var rdp = client.GetStream();
            relay = tunnel.RelayAsync(rdp, rdp, lifetime.Token);
            input = GuacamoleSession.InputAsync(socket, stream, lifetime.Token, extensions);
            stage("desktop_negotiation");
            var first = await WaitForStreamEndAsync(input, output, relay, displayed.Task, startup);
            var timedOut = first is null && !ct.IsCancellationRequested;
            // Termination can surface on any of the three streams first. Allow a bounded
            // drain for a trailing provider status before cancelling the other readers.
            if (input.Exception?.GetBaseException() is GuacamoleSession.ProviderException { Code: "authorization_revoked" })
                return "authorization_revoked";
            if (!timedOut && !output.IsCompleted && !ct.IsCancellationRequested)
            {
                if (first == relay) client.Close();
                await Task.WhenAny(output, Task.Delay(TimeSpan.FromSeconds(1), ct));
            }
            var result = timedOut && !output.IsCompleted ? "first_display_timeout" :
                SelectOutcome(output, first == relay, socket.State, displayed.Task.IsCompleted);
            // Cancelling the pending input read aborts the socket, so send the reason first.
            if (socket.State == WebSocketState.Open)
            {
                using var close = CancellationTokenSource.CreateLinkedTokenSource(ct);
                close.CancelAfter(TimeSpan.FromSeconds(1));
                try { await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, result, close.Token); }
                catch (Exception error) when (error is WebSocketException or OperationCanceledException)
                {
                    log.LogDebug("Managed Remote Access viewer closed before receiving the outcome.");
                }
            }
            return result;
        }
        finally
        {
            await pending.CancelAsync();
            await lifetime.CancelAsync();
            // Wait for all pending readers/writers before disposing the underlying streams.
            try { await Task.WhenAll(input, output, relay, accept); }
            catch (Exception error) { log.LogDebug("RDP streams stopped ({FailureType}).", error.GetType().Name); }
            if (accept.IsCompletedSuccessfully) (await accept).Dispose();
        }
    }

    // Keep the existing setup budget through the first desktop update. Once it arrives,
    // only stream termination or the session lifetime should end the desktop.
    internal static async Task<Task?> WaitForStreamEndAsync(Task input, Task output, Task relay, Task displayed,
        CancellationToken startup)
    {
        var ended = Task.WhenAny(input, output, relay);
        try { await Task.WhenAny(ended, displayed).WaitAsync(startup); }
        catch (OperationCanceledException) when (startup.IsCancellationRequested)
        {
            if (!ended.IsCompleted && !displayed.IsCompleted) return null;
        }
        return await ended;
    }

    internal static string SelectOutcome(Task<string> output, bool relayFirst, WebSocketState state, bool displayed)
    {
        if (output.IsCompletedSuccessfully && output.Result != "disconnected")
            return output.Result switch
            {
                // guacd can report upstream unavailability both at startup and when
                // an established RDP stream is lost. A desktop proves setup succeeded.
                "rdp_unavailable" when displayed => "transport_interrupted",
                "transport_interrupted" when !displayed => "handshake_interrupted",
                _ => output.Result
            };
        if (state == WebSocketState.CloseReceived) return "disconnected";
        if (output.IsCompletedSuccessfully && displayed) return "disconnected";
        if (displayed) return "transport_interrupted";
        if (output.Exception?.GetBaseException() is WebSocketException) return "viewer_unavailable";
        return relayFirst ? "tunnel_unavailable" : "provider_failure";
    }

    private async Task<string?> MonitorAsync(RemoteSupportSessionRecord row, RemoteSupportSessionKey key, RemoteSupportV3Login login,
        Guid owner, RemoteSupportV3ControlEdge edge, CancellationTokenSource lifetime, Task displayed, WindowsDesktopStreams extensions)
    {
        try
        {
            using var timer = new PeriodicTimer(TimeSpan.FromSeconds(3), clock);
            while (await timer.WaitForNextTickAsync(lifetime.Token))
            {
                if (await access.FailureAsync(row, login, edge, false, lifetime.Token) is { } blocked) return blocked;
                if (extensions.Paste && !await access.PasteAsync(login, edge, lifetime.Token)) return "authorization_revoked";
                if (extensions.Microphone && (!extensions.MicrophoneCurrent() ||
                    !await access.MicrophoneAsync(login, edge, lifetime.Token))) return "authorization_revoked";
                var operation = displayed.IsCompleted && row.State == "Connecting" ? "connected" : "renew";
                var next = await ChangeAsync(key, login, owner, operation, lifetime.Token);
                if (next is null) return "lease_lost";
                row = next;
                Deadline(row, lifetime);
            }
            return null;
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { return null; }
        catch (Exception error)
        {
            log.LogWarning("Windows session {SessionId} lease failed ({FailureType}).", row.Id, error.GetType().Name);
            return "lease_lost";
        }
        finally { await lifetime.CancelAsync(); }
    }

    private void Deadline(RemoteSupportSessionRecord row, CancellationTokenSource lifetime)
    {
        var now = clock.GetUtcNow();
        var expires = row.ExpiresAtUtc < row.V3RouteExpiresAtUtc ? row.ExpiresAtUtc : row.V3RouteExpiresAtUtc;
        lifetime.CancelAfter(TimeSpan.FromMilliseconds(Math.Clamp((expires!.Value - now).TotalMilliseconds, 0, 10000)));
    }

    private async Task<RemoteSupportSessionRecord?> ChangeAsync(RemoteSupportSessionKey key, RemoteSupportV3Login login,
        Guid owner, string action, CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<OrchestratorDbContext>();
        return await RemoteSupportLifecycleStore.ChangeWindowsAsync(db, key, login.Operator, owner, action, ct);
    }
}
