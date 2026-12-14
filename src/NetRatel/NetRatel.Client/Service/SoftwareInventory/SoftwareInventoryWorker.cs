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
    ISoftwareInventoryCollector? collector = null, TimeSpan? pollingInterval = null)
{
    private readonly ISoftwareInventoryCollector _collector = collector ?? (OperatingSystem.IsWindows()
        ? new WindowsSoftwareInventoryCollector() : OperatingSystem.IsLinux() ? new LinuxSoftwareInventoryCollector() : new UnsupportedSoftwareInventoryCollector());
    private static readonly Lazy<SoftwareInventoryJsonContext> OutboxMetadata = new(
        () => new(new JsonSerializerOptions(SoftwareInventoryWire.JsonOptions)));

    public async Task RunAsync(GatewayPresenceSession session, string accessToken, CancellationToken ct)
    {
        var directory = Path.Combine(stateDirectory, "software-inventory", session.TenantId + "-" + session.AgentId.ToString("N"));
        Directory.CreateDirectory(directory);
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var path = Path.Combine(directory, "pending.json");
        var failures = 0;
        TimeSpan? retryAfter;
        if (pollingInterval is null)
            await Task.Delay(Random.Shared.Next(300, 8000), ct).ConfigureAwait(false);
        while (!ct.IsCancellationRequested)
        {
            Exception? deliveryFailure = null;
            var idleSeconds = 120;
            retryAfter = null;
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
                        { acknowledged = false; deliveryFailure = new InvalidDataException("Invalid inventory receipt."); break; }
                    }
                    if (acknowledged)
                    {
                        File.Delete(path);
                        failures = 0;
                        session.Diagnostics.Recovered(session, "software-inventory", log);
                        continue;
                    }
                }
                else
                {
                    using var request = Request("/api/v2/agent/software-inventory/work", null);
                    using var response = await SendAsync(request).ConfigureAwait(false);
                    response.EnsureSuccessStatusCode();
                    var work = await response.Content.ReadFromJsonAsync(SoftwareInventoryJsonContext.Default.SoftwareScanWork, cancellationToken: ct).ConfigureAwait(false);
                    idleSeconds = Math.Clamp(work?.PollAfterSeconds ?? 120, 5, 300);
                    if (work is not null) session.Diagnostics.Recovered(session, "software-inventory", log);
                    if (work?.CollectionId is { } id)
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
                        continue;
                    }
                }
            }
            catch (Exception error) when (GatewayFailure.IsOwnerCancellation(error, ct)) { return; }
            catch (Exception error) when (error is HttpRequestException or IOException or JsonException or ArgumentException or OperationCanceledException)
            {
                deliveryFailure = error;
            }
            if (deliveryFailure is not null)
            {
                failures = Math.Min(7, failures + 1);
                var seconds = Math.Max(retryAfter?.TotalSeconds ?? 0, Math.Min(300, 2 << failures));
                var delay = pollingInterval ?? TimeSpan.FromSeconds(Math.Min(86400, seconds) + Random.Shared.NextDouble() * 4);
                session.Diagnostics.Failed(session, "software-inventory", deliveryFailure, ct.IsCancellationRequested ? null : delay, log);
                if (ct.IsCancellationRequested) return;
                await Task.Delay(delay, ct).ConfigureAwait(false);
            }
            else if (pollingInterval is { } interval)
                await Task.Delay(interval, ct).ConfigureAwait(false);
            else
            {
                failures = 0;
                await session.WaitForInventoryAsync(TimeSpan.FromSeconds(idleSeconds * (0.8 + Random.Shared.NextDouble() * .2)), ct).ConfigureAwait(false);
            }
        }

        async Task<HttpResponseMessage> SendAsync(HttpRequestMessage message)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(30));
            HttpResponseMessage response;
            try
            {
                response = await http.SendAsync(message, HttpCompletionOption.ResponseContentRead, timeout.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException error) when (error.InnerException is HttpRequestException)
            {
                // HttpClient can wrap an independent transport failure when shutdown races delivery.
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(error.InnerException).Throw();
                throw;
            }
            catch (OperationCanceledException error) when (ct.IsCancellationRequested && error.CancellationToken == timeout.Token)
            {
                throw new OperationCanceledException(ct);
            }
            var retryHeader = response.Headers.RetryAfter;
            retryAfter = retryHeader?.Delta ?? (retryHeader?.Date - DateTimeOffset.UtcNow);
            return response;
        }

        HttpRequestMessage Request(string route, SoftwareChunkUpload? upload)
        {
            var message = new HttpRequestMessage(HttpMethod.Post, route);
            message.Headers.Authorization = new AuthenticationHeaderValue("Bearer", session.GetAccessToken(accessToken));
            if (upload is not null) message.Content = JsonContent.Create(upload, SoftwareInventoryJsonContext.Default.SoftwareChunkUpload);
            return message;
        }
    }

    public sealed record PendingInventory(IReadOnlyList<SoftwareChunkUpload> Chunks);
}
