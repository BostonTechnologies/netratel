using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Google.Protobuf.WellKnownTypes;
using Grpc.Core;
using Grpc.Net.Client;
using NetRatel.AgentGateway.Contracts.V1;
using NetRatel.Client.Service.Shells;
using NetRatel.Client.Service.Tasks;
using NetRatel.Shared.Contracts.Jobs;
using NetRatel.Shared.Contracts.Tasks;
using NetRatel.Shared.Service.ClientEnvironment;

namespace NetRatel.Client.Service.Gateway;

/// <summary>
/// Executes fenced job steps. Execution and unacknowledged lifecycle evidence
/// belong to the presence session, so a transport reconnect cannot restart a
/// physical side effect or discard its terminal receipt.
/// </summary>
public sealed class AgentJobGatewayClient(GatewayClientOptions options, Action<string> log)
{
    private static readonly TimeSpan InitialRetryDelay = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan MaximumRetryDelay = TimeSpan.FromSeconds(30);

    public async Task RunForPresenceSessionAsync(GatewayPresenceSession session, string accessToken, CancellationToken stoppingToken)
    {
        if (!Uri.TryCreate(options.Endpoint, UriKind.Absolute, out var endpoint) || endpoint.Scheme != Uri.UriSchemeHttps)
        {
            log("Job gateway is disabled because Gateway:Endpoint is not an absolute HTTPS URL.");
            return;
        }

        using var writer = new JobGatewayWriter(session, options.ProtocolVersion, TimeProvider.System, log, stoppingToken);
        using var taskManager = new ClientTaskManager(writer.PublishTaskStatusAsync, message => log($"Job execution error: {message}"));
        taskManager.Start(session.TenantId, environment: 0);
        var retryDelay = InitialRetryDelay;
        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                try
                {
                    await RunStreamAsync(endpoint, session, accessToken, taskManager, writer, stoppingToken).ConfigureAwait(false);
                    retryDelay = InitialRetryDelay;
                }
                catch (Exception exception) when (GatewayFailure.IsOwnerCancellation(exception, stoppingToken)) { break; }
                catch (Exception exception) when (exception is RpcException or HttpRequestException or IOException)
                {
                    session.Diagnostics.Failed(session, "job", exception, stoppingToken.IsCancellationRequested ? null : retryDelay, log);
                    if (stoppingToken.IsCancellationRequested) break;
                    await Task.Delay(retryDelay, stoppingToken).ConfigureAwait(false);
                    retryDelay = TimeSpan.FromSeconds(Math.Min(retryDelay.TotalSeconds * 2, MaximumRetryDelay.TotalSeconds));
                }
            }
        }
        finally
        {
            writer.Stop();
            taskManager.Stop();
        }
    }

    private async Task RunStreamAsync(Uri endpoint, GatewayPresenceSession session, string accessToken,
        ClientTaskManager taskManager, JobGatewayWriter writer, CancellationToken stoppingToken)
    {
        using var channel = GrpcChannel.ForAddress(endpoint);
        var client = new AgentJobGateway.AgentJobGatewayClient(channel);
        var headers = new Metadata { { "Authorization", $"Bearer {session.GetAccessToken(accessToken)}" } };
        using var streamLifetime = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        using var call = client.Connect(headers, cancellationToken: streamLifetime.Token);
        Task inventoryRefresh = Task.CompletedTask;
        try
        {
            var clock = TimeProvider.System;
            var helloSentAt = clock.GetTimestamp();
            await writer.WriteHelloAsync(call.RequestStream, stoppingToken).ConfigureAwait(false);
            if (!await call.ResponseStream.MoveNext(stoppingToken).ConfigureAwait(false) ||
                call.ResponseStream.Current.PayloadCase != GatewayJobFrame.PayloadOneofCase.Accepted)
                throw new RpcException(new Status(StatusCode.Unavailable, "Job gateway closed before accepting the session."));

            writer.ValidateAccepted(call.ResponseStream.Current);
            var accepted = call.ResponseStream.Current.Accepted;
            var serverAtAcceptance = accepted.ServerUtc is { } serverUtc ? ReadTimestamp(serverUtc) : (DateTimeOffset?)null;
            var negotiated = accepted.Capabilities.ToHashSet(StringComparer.Ordinal);
            var supportsProtectedParameters = negotiated.Contains(ProtectedJobParameterRules.Capability);
            await writer.AttachAsync(call.RequestStream, streamLifetime.Token).ConfigureAwait(false);
            if (negotiated.Contains(ShellInventoryDetector.JobInventoryRefreshCapability))
                inventoryRefresh = writer.RefreshInventoryAsync(call.RequestStream, streamLifetime.Token);
            session.Diagnostics.Recovered(session, "job", log);
            log($"Job gateway admitted. authority={call.ResponseStream.Current.Accepted.JobAuthority}.");
            ulong lastServerSequence = 0;
            while (await call.ResponseStream.MoveNext(stoppingToken).ConfigureAwait(false))
            {
                var frame = call.ResponseStream.Current;
                writer.ValidateInbound(frame);
                if (frame.Sequence == 0 || frame.Sequence <= lastServerSequence)
                    throw new RpcException(new Status(StatusCode.DataLoss, "Job gateway returned a stale or out-of-order frame."));
                lastServerSequence = frame.Sequence;
                switch (frame.PayloadCase)
                {
                    case GatewayJobFrame.PayloadOneofCase.Dispatch:
                        HandleDispatch(frame.Dispatch, taskManager, writer, stoppingToken);
                        break;
                    case GatewayJobFrame.PayloadOneofCase.ProtectedDispatch:
                        if (!supportsProtectedParameters)
                            throw new RpcException(new Status(StatusCode.FailedPrecondition, "Protected job parameters were not negotiated."));
                        HandleProtectedDispatch(frame.ProtectedDispatch, taskManager, writer, negotiated,
                            clock, serverAtAcceptance, helloSentAt, streamLifetime.Token);
                        break;
                    case GatewayJobFrame.PayloadOneofCase.Receipt:
                        writer.Acknowledge(frame.Receipt);
                        break;
                    case GatewayJobFrame.PayloadOneofCase.Cancel:
                        if (!writer.TryGetRequestId(frame.Cancel.JobRunId, out var requestId) || !taskManager.CancelGatewayCommand(requestId))
                            log($"Job gateway cancellation ignored because run {frame.Cancel.JobRunId} is not active.");
                        break;
                    default:
                        throw new RpcException(new Status(StatusCode.DataLoss, "Job gateway returned an unsupported frame."));
                }
            }
            if (!stoppingToken.IsCancellationRequested)
                throw new RpcException(new Status(StatusCode.Unavailable, "Job gateway closed before the presence session ended."));
        }
        catch (Exception error) when (stoppingToken.IsCancellationRequested && GatewayFailure.IsOwnerCancellation(error, streamLifetime.Token))
        {
            throw new OperationCanceledException(stoppingToken);
        }
        finally
        {
            streamLifetime.Cancel();
            await inventoryRefresh.ConfigureAwait(false);
            writer.Detach(call.RequestStream);
            try { await call.RequestStream.CompleteAsync().ConfigureAwait(false); }
            catch (RpcException) { log("Job gateway stream had already closed before request completion."); }
            catch (OperationCanceledException) when (streamLifetime.IsCancellationRequested) { }
        }
    }

    private static DateTimeOffset ReadTimestamp(Timestamp timestamp)
    {
        try { return timestamp.ToDateTimeOffset(); }
        catch (Exception error) when (error is InvalidOperationException or ArgumentOutOfRangeException)
        { throw new RpcException(new Status(StatusCode.InvalidArgument, "The protected job gateway timestamp is invalid.")); }
    }

    internal void HandleProtectedDispatch(ProtectedJobStepDispatch envelope, ClientTaskManager taskManager, JobGatewayWriter writer,
        IReadOnlySet<string> negotiated, TimeProvider clock, DateTimeOffset? serverAtAcceptance, long helloSentAt,
        CancellationToken cancellationToken)
    {
        if (envelope.Step is not { TaskType: TaskKinds.ExecShellCommand or TaskKinds.ExecLibraryScript } dispatch || envelope.ExpiresAtUtc is not { } expiry || envelope.Parameters.Count != 0 &&
            (dispatch.TaskType != TaskKinds.ExecLibraryScript || !ProtectedJobParameterRules.AreValid(envelope.Parameters)))
            throw new RpcException(new Status(StatusCode.InvalidArgument, "The protected job dispatch is invalid."));
        var lease = ProtectedJobDispatchLease.FromServerExpiry(ReadTimestamp(expiry), clock, serverAtAcceptance, helloSentAt);
        if (lease is null)
        {
            envelope.Parameters.Clear();
            NativeExecutionAccounts.Clear(envelope.Credential);
            envelope.Credential = null;
            RegisterDispatch(dispatch, writer);
            _ = ReportExpiredDispatchAsync(dispatch, writer);
            return;
        }
        var parameters = envelope.Parameters.Count == 0 ? null :
            envelope.Parameters.ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.OrdinalIgnoreCase);
        envelope.Parameters.Clear();
        var credential = envelope.Credential;
        envelope.Credential = null;
        if (credential is not null && (!NativeExecutionAccounts.IsValid(credential) ||
            NativeExecutionAccounts.Capability(credential.Mode) is not { } capability || !negotiated.Contains(capability)))
        {
            NativeExecutionAccounts.Clear(credential);
            throw new RpcException(new Status(StatusCode.FailedPrecondition, "The execution account mode was not negotiated."));
        }
        HandleDispatch(dispatch, taskManager, writer, cancellationToken, parameters, lease, credential);
    }

    private async Task ReportExpiredDispatchAsync(JobStepDispatch dispatch, JobGatewayWriter writer)
    {
        try
        {
            await writer.PublishLifecycleAsync(dispatch.RequestId, JobLifecycleStatus.Failed,
                """{"failureCode":"protected_dispatch_expired","error":"The protected job dispatch expired or had an invalid lifetime."}""",
                null, 0).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { return; }
        catch (Exception exception) { log($"Job dispatch rejection failed for {dispatch.RequestId}: {exception.GetType().Name}"); }
    }

    private static void RegisterDispatch(JobStepDispatch dispatch, JobGatewayWriter writer)
    {
        if (dispatch.JobRunId == 0 || dispatch.JobStepId == 0 || dispatch.JobStepRunId == 0 || dispatch.Ordinal < 0 ||
            dispatch.TenantId != writer.TenantId || string.IsNullOrWhiteSpace(dispatch.RequestId) || string.IsNullOrWhiteSpace(dispatch.CorrelationId) ||
            string.IsNullOrWhiteSpace(dispatch.TaskType) || dispatch.NextVersion == 0 || dispatch.NextSequence == 0 || dispatch.RequestedAtUtc is null)
            throw new RpcException(new Status(StatusCode.InvalidArgument, "Job gateway dispatch is invalid."));
        if (!writer.TryRegisterDispatch(dispatch))
            throw new RpcException(new Status(StatusCode.FailedPrecondition, "Job gateway dispatch was already observed; execution will not be repeated."));
    }

    private void HandleDispatch(JobStepDispatch dispatch, ClientTaskManager taskManager, JobGatewayWriter writer,
        CancellationToken cancellationToken, IReadOnlyDictionary<string, string>? protectedParameters = null,
        ProtectedJobDispatchLease? lease = null, RunAsCredential? credential = null)
    {
        RegisterDispatch(dispatch, writer);
        _ = AcceptAndEnqueueAsync();
        async Task AcceptAndEnqueueAsync()
        {
            var enqueued = false;
            try
            {
                // Keep the response reader free to consume the durable acknowledgement.
                await writer.PublishLifecycleAsync(dispatch.RequestId, JobLifecycleStatus.Accepted, null, null, 0).ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();
                enqueued = lease is { } protectedLease
                    ? taskManager.EnqueueProtectedJobStep(dispatch.RequestId, dispatch.TaskType, dispatch.PayloadJson, dispatch.TenantId, dispatch.Environment,
                        protectedParameters, protectedLease, credential)
                    : taskManager.EnqueueGatewayCommand(dispatch.RequestId, dispatch.TaskType, dispatch.PayloadJson, dispatch.TenantId, dispatch.Environment);
                if (!enqueued)
                    await writer.PublishLifecycleAsync(dispatch.RequestId, JobLifecycleStatus.Failed, "{\"error\":\"job_queue_unavailable\"}", null, 0).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { return; }
            catch (Exception exception) { log($"Job dispatch admission failed for {dispatch.RequestId}: {exception.GetType().Name}"); }
            finally { if (!enqueued) NativeExecutionAccounts.Clear(credential); }
        }
    }

    private sealed record JobLifecycleCursor(ulong JobRunId, ulong JobStepId, ulong JobStepRunId, int Ordinal,
        string CorrelationId, DateTimeOffset RequestedAtUtc, ulong NextVersion, ulong NextSequence,
        DateTimeOffset? StartedAtUtc = null);

    internal sealed class JobGatewayWriter(GatewayPresenceSession session, string protocolVersion,
        TimeProvider clock, Action<string> log, CancellationToken stoppingToken) : IDisposable
    {
        private sealed record PendingLifecycle(JobLifecycleUpdate Update, TaskCompletionSource Completion);
        private readonly SemaphoreSlim _publishGate = new(1, 1);
        private readonly SemaphoreSlim _writeGate = new(1, 1);
        private readonly object _stateGate = new();
        private readonly ConcurrentDictionary<string, JobLifecycleCursor> _cursors = new(StringComparer.Ordinal);
        // Session-local tombstones prevent a duplicate dispatch from repeating a side effect.
        private readonly ConcurrentDictionary<string, JobLifecycleReceipt> _receipts = new(StringComparer.Ordinal);
        private readonly CancellationTokenSource _lifetime = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        private IClientStreamWriter<AgentJobFrame>? _stream;
        private CancellationToken _transportToken;
        private PendingLifecycle? _pending;
        private ulong _sequence;
        public int TenantId => session.TenantId;

        public Task WriteHelloAsync(IClientStreamWriter<AgentJobFrame> stream, CancellationToken cancellationToken) =>
            stream.WriteAsync(Stamp(new AgentJobFrame { Hello = new AgentJobHello
            {
                Capabilities = { "job-lifecycle-v1", "gateway-execution", "progress-v1", "lifecycle-receipts-v1", ProtectedJobParameterRules.Capability,
                    NativeExecutionAccounts.Capabilities, ShellInventoryDetector.JobInventoryRefreshCapability, ShellInventoryDetector.DetectJobCapabilities() }
            } }, 0), cancellationToken);

        public async Task RefreshInventoryAsync(IClientStreamWriter<AgentJobFrame> stream, CancellationToken cancellationToken)
        {
            using var timer = new PeriodicTimer(TimeSpan.FromMinutes(4), clock);
            try
            {
                while (await timer.WaitForNextTickAsync(cancellationToken).ConfigureAwait(false))
                {
                    var inventory = new JobShellInventory { Capabilities = { ShellInventoryDetector.DetectJobCapabilities() } };
                    await _writeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
                    try
                    {
                        var frame = Stamp(new AgentJobFrame { JobShellInventory = inventory }, ++_sequence);
                        await stream.WriteAsync(frame, cancellationToken).ConfigureAwait(false);
                    }
                    finally { _writeGate.Release(); }
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { return; }
            catch (Exception error) when (error is RpcException or IOException or InvalidOperationException)
            {
                log($"Job shell inventory could not be refreshed: {error.GetType().Name}.");
            }
        }

        public bool TryRegisterDispatch(JobStepDispatch dispatch) => !_receipts.ContainsKey(dispatch.RequestId) &&
            _cursors.TryAdd(dispatch.RequestId, new JobLifecycleCursor(dispatch.JobRunId, dispatch.JobStepId, dispatch.JobStepRunId,
                dispatch.Ordinal, dispatch.CorrelationId, dispatch.RequestedAtUtc.ToDateTimeOffset(), dispatch.NextVersion, dispatch.NextSequence));

        public bool TryGetRequestId(ulong jobRunId, out string requestId)
        {
            requestId = _cursors.FirstOrDefault(pair => pair.Value.JobRunId == jobRunId).Key;
            return !string.IsNullOrWhiteSpace(requestId);
        }

        public Task PublishTaskStatusAsync(string requestId, string status, string? resultJson, int? exitCode)
        {
            var mapped = status.ToLowerInvariant() switch
            {
                "started" => JobLifecycleStatus.Started,
                "progress" => JobLifecycleStatus.Progress,
                "completed" => JobLifecycleStatus.Completed,
                "failed" => JobLifecycleStatus.Failed,
                "cancelled" => JobLifecycleStatus.Cancelled,
                _ => throw new InvalidOperationException($"Unsupported gateway job status '{status}'.")
            };
            return PublishLifecycleAsync(requestId, mapped, resultJson, exitCode, mapped == JobLifecycleStatus.Completed ? 100 : 0);
        }

        public async Task PublishLifecycleAsync(string requestId, JobLifecycleStatus status, string? resultJson, int? exitCode, double progressPercent)
        {
            // Capture the reporting event before waiting for a prior commit receipt.
            // A reconnect or clock correction must not rewrite its observed time.
            var eventAt = clock.GetUtcNow();
            await _publishGate.WaitAsync(_lifetime.Token).ConfigureAwait(false);
            try
            {
                if (!_cursors.TryGetValue(requestId, out var cursor)) return;
                var update = new JobLifecycleUpdate
                {
                    JobRunId = cursor.JobRunId, JobStepId = cursor.JobStepId, JobStepRunId = cursor.JobStepRunId,
                    Ordinal = cursor.Ordinal, RequestId = requestId, CorrelationId = cursor.CorrelationId,
                    Status = status, Version = cursor.NextVersion, LifecycleSequence = cursor.NextSequence,
                    RequestedAtUtc = Timestamp.FromDateTimeOffset(cursor.RequestedAtUtc),
                    StatusAtUtc = Timestamp.FromDateTimeOffset(eventAt), ProgressPercent = progressPercent,
                    ResultJson = resultJson ?? string.Empty
                };
                if (exitCode.HasValue) update.ExitCode = exitCode.Value;
                var startedAt = status == JobLifecycleStatus.Started ? eventAt : cursor.StartedAtUtc;
                if (startedAt.HasValue) update.StartedAtUtc = Timestamp.FromDateTimeOffset(startedAt.Value);
                var pending = new PendingLifecycle(update, new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));
                lock (_stateGate) _pending = pending;
                await SendPendingAsync(pending).ConfigureAwait(false);
                // Neither the cursor nor the terminal tombstone advances on WriteAsync.
                await pending.Completion.Task.WaitAsync(_lifetime.Token).ConfigureAwait(false);
            }
            finally { _publishGate.Release(); }
        }

        public async Task AttachAsync(IClientStreamWriter<AgentJobFrame> stream, CancellationToken cancellationToken)
        {
            await _writeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                PendingLifecycle? pending;
                lock (_stateGate)
                {
                    _stream = stream;
                    _transportToken = cancellationToken;
                    _sequence = 0;
                    pending = _pending;
                }
                if (pending is not null) await WritePendingLockedAsync(pending, stream, cancellationToken).ConfigureAwait(false);
            }
            catch { Detach(stream); throw; }
            finally { _writeGate.Release(); }
        }

        public void Detach(IClientStreamWriter<AgentJobFrame> stream)
        {
            lock (_stateGate) if (ReferenceEquals(_stream, stream)) _stream = null;
        }

        private async Task SendPendingAsync(PendingLifecycle pending)
        {
            await _writeGate.WaitAsync(_lifetime.Token).ConfigureAwait(false);
            IClientStreamWriter<AgentJobFrame>? stream = null;
            try
            {
                CancellationToken cancellationToken;
                lock (_stateGate) { stream = _stream; cancellationToken = _transportToken; }
                if (stream is not null) await WritePendingLockedAsync(pending, stream, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is RpcException or IOException or OperationCanceledException)
            {
                if (stream is not null) Detach(stream);
                log($"Job lifecycle receipt retained for reconnect: {exception.GetType().Name}.");
            }
            finally { _writeGate.Release(); }
        }

        private Task WritePendingLockedAsync(PendingLifecycle pending, IClientStreamWriter<AgentJobFrame> stream, CancellationToken cancellationToken)
        {
            lock (_stateGate)
            {
                if (!ReferenceEquals(_pending, pending)) return Task.CompletedTask;
                return stream.WriteAsync(Stamp(new AgentJobFrame { Lifecycle = pending.Update.Clone() }, ++_sequence), cancellationToken);
            }
        }

        public void Acknowledge(JobLifecycleReceipt receipt)
        {
            lock (_stateGate)
            {
                if (_receipts.TryGetValue(receipt.RequestId, out var previous) && previous.Equals(receipt)) return;
                var pending = _pending;
                if (pending is null || receipt.JobRunId != pending.Update.JobRunId || receipt.JobStepRunId != pending.Update.JobStepRunId ||
                    !string.Equals(receipt.RequestId, pending.Update.RequestId, StringComparison.Ordinal) ||
                    receipt.Version != pending.Update.Version || receipt.LifecycleSequence != pending.Update.LifecycleSequence)
                    throw new RpcException(new Status(StatusCode.DataLoss, "Job gateway receipt does not match pending lifecycle evidence."));
                var cursor = _cursors[receipt.RequestId];
                _receipts[receipt.RequestId] = receipt.Clone();
                if (pending.Update.Status is JobLifecycleStatus.Completed or JobLifecycleStatus.Failed or JobLifecycleStatus.Cancelled)
                    _cursors.TryRemove(receipt.RequestId, out _);
                else
                    _cursors[receipt.RequestId] = cursor with
                    {
                        NextVersion = checked(cursor.NextVersion + 1), NextSequence = checked(cursor.NextSequence + 1),
                        StartedAtUtc = pending.Update.StartedAtUtc?.ToDateTimeOffset()
                    };
                _pending = null;
                pending.Completion.TrySetResult();
            }
        }

        public void ValidateAccepted(GatewayJobFrame frame)
        {
            if (!Matches(frame) || frame.Sequence != 0 || !GatewayWireProtocol.HasAkkaAuthority(frame.Accepted.JobAuthority) ||
                !frame.Accepted.Capabilities.Contains("lifecycle-receipts-v1"))
                throw new RpcException(new Status(StatusCode.FailedPrecondition, "Job gateway does not support durable lifecycle receipts."));
        }

        public void ValidateInbound(GatewayJobFrame frame)
        {
            if (!Matches(frame)) throw new RpcException(new Status(StatusCode.DataLoss, "Job gateway returned a frame for another presence session."));
        }

        private AgentJobFrame Stamp(AgentJobFrame frame, ulong sequence)
        {
            frame.ProtocolVersion = protocolVersion; frame.TenantId = session.TenantId;
            frame.ClientId = session.AgentId.ToString("D"); frame.ConnectionEpoch = session.ConnectionEpoch;
            frame.ConnectionId = session.ConnectionId.ToString("D"); frame.Sequence = sequence;
            return frame;
        }

        private bool Matches(GatewayJobFrame frame) => string.Equals(frame.ProtocolVersion, protocolVersion, StringComparison.Ordinal) &&
            frame.TenantId == session.TenantId && string.Equals(frame.ClientId, session.AgentId.ToString("D"), StringComparison.OrdinalIgnoreCase) &&
            frame.ConnectionEpoch == session.ConnectionEpoch && string.Equals(frame.ConnectionId, session.ConnectionId.ToString("D"), StringComparison.OrdinalIgnoreCase);

        public void Stop() => _lifetime.Cancel();
        public void Dispose() { Stop(); _lifetime.Dispose(); }
    }
}
