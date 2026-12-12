using NetRatel.Shared.Contracts.RemoteSupport;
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
        var started = clock.GetTimestamp();
        try
        {
            Deadline(row, lifetime);
            if (!await access.CurrentAsync(row, login, edge, true, lifetime.Token)) return;
            socket = await http.WebSockets.AcceptWebSocketAsync(new WebSocketAcceptContext
            {
                SubProtocol = "netratel.windows.v1", KeepAliveInterval = TimeSpan.FromSeconds(10),
                KeepAliveTimeout = TimeSpan.FromSeconds(10)
            });
            var displayed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            monitor = MonitorAsync(row, key, login, owner, edge, lifetime, displayed.Task);
            outcome = await RunProviderAsync(socket, row, login, edge, displayed, lifetime.Token);
        }
        catch (Exception error) when (!ct.IsCancellationRequested)
        {
            outcome = error switch
            {
                ExecutionAccountException or SecretProviderException => "profile_unavailable",
                _ when edge.Token.IsCancellationRequested => "tunnel_unavailable",
                _ when lifetime.IsCancellationRequested => "lease_lost",
                OperationCanceledException => "startup_timeout",
                WebSocketException => "transport_interrupted",
                EndOfStreamException => "disconnected",
                _ => "gateway_unavailable"
            };
            log.LogInformation("Windows session {SessionId} failed ({FailureType}).", row.Id, error.GetType().Name);
        }
        finally
        {
            await lifetime.CancelAsync();
            if (monitor is not null && await monitor is { } reason) outcome = reason;
            if (ct.IsCancellationRequested) outcome = "transport_interrupted";
            else if (edge.Token.IsCancellationRequested) outcome = "tunnel_unavailable";
            else if (row.ExpiresAtUtc <= clock.GetUtcNow()) outcome = "session_expired";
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
        }
    }

    private async Task<string> RunProviderAsync(WebSocket socket, RemoteSupportSessionRecord row, RemoteSupportV3Login login,
        RemoteSupportV3ControlEdge edge, TaskCompletionSource displayed, CancellationToken ct)
    {
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(ct);
        using var startup = CancellationTokenSource.CreateLinkedTokenSource(ct);
        startup.CancelAfter(TimeSpan.FromSeconds(30));
        var credentials = await GuacamoleSession.ReadLoginAsync(socket, row.V3WindowsProfileId.HasValue, startup.Token);
        if (row.V3WindowsProfileId is { } id)
        {
            await using var scope = scopes.CreateAsyncScope();
            var accounts = scope.ServiceProvider.GetRequiredService<ExecutionAccountService>();
            var resolved = await accounts.ResolveWindowsAsync(login.Principal, edge.Client, id,
                row.V3WindowsMappingRevision!.Value, startup.Token);
            credentials.Username = resolved.Username;
            credentials.Password = resolved.Password;
            credentials.Domain = resolved.Domain;
        }
        if (!await access.CurrentAsync(row, login, edge, true, startup.Token)) return "authorization_revoked";

        using var guacd = new TcpClient(AddressFamily.InterNetwork) { NoDelay = true };
        await guacd.ConnectAsync(IPAddress.Loopback, BrowserRdpHost.Port, startup.Token);
        using var stream = guacd.GetStream();
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start(1);
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        using var reader = await GuacamoleSession.ConnectAsync(stream, port, edge.ListenerPin!, credentials, startup.Token);
        using var client = await listener.AcceptTcpClientAsync(startup.Token);
        listener.Stop();
        client.NoDelay = true;
        using var rdp = client.GetStream();
        var attached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var relay = tunnels.RelayAsync(edge, row.Id, rdp, rdp, lifetime.Token, _ =>
        {
            attached.TrySetResult();
            log.LogInformation("Windows session {SessionId} Client tunnel ready.", row.Id);
            return Task.CompletedTask;
        });
        var input = GuacamoleSession.InputAsync(socket, stream, lifetime.Token);
        var output = GuacamoleSession.DisplayAsync(reader, socket, () =>
        {
            log.LogInformation("Windows session {SessionId} first provider image.", row.Id);
            displayed.TrySetResult();
            return Task.CompletedTask;
        }, lifetime.Token);
        try
        {
            var first = await Task.WhenAny(input, output, relay);
            // The RDP stream can close just before guacd reports an NLA rejection.
            if (first == relay && !ct.IsCancellationRequested)
            {
                client.Close();
                await Task.WhenAny(output, Task.Delay(TimeSpan.FromSeconds(1), ct));
            }
            ct.ThrowIfCancellationRequested();
            var result = first == relay && !attached.Task.IsCompleted ? "tunnel_unavailable" :
                output.IsCompletedSuccessfully ? await output :
                first == relay || output.Exception?.GetBaseException() is WebSocketException ? "transport_interrupted" :
                first == output ? "provider_failure" :
                socket.State == WebSocketState.CloseReceived ? "disconnected" : "transport_interrupted";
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
            await lifetime.CancelAsync();
            // Wait for all pending readers/writers before disposing the underlying streams.
            try { await Task.WhenAll(input, output, relay); }
            catch (Exception error) { log.LogDebug("RDP streams stopped ({FailureType}).", error.GetType().Name); }
        }
    }

    private async Task<string?> MonitorAsync(RemoteSupportSessionRecord row, RemoteSupportSessionKey key, RemoteSupportV3Login login,
        Guid owner, RemoteSupportV3ControlEdge edge, CancellationTokenSource lifetime, Task displayed)
    {
        try
        {
            using var timer = new PeriodicTimer(TimeSpan.FromSeconds(3), clock);
            while (await timer.WaitForNextTickAsync(lifetime.Token))
            {
                if (!await access.CurrentAsync(row, login, edge, false, lifetime.Token)) return "authorization_revoked";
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
