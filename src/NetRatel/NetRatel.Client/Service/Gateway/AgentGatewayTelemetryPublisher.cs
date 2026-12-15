using Google.Protobuf.WellKnownTypes;
using Grpc.Core;
using Grpc.Net.Client;
using NetRatel.AgentGateway.Contracts.V1;
using NetRatel.Shared.Contracts.FileSystem;
using NetRatel.Shared.Contracts.Services;
using NetRatel.Client.Service.Services;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

namespace NetRatel.Client.Service.Gateway;

/// <summary>
/// Publishes telemetry through the authoritative V2 gateway stream.
/// This publisher has no SpacetimeDB dependency.
/// </summary>
public sealed class AgentGatewayTelemetryPublisher(
    GatewayClientOptions options,
    string agentVersion,
    Action<string> log,
    TimeProvider? timeProvider = null,
    IServiceInventoryCollector? serviceInventoryCollector = null,
    Func<Uri, GrpcChannel>? channelFactory = null)
{
    private static readonly TimeSpan ResponseTimeout = TimeSpan.FromSeconds(30);
    private readonly TimeProvider _timeProvider = timeProvider ?? TimeProvider.System;

    public async Task RunForPresenceSessionAsync(
        GatewayPresenceSession session,
        string accessToken,
        CancellationToken stoppingToken)
    {
        if (!Uri.TryCreate(options.Endpoint, UriKind.Absolute, out var endpoint) || endpoint.Scheme != Uri.UriSchemeHttps)
        {
            log("Telemetry gateway is disabled because Gateway:Endpoint is not an absolute HTTPS URL.");
            return;
        }

        var collector = new GatewayTelemetrySnapshotCollector(agentVersion, log, _timeProvider);
        using var services = new ServiceCollectionCoordinator(serviceInventoryCollector ?? ServiceInventoryCollectorFactory.Create(_timeProvider), _timeProvider);
        var sequenceCursor = new PresenceTelemetrySequenceCursor();
        var retry = new GatewayReconnectPolicy(_timeProvider, Random.Shared.NextDouble, TimeSpan.FromSeconds(120));

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                retry.BeginAttempt();
                await RunV2StreamAsync(endpoint, session, accessToken, collector, services, sequenceCursor, retry, stoppingToken).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is RpcException or HttpRequestException or IOException or TimeoutException or OperationCanceledException)
            {
                if (GatewayFailure.IsOwnerCancellation(exception, stoppingToken)) break;
                var delay = retry.FailureDelay();
                var unconfirmed = sequenceCursor.AbandonUnconfirmed();
                session.Diagnostics.Failed(session, "telemetry", exception, stoppingToken.IsCancellationRequested ? null : delay, log, unconfirmed);
                if (stoppingToken.IsCancellationRequested) break;
                await Task.Delay(delay, _timeProvider, stoppingToken).ConfigureAwait(false);
            }
        }
    }

    internal static string FailureReason(Exception exception) =>
        EvidenceFailureReason(exception) ?? exception switch
        {
            RpcException { StatusCode: StatusCode.DataLoss, Status.Detail: "Telemetry gateway returned an invalid acknowledgement." } =>
                "invalid acknowledgement",
            RpcException { Status.Detail: "The monitoring input was rejected by its durable evidence fence." } => "monitoring evidence rejected",
            RpcException { Status.Detail: "The services chunk was rejected by its projection fence." } => "service projection rejected",
            TimeoutException => "response timeout",
            OperationCanceledException => "independent cancellation",
            _ => "stream interrupted"
        };

    internal static string? EvidenceFailureReason(Exception error)
    {
        if (error is not RpcException rpc) return null;
        var value = rpc.Trailers.FirstOrDefault(entry => entry.Key == "netratel-evidence-reason" && !entry.IsBinary)?.Value;
        return value switch
        {
            "stale_owner" or "stale_registration" or "stale_sequence" or "registration_capacity" or "capacity" or
                "cancelled" or "dependency_cancelled" or "actor_timeout" or "persistence_unavailable" or
                "invalid_input" or "mismatched_receipt" => $"monitoring evidence rejected ({value})",
            _ => null
        };
    }

    private async Task RunV2StreamAsync(Uri endpoint, GatewayPresenceSession session, string accessToken, GatewayTelemetrySnapshotCollector collector, ServiceCollectionCoordinator services, PresenceTelemetrySequenceCursor sequenceCursor, GatewayReconnectPolicy retry, CancellationToken stoppingToken)
    {
        using var streamCancellation = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        var streamToken = streamCancellation.Token;
        services.BeginStream();
        using var channel = channelFactory?.Invoke(endpoint) ?? GrpcChannel.ForAddress(endpoint);
        var client = new global::NetRatel.AgentGateway.Contracts.V1.AgentTelemetryGatewayV2.AgentTelemetryGatewayV2Client(channel);
        using var call = client.Connect(new Metadata { { "Authorization", $"Bearer {session.GetAccessToken(accessToken)}" } }, cancellationToken: streamToken);
        var accepted = new TaskCompletionSource<TelemetryConnectAccepted>(TaskCreationOptions.RunContinuationsAsynchronously);
        var policies = System.Threading.Channels.Channel.CreateBounded<TelemetrySamplingPolicy>(new System.Threading.Channels.BoundedChannelOptions(1)
        {
            FullMode = System.Threading.Channels.BoundedChannelFullMode.DropOldest,
            SingleReader = true,
            SingleWriter = true,
            AllowSynchronousContinuations = false
        });
        var ackGate = new object();
        var servicePolicyGate = new object();
        ServiceWatchPolicy? latestServicePolicy = null;
        var servicePolicies = System.Threading.Channels.Channel.CreateBounded<byte>(new System.Threading.Channels.BoundedChannelOptions(1)
        {
            FullMode = System.Threading.Channels.BoundedChannelFullMode.DropOldest,
            SingleReader = true,
            SingleWriter = true,
            AllowSynchronousContinuations = false
        });
        TaskCompletionSource<ulong>? pendingAcknowledgement = null;
        Exception? readerFailure = null;
        var reader = Task.Run(async () =>
        {
            try
            {
                while (await call.ResponseStream.MoveNext(streamToken).ConfigureAwait(false))
                {
                    var frame = call.ResponseStream.Current;
                    switch (frame.PayloadCase)
                    {
                        case GatewayTelemetryFrame.PayloadOneofCase.Accepted:
                            accepted.TrySetResult(frame.Accepted);
                            break;
                        case GatewayTelemetryFrame.PayloadOneofCase.SnapshotAccepted:
                            lock (ackGate)
                            {
                                pendingAcknowledgement?.TrySetResult(frame.SnapshotAccepted.AcceptedSequence);
                            }
                            break;
                        case GatewayTelemetryFrame.PayloadOneofCase.TelemetrySamplingPolicy:
                            policies.Writer.TryWrite(frame.TelemetrySamplingPolicy);
                            break;
                        case GatewayTelemetryFrame.PayloadOneofCase.ServiceWatchPolicy:
                            lock (servicePolicyGate)
                            {
                                var incoming = frame.ServiceWatchPolicy;
                                // Match server coalescing: an ordinary renewal must not erase a selected refresh
                                // while the publisher is waiting for metrics or inventory ACK credit.
                                if (string.IsNullOrEmpty(incoming.RefreshRequestId) &&
                                    latestServicePolicy is { RefreshRequestId.Length: > 0 } pending)
                                {
                                    incoming = incoming.Clone();
                                    incoming.RefreshRequestId = pending.RefreshRequestId;
                                }
                                latestServicePolicy = incoming;
                            }
                            servicePolicies.Writer.TryWrite(0);
                            break;
                    }
                }
                accepted.TrySetException(new RpcException(new Status(StatusCode.Unavailable, "Telemetry gateway closed before admission.")));
                lock (ackGate) pendingAcknowledgement?.TrySetException(new RpcException(new Status(StatusCode.Unavailable, "Telemetry gateway closed before acknowledgement.")));
            }
            catch (Exception exception) when (GatewayFailure.IsOwnerCancellation(exception, streamToken))
            {
                accepted.TrySetCanceled(streamToken);
                lock (ackGate) pendingAcknowledgement?.TrySetCanceled(streamToken);
            }
            catch (Exception exception)
            {
                // Between samples there is no pending ACK to carry the actual RPC failure.
                Volatile.Write(ref readerFailure, exception);
                accepted.TrySetException(exception);
                lock (ackGate) pendingAcknowledgement?.TrySetException(exception);
            }
            finally
            {
                policies.Writer.TryComplete();
                servicePolicies.Writer.TryComplete();
            }
        }, CancellationToken.None);
        try
        {
            await call.RequestStream.WriteAsync(new AgentTelemetryFrame
            {
                ProtocolVersion = options.ProtocolVersion,
                TenantId = session.TenantId,
                ClientId = session.AgentId.ToString("D"),
                ConnectionEpoch = session.ConnectionEpoch,
                ConnectionId = session.ConnectionId.ToString("D"),
                Sequence = 0,
                Hello = new AgentTelemetryHello { AgentVersion = agentVersion, Capabilities = { "telemetry-rate-control-v1", ClientServicesLimits.Capability, ClientServicesLimits.RefreshCorrelationCapability } }
            }).ConfigureAwait(false);
            var admission = await accepted.Task.WaitAsync(ResponseTimeout, _timeProvider, streamToken).ConfigureAwait(false);
            if (!GatewayWireProtocol.HasAkkaAuthority(admission.TelemetryAuthority))
            {
                throw new RpcException(new Status(StatusCode.FailedPrecondition, "Telemetry gateway returned an unsupported authority token."));
            }

            var slowInterval = TimeSpan.FromSeconds(Math.Clamp(options.TelemetrySlowIntervalSeconds, 5, 300));
            var servicesEnabled = admission.AcceptedCapabilities.Contains(ClientServicesLimits.Capability);
            var nextSlowSampleAtUtc = DateTimeOffset.MinValue;
            ulong policyRevision = 0;
            var activeFastInterval = BaselineFastInterval();
            var policyExpiresAtUtc = DateTimeOffset.MinValue;
            // This is the only stream writer for metrics and services; both consume the same ACK credit.
            async Task SendAcknowledgedAsync(AgentTelemetryFrame frame)
            {
                var acknowledgement = new TaskCompletionSource<ulong>(TaskCreationOptions.RunContinuationsAsynchronously);
                lock (ackGate) pendingAcknowledgement = acknowledgement;
                await call.RequestStream.WriteAsync(frame).ConfigureAwait(false);
                if (await acknowledgement.Task.WaitAsync(ResponseTimeout, _timeProvider, streamToken).ConfigureAwait(false) != frame.Sequence)
                    throw new RpcException(new Status(StatusCode.DataLoss, "Telemetry gateway returned an invalid acknowledgement."));
                sequenceCursor.Confirm();
                session.Diagnostics.Recovered(session, "telemetry", log);
                retry.Acknowledged();
                lock (ackGate) pendingAcknowledgement = null;
            }
            while (!streamToken.IsCancellationRequested)
            {
                while (policies.Reader.TryRead(out var policy))
                {
                    if (IsValidNewerPolicy(policy, policyRevision))
                    {
                        policyRevision = policy.Revision;
                        activeFastInterval = policy.Interactive
                            ? TimeSpan.FromMilliseconds(ClampInteractiveInterval(policy.FastIntervalMilliseconds))
                            : BaselineFastInterval();
                        slowInterval = TimeSpan.FromSeconds(Math.Clamp((int)Math.Min(policy.SlowIntervalSeconds, 300u), 5, 300));
                        policyExpiresAtUtc = policy.ExpiresAtUtc.ToDateTimeOffset();
                    }
                }
                while (servicePolicies.Reader.TryRead(out _))
                {
                    ServiceWatchPolicy? servicePolicy;
                    lock (servicePolicyGate)
                    {
                        servicePolicy = latestServicePolicy;
                        latestServicePolicy = null;
                    }
                    if (servicePolicy is null) continue;
                    if (!servicesEnabled) continue;
                    if (!TryConvertServicePolicy(servicePolicy, out var converted))
                    {
                        log("Services watch policy rejected: reason=invalid_watch_policy_wire.");
                        continue;
                    }
                    if (!services.ApplyPolicy(converted!, out var rejectionReason))
                    {
                        // Only normalized identifiers and timing metadata are logged, never names or wire payloads.
                        log(FormattableString.Invariant($"Services watch policy rejected: reason={rejectionReason}; refreshRequestId={converted!.RefreshRequestId?.ToString("D") ?? "none"}; revision={converted.Revision}; expiresAtUtc={converted.ExpiresAtUtc:O}; clientUtc={_timeProvider.GetUtcNow():O}; connectionId={session.ConnectionId:D}; connectionEpoch={session.ConnectionEpoch}."));
                    }
                }
                var now = _timeProvider.GetUtcNow();
                if (servicesEnabled) services.StartDueCollection(streamCancellation.Token);
                if (policyExpiresAtUtc <= now) activeFastInterval = BaselineFastInterval();
                var includeSlow = now >= nextSlowSampleAtUtc;
                if (includeSlow) nextSlowSampleAtUtc = now.Add(slowInterval);
                var sequence = sequenceCursor.Next();
                var snapshot = collector.CreateFrame(session, sequence, now, includeSlow, activeFastInterval);
                await SendAcknowledgedAsync(TelemetrySnapshotSerializer.CreateEnvelope(snapshot, session, options.ProtocolVersion)).ConfigureAwait(false);
                if (servicesEnabled && services.TryTakeCompleted(out var collection) && collection is not null)
                {
                    foreach (var chunk in ServiceSnapshotSerializer.CreateChunks(collection, session, options.ProtocolVersion))
                        await SendAcknowledgedAsync(ServiceSnapshotSerializer.CreateEnvelope(chunk, session, options.ProtocolVersion, sequenceCursor.Next())).ConfigureAwait(false);
                }
                if (servicesEnabled) services.StartDueCollection(streamToken);
                using var selectionCancellation = CancellationTokenSource.CreateLinkedTokenSource(streamToken);
                var waitInterval = activeFastInterval;
                if (servicesEnabled && services.DelayUntilNextCollection() is { } serviceDelay && serviceDelay < waitInterval) waitInterval = serviceDelay;
                var wait = Task.Delay(waitInterval, _timeProvider, selectionCancellation.Token);
                var policySignal = policies.Reader.WaitToReadAsync(selectionCancellation.Token).AsTask();
                var servicePolicySignal = servicePolicies.Reader.WaitToReadAsync(selectionCancellation.Token).AsTask();
                var collectionSignal = servicesEnabled ? services.PendingCollection : null;
                var signals = collectionSignal is null
                    ? new Task[] { wait, policySignal, servicePolicySignal }
                    : new Task[] { wait, policySignal, servicePolicySignal, collectionSignal };
                var completed = await Task.WhenAny(signals).ConfigureAwait(false);
                // Stop the losing waits even if the reader has already failed.
                selectionCancellation.Cancel();
                if (Volatile.Read(ref readerFailure) is { } failure)
                    System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(failure);
                // Only the stream can cancel our private timer and policy waits before
                // a winner is selected. Propagate its token, not the nested wait token.
                if (completed != collectionSignal) streamToken.ThrowIfCancellationRequested();
                if (completed == policySignal)
                {
                    if (!await policySignal.ConfigureAwait(false))
                    {
                        throw new RpcException(new Status(StatusCode.Unavailable, "Telemetry gateway closed its policy stream."));
                    }
                    await ObserveSelectionCancellationAsync(wait).ConfigureAwait(false);
                    await ObserveSelectionCancellationAsync(servicePolicySignal).ConfigureAwait(false);
                    continue;
                }
                if (completed == servicePolicySignal || completed == collectionSignal)
                {
                    if (completed == servicePolicySignal && !await servicePolicySignal.ConfigureAwait(false))
                        throw new RpcException(new Status(StatusCode.Unavailable, "Telemetry gateway closed its service policy stream."));
                    await ObserveSelectionCancellationAsync(wait).ConfigureAwait(false);
                    await ObserveSelectionCancellationAsync(policySignal).ConfigureAwait(false);
                    await ObserveSelectionCancellationAsync(servicePolicySignal).ConfigureAwait(false);
                    continue;
                }

                await wait.ConfigureAwait(false);
                await ObserveSelectionCancellationAsync(policySignal).ConfigureAwait(false);
                await ObserveSelectionCancellationAsync(servicePolicySignal).ConfigureAwait(false);
            }
        }
        catch (Exception error) when (stoppingToken.IsCancellationRequested && GatewayFailure.IsOwnerCancellation(error, streamToken))
        {
            throw new OperationCanceledException(stoppingToken);
        }
        finally
        {
            streamCancellation.Cancel();
            call.Dispose();
            try { await reader.ConfigureAwait(false); }
            catch (OperationCanceledException) when (streamToken.IsCancellationRequested)
            {
                log("Telemetry V2 reader stopped after stream cancellation.");
            }
        }
    }

    private TimeSpan BaselineFastInterval() => TimeSpan.FromSeconds(Math.Clamp(options.TelemetryFastIntervalSeconds, 1, 60));
    private sealed class PresenceTelemetrySequenceCursor
    {
        private ulong _sequence;
        // Reserve before writing. An ambiguous write/ACK can consume a number but never reuse it on retry.
        private bool _pending;
        public ulong Next()
        {
            _pending = true;
            return checked(++_sequence);
        }
        public void Confirm() => _pending = false;
        public int AbandonUnconfirmed()
        {
            if (!_pending) return 0;
            _pending = false;
            return 1;
        }
    }
    internal static bool TryConvertServicePolicy(ServiceWatchPolicy policy, out ClientServiceWatchPolicyDto? converted)
    {
        converted = null;
        if (policy.ExpiresAtUtc is null || (!string.IsNullOrEmpty(policy.RefreshRequestId) && !Guid.TryParse(policy.RefreshRequestId, out _))) return false;
        try
        {
            converted = new ClientServiceWatchPolicyDto(policy.Revision, policy.ServiceNames.ToArray(), policy.WatchIntervalSeconds, policy.InventoryIntervalSeconds,
                policy.ExpiresAtUtc.ToDateTimeOffset(), Guid.TryParse(policy.RefreshRequestId, out var refresh) ? refresh : null);
            return true;
        }
        catch (InvalidOperationException) { return false; }
        catch (ArgumentOutOfRangeException) { return false; }
    }
    private int ClampInteractiveInterval(uint value) => Math.Clamp((int)Math.Min(value, int.MaxValue), Math.Max(1000, options.TelemetryMinimumIntervalMilliseconds), 60_000);
    private bool IsValidNewerPolicy(TelemetrySamplingPolicy policy, ulong currentRevision) =>
        policy.Revision > currentRevision && policy.FastIntervalMilliseconds > 0 && policy.SlowIntervalSeconds > 0 &&
        policy.ExpiresAtUtc is not null && policy.ExpiresAtUtc.ToDateTimeOffset() > _timeProvider.GetUtcNow() &&
        policy.ExpiresAtUtc.ToDateTimeOffset() <= _timeProvider.GetUtcNow().AddSeconds(Math.Clamp(options.TelemetryPolicyMaximumLifetimeSeconds, 30, 300));

    private static async Task ObserveSelectionCancellationAsync(Task task)
    {
        try { await task.ConfigureAwait(false); }
        catch (OperationCanceledException)
        {
            System.Diagnostics.Trace.WriteLine("Telemetry scheduler selection was cancelled after its competing wait completed.");
        }
    }
}

internal sealed class GatewayTelemetrySnapshotCollector(string agentVersion, Action<string> log, TimeProvider? timeProvider = null)
{
    private readonly TimeProvider _timeProvider = timeProvider ?? TimeProvider.System;
    private const int MaximumScopesPerFrame = 64;
    private (GatewayCpuSample Sample, CounterReadClock Clock)? _previousCpu;
    private readonly GatewayNetworkCounters _networkCounters = new(timeProvider ?? TimeProvider.System, log);
    private IReadOnlyList<TelemetryDisk> _disks = [];
    private bool _diskInventoryTruncated;
    private TelemetryTransportHealth? _health;

    public TelemetryFrame CreateFrame(
        GatewayPresenceSession session,
        ulong sequence,
        DateTimeOffset observedAtUtc,
        bool includeSlowMetrics, TimeSpan? expectedFastCadence = null)
    {
        if (includeSlowMetrics)
        {
            _disks = SampleDisks();
            // Capture the envelope after genuine slow collection. Every copied disk keeps its own older collection clock.
            observedAtUtc = _timeProvider.GetUtcNow();
            _health = SampleHealth(observedAtUtc);
        }

        var frame = new TelemetryFrame
        {
            ProtocolVersion = "1.0",
            TenantId = session.TenantId,
            ClientId = session.AgentId.ToString("D"),
            ConnectionEpoch = session.ConnectionEpoch,
            ConnectionId = session.ConnectionId.ToString("D"),
            Sequence = sequence,
            ObservedAtUtc = Timestamp.FromDateTimeOffset(observedAtUtc),
            DiskInventoryTruncated = _diskInventoryTruncated,
            TransportHealth = _health
        };

        var windowLimit = CounterReadClock.WindowLimit(expectedFastCadence);
        frame.CpuQuality = SampleCpu(windowLimit, out var cpu);
        frame.Cpu = cpu;

        if (TrySampleMemory(out var memory))
        {
            frame.Memory = memory;
        }

        frame.Disks.AddRange(_disks.Select(disk => disk.Clone()));
        _networkCounters.Sample(frame, MaximumScopesPerFrame, windowLimit);
        return frame;
    }


    private TelemetryMeasurementQuality SampleCpu(int windowLimit, out TelemetryCpu? cpu)
    {
        cpu = null;
        try
        {
            if (!OperatingSystem.IsLinux() && !OperatingSystem.IsWindows()) return TelemetryMeasurementQuality.Unsupported;
            if (!TryReadCpuSample(out var current))
            {
                _previousCpu = null;
                return TelemetryMeasurementQuality.Failed;
            }

            var clock = CounterReadClock.Read(_timeProvider);
            var previous = _previousCpu;
            _previousCpu = (current, clock);
            if (previous is null) return TelemetryMeasurementQuality.WarmUp;
            var window = clock.MeasureFrom(previous.Value.Clock, _timeProvider, out var next, windowLimit);
            if (window is null || !TryCpuUsage(previous.Value.Sample, current, out var usagePercent))
                return TelemetryMeasurementQuality.Reset;

            _previousCpu = (current, next);
            cpu = new TelemetryCpu { UsagePercent = usagePercent, Window = window };
            var loadAverage = ReadLoadAverage();
            if (loadAverage.HasValue)
            {
                cpu.LoadAverage = loadAverage.Value;
            }

            var processCount = TryGetProcessCount();
            if (processCount.HasValue)
            {
                cpu.ProcessCount = processCount.Value;
            }

            return TelemetryMeasurementQuality.Valid;
        }
        catch (Exception exception)
        {
            log($"Telemetry shadow CPU sample failed: {exception.Message}");
            _previousCpu = null;
            cpu = null;
            return TelemetryMeasurementQuality.Failed;
        }
    }

    private static bool TryReadCpuSample(out GatewayCpuSample sample)
    {
        sample = default;
        if (RuntimeInformation.IsOSPlatform(OSPlatform.Linux))
        {
            var first = File.ReadLines("/proc/stat").FirstOrDefault();
            if (string.IsNullOrWhiteSpace(first) || !first.StartsWith("cpu ", StringComparison.Ordinal))
            {
                return false;
            }

            var values = first.Split(' ', StringSplitOptions.RemoveEmptyEntries)
                .Skip(1)
                .Select(static value => ulong.TryParse(value, out var parsed) ? parsed : 0UL)
                .ToArray();
            if (values.Length < 4)
            {
                return false;
            }

            var idle = values[3] + (values.Length > 4 ? values[4] : 0UL);
            sample = new GatewayCpuSample(values.Aggregate(0UL, static (total, value) => total + value), idle);
            return true;
        }

        if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows) || !GetSystemTimes(out var idleTime, out var kernelTime, out var userTime))
        {
            return false;
        }

        sample = FromWindowsCpuTimes(idleTime, kernelTime, userTime);
        return sample.TotalTicks > 0;
    }

    // GetSystemTimes reports idle as part of kernel time.
    internal static GatewayCpuSample FromWindowsCpuTimes(ulong idle, ulong kernel, ulong user) => new(checked(kernel + user), idle);

    internal static bool TryCpuUsage(GatewayCpuSample previous, GatewayCpuSample current, out double percent)
    {
        percent = 0;
        if (current.TotalTicks <= previous.TotalTicks || current.IdleTicks < previous.IdleTicks) return false;
        var total = current.TotalTicks - previous.TotalTicks;
        var idle = current.IdleTicks - previous.IdleTicks;
        if (idle > total) return false;
        percent = Math.Round((total - idle) * 100d / total, 1);
        return true;
    }

    private bool TrySampleMemory(out TelemetryMemory memory)
    {
        memory = new TelemetryMemory();
        try
        {
            long totalKb;
            long availableKb;
            if (RuntimeInformation.IsOSPlatform(OSPlatform.Linux))
            {
                var values = File.ReadAllLines("/proc/meminfo")
                    .Select(line => line.Split(':', 2))
                    .Where(parts => parts.Length == 2)
                    .ToDictionary(parts => parts[0].Trim(), parts => ParseMemInfoKb(parts[1]), StringComparer.OrdinalIgnoreCase);
                if (!values.TryGetValue("MemTotal", out totalKb))
                {
                    return false;
                }

                availableKb = values.TryGetValue("MemAvailable", out var available)
                    ? available
                    : values.GetValueOrDefault("MemFree");
            }
            else if (TryGetGlobalMemoryStatus(out var memoryStatus))
            {
                totalKb = (long)(memoryStatus.TotalPhys / 1024UL);
                availableKb = (long)(memoryStatus.AvailPhys / 1024UL);
            }
            else
            {
                return false;
            }

            var usedKb = Math.Max(0, totalKb - availableKb);
            memory = new TelemetryMemory
            {
                TotalMb = totalKb / 1024d,
                UsedMb = usedKb / 1024d,
                AvailableMb = availableKb / 1024d,
                UsagePercent = totalKb <= 0 ? 0d : Math.Round((double)usedKb / totalKb * 100d, 1)
            };
            return true;
        }
        catch (Exception exception)
        {
            log($"Telemetry shadow memory sample failed: {exception.Message}");
            return false;
        }
    }

    private IReadOnlyList<TelemetryDisk> SampleDisks()
    {
        var disks = new List<TelemetryDisk>();
        var scopes = new HashSet<string>(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        _diskInventoryTruncated = false;
        IReadOnlyList<ClassifiedLinuxMount>? inventory = null;
        if (OperatingSystem.IsLinux())
        {
            try { inventory = LinuxMountInventory.Read(out _diskInventoryTruncated); }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            { log($"Disk mount classification unavailable: {exception.Message}"); }
        }
        IEnumerable<(DriveInfo Drive, ClassifiedLinuxMount? Mount)> drives;
        try
        {
            drives = inventory is not null ? inventory.Select(mount => (new DriveInfo(mount.Mount.Mount), (ClassifiedLinuxMount?)mount)) :
                DriveInfo.GetDrives().Select(drive => (drive, (ClassifiedLinuxMount?)null));
        }
        catch (Exception exception)
        {
            log($"Telemetry shadow disk enumeration failed: {exception.Message}");
            return disks;
        }
        foreach (var (drive, mount) in drives)
        {
            try
            {
                var scope = NormalizeDiskScope(mount?.Mount.Mount ?? (string.IsNullOrWhiteSpace(drive.Name) ? drive.RootDirectory.FullName : drive.Name));
                if (scope.Length == 0 || scope.Length > 128 || scope.Any(char.IsControl)) { _diskInventoryTruncated = true; continue; }
                if (!scopes.Add(scope)) continue;
                var metadata = mount?.Metadata;
                var disk = new TelemetryDisk { Scope = scope };
                if (metadata is not null)
                    disk.Metadata = new() { FileSystem = metadata.FileSystem, Source = metadata.Source, MountRoot = metadata.MountRoot,
                        CapacityKey = metadata.CapacityKey, ReadOnly = metadata.ReadOnly, DefaultExclusionReason = metadata.DefaultExclusionReason ?? "" };
                if (drive.IsReady && drive.TotalSize > 0)
                {
                    var totalBytes = drive.TotalSize; var freeBytes = drive.AvailableFreeSpace;
                    if (freeBytes < 0 || freeBytes > totalBytes) continue;
                    var totalGb = totalBytes / 1024d / 1024d / 1024d;
                    var freeGb = freeBytes / 1024d / 1024d / 1024d;
                    var usedGb = Math.Max(0, totalGb - freeGb);
                    disk.TotalBytes = checked((ulong)totalBytes); disk.FreeBytes = checked((ulong)freeBytes);
                    disk.TotalGb = Math.Round(totalGb, 1); disk.UsedGb = Math.Round(usedGb, 1);
                    disk.FreeGb = Math.Round(freeGb, 1); disk.UsagePercent = Math.Round(usedGb / totalGb * 100d, 1);
                    disk.CollectionQuality = TelemetryDiskCollectionQuality.Complete;
                }
                else if (metadata?.DefaultExclusionReason is not null)
                    disk.CollectionQuality = TelemetryDiskCollectionQuality.Unsupported;
                else continue;
                // Mint once after an actual inventory/capacity read; copied frames retain this exact proof.
                disk.CollectionId = Guid.NewGuid().ToString("D");
                disk.CollectedAtUtc = Timestamp.FromDateTimeOffset(_timeProvider.GetUtcNow());
                disks.Add(disk);
            }
            catch (Exception exception)
            { _diskInventoryTruncated = true; log($"Telemetry shadow disk sample skipped for '{drive.Name}': {exception.Message}"); }
        }
        var selected = PrioritizeDisks(disks);
        _diskInventoryTruncated |= selected.Count < disks.Count;
        return selected;
    }

    internal static IReadOnlyList<TelemetryDisk> PrioritizeDisks(IEnumerable<TelemetryDisk> disks) =>
        disks.Where(disk => disk.Metadata is null || disk.Metadata.DefaultExclusionReason.Length == 0)
            .OrderBy(disk => disk.Scope, StringComparer.Ordinal)
            .Concat(disks.Where(disk => disk.Metadata is not null && disk.Metadata.DefaultExclusionReason.Length > 0)
                .OrderBy(disk => disk.Scope, StringComparer.Ordinal).Take(16)).Take(MaximumScopesPerFrame).ToArray();

    internal static string NormalizeDiskScope(string? scope)
    {
        return RemoteFilePath.TryNormalize(scope, out var path) ? path : string.Empty;
    }


    private TelemetryTransportHealth SampleHealth(DateTimeOffset observedAtUtc) =>
        new()
        {
            UptimeSeconds = ReadUptimeSeconds(),
            AgentVersion = agentVersion,
            OsVersion = RuntimeInformation.OSDescription,
            LastHeartbeat = Timestamp.FromDateTimeOffset(observedAtUtc)
        };

    private static double? ReadLoadAverage()
    {
        if (!RuntimeInformation.IsOSPlatform(OSPlatform.Linux))
        {
            return null;
        }

        try
        {
            var value = File.ReadAllText("/proc/loadavg").Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
            return double.TryParse(value, CultureInfo.InvariantCulture, out var parsed) ? Math.Round(parsed, 2) : null;
        }
        catch (IOException)
        {
            return null;
        }
    }

    private static int? TryGetProcessCount()
    {
        try
        {
            return Process.GetProcesses().Length;
        }
        catch (InvalidOperationException)
        {
            return null;
        }
    }

    private static long ReadUptimeSeconds()
    {
        try
        {
            if (RuntimeInformation.IsOSPlatform(OSPlatform.Linux))
            {
                var value = File.ReadAllText("/proc/uptime").Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
                if (double.TryParse(value, CultureInfo.InvariantCulture, out var seconds))
                {
                    return Math.Max(0, (long)seconds);
                }
            }
        }
        catch (IOException)
        {
            return Math.Max(0, Environment.TickCount64 / 1000);
        }

        return Math.Max(0, Environment.TickCount64 / 1000);
    }

    private static long ParseMemInfoKb(string value)
    {
        var numeric = new string(value.Where(char.IsDigit).ToArray());
        return long.TryParse(numeric, CultureInfo.InvariantCulture, out var parsed) ? parsed : 0;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetSystemTimes(out ulong idleTime, out ulong kernelTime, out ulong userTime);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GlobalMemoryStatusEx(ref GatewayMemoryStatus memoryStatus);

    private static bool TryGetGlobalMemoryStatus(out GatewayMemoryStatus memoryStatus)
    {
        memoryStatus = new GatewayMemoryStatus { Length = (uint)Marshal.SizeOf<GatewayMemoryStatus>() };
        return RuntimeInformation.IsOSPlatform(OSPlatform.Windows) && GlobalMemoryStatusEx(ref memoryStatus);
    }

    internal readonly record struct GatewayCpuSample(ulong TotalTicks, ulong IdleTicks);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Auto)]
    private struct GatewayMemoryStatus
    {
        public uint Length;
        public uint MemoryLoad;
        public ulong TotalPhys;
        public ulong AvailPhys;
        public ulong TotalPageFile;
        public ulong AvailPageFile;
        public ulong TotalVirtual;
        public ulong AvailVirtual;
        public ulong AvailExtendedVirtual;
    }
}
