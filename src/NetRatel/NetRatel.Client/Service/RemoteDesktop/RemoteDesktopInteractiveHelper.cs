using NetRatel.Client.Service.Logging;
using NetRatel.Client.Service.ComputerUse;
using NetRatel.Shared.Contracts.RemoteDesktop;
using NetRatel.Shared.Contracts.ComputerUse;
using System;
using System.Diagnostics;
using System.Collections.Generic;
using System.IO;
using System.IO.Pipes;
using System.Linq;
using System.Reflection;
using System.Runtime.Versioning;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace NetRatel.Client.Service.RemoteDesktop;

internal static class RemoteDesktopInteractiveHelper
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public static async Task RunResidentAsync(CancellationToken ct)
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        await RunResidentWindowsAsync(ct).ConfigureAwait(false);
    }

    [SupportedOSPlatform("windows")]
    private static async Task RunResidentWindowsAsync(CancellationToken ct)
    {
        // Local mutex names are isolated by Windows logon session. Task Scheduler
        // and HKLM Run must never create competing helpers in the same session.
        using var ownerMutex = new Mutex(initiallyOwned: true, @"Local\NetRatel.RemoteDesktop.UserHelper", out var ownsSession);
        if (!ownsSession)
        {
            LogManager.WriteLog("[RemoteDesktopHelper] Another resident helper already owns this user session; exiting.");
            return;
        }

        LogManager.WriteLog($"[RemoteDesktopHelper] Resident helper starting sessionId={Process.GetCurrentProcess().SessionId} interactive={Environment.UserInteractive}");
        var lastWaitingLog = DateTimeOffset.MinValue;

        while (!ct.IsCancellationRequested)
        {
            try
            {
                if (DateTimeOffset.UtcNow - lastWaitingLog > TimeSpan.FromSeconds(15))
                {
                    lastWaitingLog = DateTimeOffset.UtcNow;
                    LogManager.WriteLog($"[RemoteDesktopHelper] helper_pipe_waiting path={RemoteDesktopUserHelperConstants.FullPipePath}");
                }

                LogManager.WriteLog($"[RemoteDesktopHelper] helper_pipe_connecting path={RemoteDesktopUserHelperConstants.FullPipePath}");
                await using var pipe = new NamedPipeClientStream(
                    ".",
                    RemoteDesktopUserHelperConstants.PipeName,
                    PipeDirection.InOut,
                    PipeOptions.Asynchronous);
                await pipe.ConnectAsync(15000, ct).ConfigureAwait(false);
                LogManager.WriteLog($"[RemoteDesktopHelper] helper_pipe_connected path={RemoteDesktopUserHelperConstants.FullPipePath}");

                if (!ComputerUsePipeSecurity.IsVerifiedService(pipe))
                    throw new IOException("The desktop helper could not verify the installed service peer.");

                var reader = new BoundedHelperPipeReader(pipe);
                await using var writer = new StreamWriter(pipe, new UTF8Encoding(false), bufferSize: 4096, leaveOpen: true) { AutoFlush = true };
                var writerSync = new object();
                using var connectionCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                await WriteMessageAsync(
                    writer,
                    writerSync,
                    new RemoteDesktopPipeMessage(
                        "hello",
                        JsonSerializer.Serialize(new RemoteDesktopHelperHello(
                            Process.GetCurrentProcess().SessionId,
                            Environment.ProcessId,
                            GetHelperVersion(),
                            Environment.UserInteractive,
                            GetUserName()), Json)),
                    ct).ConfigureAwait(false);
                LogManager.WriteLog("[RemoteDesktopHelper] helper_hello_sent");

                var heartbeatTask = Task.Run(() => HeartbeatLoopAsync(writer, writerSync, connectionCts.Token), connectionCts.Token);
                try
                {
                    await RunResidentControlLoopAsync(reader, writer, writerSync, connectionCts.Token).ConfigureAwait(false);
                }
                finally
                {
                    connectionCts.Cancel();
                    try
                    {
                        await heartbeatTask.ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (connectionCts.IsCancellationRequested)
                    {
                        LogManager.WriteLog("[RemoteDesktopHelper] Resident helper heartbeat stopped.");
                    }
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                LogManager.WriteLog($"[RemoteDesktopHelper] Resident helper pipe loop failed: {ex.Message}");
            }

            // Clean server-side disconnects also require a backoff: otherwise two
            // logon helpers can repeatedly displace one another at CPU-bound speed.
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(3), ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return;
            }
        }
    }

    private static async Task HeartbeatLoopAsync(StreamWriter writer, object writerSync, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            await Task.Delay(TimeSpan.FromSeconds(15), ct).ConfigureAwait(false);
            await WriteMessageAsync(writer, writerSync, new RemoteDesktopPipeMessage("heartbeat", null), ct).ConfigureAwait(false);
        }
    }

    [SupportedOSPlatform("windows")]
    private static async Task RunResidentControlLoopAsync(
        BoundedHelperPipeReader reader,
        StreamWriter writer,
        object writerSync,
        CancellationToken ct)
    {
        await using var computerUseHost = ComputerUseInteractiveHost.Create(trustedService: true, static () => false);
        List<Task> computerUseTasks = [];

        try
        {
            while (!ct.IsCancellationRequested)
            {
                var line = await reader.ReadAsync(BoundedHelperPipeReader.MaximumMessageBytes,
                    Timeout.InfiniteTimeSpan, ct).ConfigureAwait(false);
                if (line is null)
                {
                    return;
                }

                var message = DeserializeMessage(line);
                if (message is null)
                {
                    continue;
                }

                if (message.Kind == ComputerUsePipeKinds.Request && message.PayloadJson is { } requestJson &&
                    requestJson.Length <= ComputerUseContract.MaximumRequestBytes)
                {
                    try
                    {
                        var request = JsonSerializer.Deserialize<ComputerUsePipeRequest>(requestJson, ComputerUseContract.JsonOptions);
                        if (request?.Command is null || request.Options is null) continue;
                        // Register synchronously in pipe order before scheduling so cancellation/revoke also fences queued work.
                        var registration = computerUseHost.RegisterOperation(request.Command.OperationId);
                        computerUseTasks.RemoveAll(task => task.IsCompleted);
                        computerUseTasks.Add(Task.Run(() => HandleComputerUseRequestAsync(computerUseHost, request, registration, writer, writerSync, ct), CancellationToken.None));
                    }
                    catch (JsonException exception) { ComputerUseDiagnostics.Record("invalid_helper_request", exception); }
                    continue;
                }
                if (message.Kind == ComputerUsePipeKinds.Cancel && Guid.TryParse(message.StreamId, out var cancelledOperation))
                {
                    computerUseHost.Cancel(cancelledOperation);
                    continue;
                }
                if (message.Kind == ComputerUsePipeKinds.Revoke)
                {
                    await computerUseHost.RevokeAllAsync().ConfigureAwait(false);
                    await WriteMessageAsync(writer, writerSync, new RemoteDesktopPipeMessage(ComputerUsePipeKinds.Revoked, null, message.StreamId), ct).ConfigureAwait(false);
                    continue;
                }

            }
        }
        finally
        {
            await computerUseHost.RevokeAllAsync().ConfigureAwait(false);
            await Task.WhenAll(computerUseTasks).ConfigureAwait(false);
        }
    }

    private static async Task HandleComputerUseRequestAsync(ComputerUseInteractiveHost host, ComputerUsePipeRequest request, ComputerUseInteractiveHost.RegisteredOperation registration, StreamWriter writer, object writerSync, CancellationToken ct)
    {
        try
        {
            var result = await host.ExecuteRegisteredAsync(request, registration, ct).ConfigureAwait(false);
            var resultJson = JsonSerializer.Serialize(result, ComputerUseContract.JsonOptions);
            if (Encoding.UTF8.GetByteCount(resultJson) > ComputerUseContract.MaximumResponseBytes)
                resultJson = JsonSerializer.Serialize(new ComputerUseResult(ComputerUseContract.Version, request.Command.OperationId,
                    request.Command.SessionId, ComputerUseStatuses.Failed, "provider_result_too_large", Provider: request.Command.Provider,
                    MayHaveApplied: result.MayHaveApplied), ComputerUseContract.JsonOptions);
            await WriteMessageAsync(writer, writerSync, new RemoteDesktopPipeMessage(ComputerUsePipeKinds.Result, resultJson, request.Command.OperationId.ToString("D")), ct).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is JsonException or IOException or OperationCanceledException or ObjectDisposedException)
        {
            // A disconnected service has no recipient; the host lifetime disposes its scoped provider.
            ComputerUseDiagnostics.Record("helper_response_unavailable", exception);
        }
    }

    private static RemoteDesktopPipeMessage? DeserializeMessage(string? line)
    {
        if (string.IsNullOrWhiteSpace(line))
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize<RemoteDesktopPipeMessage>(line, Json);
        }
        catch
        {
            return null;
        }
    }

    private static Task WriteMessageAsync(StreamWriter writer, object writerSync, RemoteDesktopPipeMessage message, CancellationToken ct)
    {
        var line = JsonSerializer.Serialize(message, Json);
        lock (writerSync)
        {
            writer.WriteLine(line);
            writer.Flush();
        }

        return Task.CompletedTask;
    }

    internal static string GetHelperVersion()
    {
        var assembly = Assembly.GetEntryAssembly() ?? typeof(RemoteDesktopInteractiveHelper).Assembly;
        return assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
            ?? assembly.GetName().Version?.ToString()
            ?? "Unknown";
    }

    private static string GetUserName()
    {
        var domain = Environment.UserDomainName;
        var user = Environment.UserName;
        if (string.IsNullOrWhiteSpace(domain))
        {
            return string.IsNullOrWhiteSpace(user) ? "unknown" : user;
        }

        return $"{domain}\\{user}";
    }
}

internal sealed record RemoteDesktopPipeMessage(string Kind, string? PayloadJson, string? StreamId = null);

internal sealed record RemoteDesktopHelperHello(
    int SessionId,
    int ProcessId,
    string Version,
    bool UserInteractive,
    string User);
