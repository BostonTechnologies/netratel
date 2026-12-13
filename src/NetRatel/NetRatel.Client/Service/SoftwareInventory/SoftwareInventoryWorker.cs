using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using NetRatel.Client.Service.Gateway;
using NetRatel.Shared.Contracts.SoftwareInventory;

namespace NetRatel.Client.Service.SoftwareInventory;

/// <summary>Presence-scoped poller with an installation-local atomic outbox. Delete only after matching acknowledgement.</summary>
public sealed class SoftwareInventoryWorker(HttpClient http, string stateDirectory, Action<string> log,
    ISoftwareInventoryCollector? collector = null, TimeSpan? pollingInterval = null, TimeProvider? clock = null)
{
    private readonly ISoftwareInventoryCollector _collector = collector ?? (OperatingSystem.IsWindows()
        ? new WindowsSoftwareInventoryCollector() : OperatingSystem.IsLinux() ? new LinuxSoftwareInventoryCollector() : new UnsupportedSoftwareInventoryCollector());
    private static readonly Lazy<SoftwareInventoryJsonContext> OutboxMetadata = new(
        () => new(new JsonSerializerOptions(SoftwareInventoryWire.JsonOptions)));
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private RetryWindow? _retryWindow;

    public async Task RunAsync(GatewayPresenceSession session, string accessToken, CancellationToken ct)
    {
        var directory = Path.Combine(stateDirectory, "software-inventory", session.TenantId + "-" + session.AgentId.ToString("N"));
        Directory.CreateDirectory(directory);
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var path = Path.Combine(directory, "pending.json");
        var previousRetry = Volatile.Read(ref _retryWindow);
        if (previousRetry is not null && (previousRetry.TenantId != session.TenantId || previousRetry.AgentId != session.AgentId))
            previousRetry = null;
        var consecutiveFailures = previousRetry?.Failures ?? 0;
        var startup = TimeSpan.FromSeconds(Random.Shared.Next(31));
        if (previousRetry is not null)
        {
            var remaining = previousRetry.Delay - _clock.GetElapsedTime(previousRetry.Started);
            if (remaining > startup) startup = remaining;
        }
        if (!await DelayAsync(pollingInterval ?? startup, ct).ConfigureAwait(false)) return;
        while (!ct.IsCancellationRequested)
        {
            var retry = false;
            TimeSpan? retryAfter = null;
            var pollIn = TimeSpan.FromSeconds(300);
            try
            {
                if (File.Exists(path))
                {
                    var info = new FileInfo(path);
                    if (info.Length > 128 * 1024 * 1024) throw new InvalidDataException("Inventory outbox exceeds its limit.");
                    var queued = JsonSerializer.Deserialize(await File.ReadAllTextAsync(path, ct).ConfigureAwait(false), OutboxMetadata.Value.PendingInventory)
                        ?? throw new InvalidDataException("Invalid inventory outbox.");
                    var acknowledged = true;
                    foreach (var chunk in queued.Chunks)
                    {
                        using var request = Request("/api/v2/agent/software-inventory/chunks", chunk);
                        using var response = await SendAsync(request).ConfigureAwait(false);
                        retryAfter = RetryAfter(response, _clock.GetUtcNow());
                        if (response.StatusCode == HttpStatusCode.Conflict)
                        {
                            var rejected = await response.Content.ReadFromJsonAsync(SoftwareInventoryJsonContext.Default.SoftwareChunkAcknowledgement, cancellationToken: ct).ConfigureAwait(false);
                            if (rejected is { Accepted: false, Status: "StaleCollection" or "UnknownCollection" } &&
                                rejected.CollectionId == chunk.CollectionId && rejected.Index == chunk.Index)
                            { log("A superseded or expired software scan was retired."); break; }
                        }
                        response.EnsureSuccessStatusCode();
                        var ack = await response.Content.ReadFromJsonAsync(SoftwareInventoryJsonContext.Default.SoftwareChunkAcknowledgement, cancellationToken: ct).ConfigureAwait(false);
                        if (ack is null || !ack.Accepted || ack.CollectionId != chunk.CollectionId || ack.Index != chunk.Index)
                        { acknowledged = false; retry = true; break; }
                    }
                    if (acknowledged)
                    {
                        File.Delete(path);
                        consecutiveFailures = 0;
                        Volatile.Write(ref _retryWindow, null);
                        continue;
                    }
                }
                else
                {
                    session.ConsumeSoftwareInventorySignal();
                    using var request = Request("/api/v2/agent/software-inventory/work", null);
                    using var response = await SendAsync(request).ConfigureAwait(false);
                    retryAfter = RetryAfter(response, _clock.GetUtcNow());
                    response.EnsureSuccessStatusCode();
                    var work = await response.Content.ReadFromJsonAsync(SoftwareInventoryJsonContext.Default.SoftwareScanWork, cancellationToken: ct).ConfigureAwait(false);
                    if (work is null) throw new InvalidDataException("Empty inventory work response.");
                    pollIn = NextPoll(work, _clock.GetUtcNow());
                    if (work.CollectionId is { } id)
                    {
                        SoftwareCollection collection;
                        using (var collectionTimeout = CancellationTokenSource.CreateLinkedTokenSource(ct))
                        {
                            collectionTimeout.CancelAfter(TimeSpan.FromMinutes(2));
                            try { collection = await _collector.CollectAsync(collectionTimeout.Token).ConfigureAwait(false); }
                            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                            {
                                collection = new([], false, OperatingSystem.IsWindows() ? "windows" : OperatingSystem.IsLinux() ? "linux" : "unsupported", ["collection_timeout"]);
                                log("Software inventory collection reached its deadline; reporting a failed attempt without replacing the last complete snapshot.");
                            }
                        }
                        var queued = new PendingInventory(SoftwareInventoryWire.Encode(id, collection, DateTimeOffset.UtcNow));
                        var temporary = path + ".tmp";
                        await using (var stream = new FileStream(temporary, FileMode.Create, FileAccess.Write, FileShare.None, 8192,
                            FileOptions.Asynchronous | FileOptions.WriteThrough))
                        {
                            if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(temporary, UnixFileMode.UserRead | UnixFileMode.UserWrite);
                            await JsonSerializer.SerializeAsync(stream, queued, OutboxMetadata.Value.PendingInventory, ct).ConfigureAwait(false);
                            await stream.FlushAsync(ct).ConfigureAwait(false);
                            stream.Flush(true);
                        }
                        File.Move(temporary, path, true);
                        consecutiveFailures = 0;
                        Volatile.Write(ref _retryWindow, null);
                        continue;
                    }
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
            catch (Exception error) when (error is HttpRequestException or IOException or JsonException or ArgumentException or OperationCanceledException)
            {
                retry = true;
                if (consecutiveFailures is 0 or 3)
                    log("Software inventory delivery is pending (" + error.GetType().Name + ").");
            }
            consecutiveFailures = retry ? Math.Min(6, consecutiveFailures + 1) : 0;
            var delay = retry ? Backoff(consecutiveFailures, retryAfter) : pollIn;
            if (retry)
            {
                Volatile.Write(ref _retryWindow,
                    new(session.TenantId, session.AgentId, _clock.GetTimestamp(), delay, consecutiveFailures));
                if (!await DelayAsync(pollingInterval ?? delay, ct).ConfigureAwait(false)) return;
            }
            else
            {
                Volatile.Write(ref _retryWindow, null);
                try { await session.WaitForSoftwareInventoryWorkAsync(pollingInterval ?? delay, _clock, ct).ConfigureAwait(false); }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
            }
        }

        async Task<HttpResponseMessage> SendAsync(HttpRequestMessage message)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(30));
            return await http.SendAsync(message, HttpCompletionOption.ResponseContentRead, timeout.Token).ConfigureAwait(false);
        }

        HttpRequestMessage Request(string route, SoftwareChunkUpload? upload)
        {
            var message = new HttpRequestMessage(HttpMethod.Post, route);
            message.Headers.Authorization = new AuthenticationHeaderValue("Bearer", session.GetAccessToken(accessToken));
            if (upload is not null) message.Content = JsonContent.Create(upload, SoftwareInventoryJsonContext.Default.SoftwareChunkUpload);
            return message;
        }
    }

    private async Task<bool> DelayAsync(TimeSpan delay, CancellationToken ct)
    {
        try
        {
            await Task.Delay(delay, _clock, ct).ConfigureAwait(false);
            return true;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { return false; }
    }

    private static TimeSpan NextPoll(SoftwareScanWork work, DateTimeOffset now)
    {
        var advised = Math.Clamp(work.NextPollAfterSeconds ?? 240, 60, 300);
        var untilDue = (work.NextDueUtc - now)?.TotalSeconds ?? advised;
        var seconds = Math.Clamp(Math.Min(untilDue, advised), 60, 300);
        // Use positive jitter near a due time and spread a full idle interval below the cap.
        var floor = Math.Min(seconds, 270);
        return TimeSpan.FromSeconds(floor + Random.Shared.NextDouble() * Math.Min(30, 300 - floor));
    }

    private static TimeSpan? RetryAfter(HttpResponseMessage response, DateTimeOffset now)
    {
        if (response.StatusCode is not (HttpStatusCode.TooManyRequests or HttpStatusCode.ServiceUnavailable)) return null;
        var header = response.Headers.RetryAfter;
        return header?.Delta ?? header?.Date - now;
    }

    private static TimeSpan Backoff(int consecutiveFailures, TimeSpan? retryAfter)
    {
        var exponential = Math.Min(270, 5 * Math.Pow(2, consecutiveFailures - 1));
        var requested = Math.Clamp(retryAfter?.TotalSeconds ?? 0, 0, 300);
        var floor = Math.Max(exponential, requested);
        return TimeSpan.FromSeconds(floor + Random.Shared.NextDouble() * Math.Min(floor / 3, 300 - floor));
    }

    private sealed record RetryWindow(int TenantId, Guid AgentId, long Started, TimeSpan Delay, int Failures);

    public sealed record PendingInventory(IReadOnlyList<SoftwareChunkUpload> Chunks);
}
