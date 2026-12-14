using Grpc.Core;
using Microsoft.AspNetCore.Authorization;
using Microsoft.Extensions.Hosting;
using NetRatel.API.Realtime;
using NetRatel.AgentGateway.Contracts.V1;
using NetRatel.Akka.Configuration;
using NetRatel.Akka.Observability;
using NetRatel.Application.Agents;
using NetRatel.Application.Presence;
using NetRatel.Application.Telemetry;
using NetRatel.Application.Services;
using NetRatel.API.Services;
using NetRatel.Shared.Contracts.Services;
using NetRatel.Application.Monitoring;
using NetRatel.Infrastructure.Persistence;
using NetRatel.Application.Metrics;

namespace NetRatel.API.Gateway;

/// <summary>Fenced, acknowledged telemetry stream for gateway-native agents.</summary>
[Authorize(Policy = "AgentGatewayAccess")]
public sealed class AgentTelemetryGatewayV2Service(
    IClientTelemetryRouter telemetryRouter,
    IClientPresenceRouter presenceRouter,
    IAgentManagementService agentManagement,
    IAgentTelemetryCompatibilityRegistry compatibilityRegistry,
    IGatewayTelemetryLiveRegistry liveRegistry,
    IAgentTelemetryGatewaySessionRegistry sessions,
    NetRatelAkkaOptions options,
    TimeProvider timeProvider,
    IHostEnvironment environment,
    ILogger<AgentTelemetryGatewayV2Service> logger,
    IClientServicesRouter? servicesRouter = null,
    IClientServiceWatchPolicySource? watchPolicySource = null,
    IMonitoringRuntime? monitoring = null,
    IMetricHistoryIngestion? history = null)
    : global::NetRatel.AgentGateway.Contracts.V1.AgentTelemetryGatewayV2.AgentTelemetryGatewayV2Base
{
    private void OfferHistory(Action offer)
    {
        try { offer(); }
        catch (Exception exception)
        {
            logger.LogWarning(exception, "Accepted gateway evidence could not be queued for historical metrics.");
        }
    }

    public override async Task Connect(
        IAsyncStreamReader<AgentTelemetryFrame> requestStream,
        IServerStreamWriter<GatewayTelemetryFrame> responseStream,
        ServerCallContext context)
    {
        try
        {
            await ConnectCoreAsync(requestStream, responseStream, context).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (context.CancellationToken.IsCancellationRequested)
        {
            throw EvidenceFailure(StatusCode.Cancelled, "cancelled");
        }
        catch (Exception error) when (!context.CancellationToken.IsCancellationRequested &&
            (GatewayDuplexSession.IsTemporaryFailure(error) || DatabaseExceptionClassifier.IsTransientDatabaseFailure(error)))
        {
            var reason = error is global::Akka.Actor.AskTimeoutException ? "actor_timeout" :
                error is OperationCanceledException ? "dependency_cancelled" : "persistence_unavailable";
            throw EvidenceFailure(StatusCode.Unavailable, reason);
        }
    }

    private async Task ConnectCoreAsync(
        IAsyncStreamReader<AgentTelemetryFrame> requestStream,
        IServerStreamWriter<GatewayTelemetryFrame> responseStream,
        ServerCallContext context)
    {
        if (!AgentGatewayIdentityResolver.TryResolve(context.GetHttpContext().User, out var identity, out var error) || identity is null)
        {
            throw new RpcException(new Status(StatusCode.PermissionDenied, error));
        }

        var agent = await agentManagement.GetAsync(identity.TenantId, identity.AgentId, context.CancellationToken).ConfigureAwait(false);
        if (agent is null || !agent.IsEnabled || agent.RevokedAtUtc.HasValue)
        {
            throw new RpcException(new Status(StatusCode.PermissionDenied, "The agent is not active."));
        }

        if (!await requestStream.MoveNext(context.CancellationToken).ConfigureAwait(false))
        {
            throw new RpcException(new Status(StatusCode.InvalidArgument, "A telemetry hello frame is required."));
        }

        var hello = requestStream.Current;
        var client = new ClientKey(identity.TenantId, identity.AgentId);
        if (hello.PayloadCase != AgentTelemetryFrame.PayloadOneofCase.Hello ||
            !MatchesSession(hello, client) || hello.Sequence != 0)
        {
            throw new RpcException(new Status(StatusCode.InvalidArgument, "The telemetry hello does not match the authenticated presence session."));
        }

        await RequireActivePresenceAsync(client, hello.ConnectionId, hello.ConnectionEpoch, context.CancellationToken).ConfigureAwait(false);
        var connectionId = Guid.Parse(hello.ConnectionId);
        await using var authority = await AgentGatewayAuthenticationLifetime.AttachAsync(context, client, connectionId, hello.ConnectionEpoch).ConfigureAwait(false);
        var supportsDynamicSampling = hello.Hello.Capabilities.Contains("telemetry-rate-control-v1", StringComparer.Ordinal);
        var supportsServices = servicesRouter is not null && watchPolicySource is not null &&
            hello.Hello.Capabilities.Contains(ClientServicesLimits.Capability, StringComparer.Ordinal);
        var supportsRefreshCorrelation = supportsServices && hello.Hello.Capabilities.Contains(ClientServicesLimits.RefreshCorrelationCapability, StringComparer.Ordinal);
        var registrationId = Guid.NewGuid();
        // Durable ordering is reserved before a delayed local Register can be overtaken on another replica.
        var evidenceFence = monitoring is null ? null : await monitoring.ReserveEvidenceRegistrationAsync(client, connectionId,
            checked((long)hello.ConnectionEpoch), registrationId, authority.Token).ConfigureAwait(false);
        if (monitoring is not null && evidenceFence is null)
            throw EvidenceFailure(StatusCode.ResourceExhausted, "registration_capacity");
        AgentTelemetryGatewaySessionRegistration registration;
        try
        {
            registration = evidenceFence is not null
                ? sessions.RegisterReserved(evidenceFence, supportsDynamicSampling, hello.Hello.AgentVersion, supportsServices, supportsRefreshCorrelation)
                : sessions.Register(client, connectionId, hello.ConnectionEpoch, supportsDynamicSampling, hello.Hello.AgentVersion, provisional: true, supportsServices, supportsRefreshCorrelation);
        }
        catch (AgentGatewayRegistrationFencedException exception)
        {
            throw new RpcException(new Status(StatusCode.Aborted, exception.Message));
        }

        await using (registration)
        {
            using var admissionCancellation = CancellationTokenSource.CreateLinkedTokenSource(context.CancellationToken, authority.Token, registration.CompletionToken);
            try
            {
                await RequireActivePresenceAsync(client, hello.ConnectionId, hello.ConnectionEpoch, admissionCancellation.Token).WaitAsync(admissionCancellation.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (registration.CompletionToken.IsCancellationRequested && !context.CancellationToken.IsCancellationRequested)
            {
                throw new RpcException(new Status(StatusCode.Aborted, "The gateway registration has been replaced."));
            }
            evidenceFence ??= new MonitoringEvidenceFence(client, connectionId, checked((long)hello.ConnectionEpoch), registration.RegistrationId);
            try
            {
                if (monitoring is not null)
                {
                    // Begin COMMIT is the evidence replacement decision; local predecessor I/O still lives until this succeeds.
                    RequireMonitoringAccepted(await monitoring.BeginEvidenceStreamAsync(evidenceFence, admissionCancellation.Token).ConfigureAwait(false), 0);
                    if (!registration.IsCurrent) throw new RpcException(new Status(StatusCode.Aborted, "Telemetry registration has been replaced."));
                }
                if (!registration.TryActivate())
                {
                    throw new RpcException(new Status(StatusCode.Aborted, "Telemetry registration has been replaced."));
                }

                try
                {
                    var accepted = new TelemetryConnectAccepted { TelemetryAuthority = "akka", MaximumInFlightFrames = 1 };
                    if (registration.SupportsServices) accepted.AcceptedCapabilities.Add(ClientServicesLimits.Capability);
                    if (registration.SupportsRefreshCorrelation) accepted.AcceptedCapabilities.Add(ClientServicesLimits.RefreshCorrelationCapability);
                    await registration.EnqueueReliableAsync(new GatewayTelemetryFrame
                    {
                        ProtocolVersion = NetRatelAkkaOptions.ProtocolVersion,
                        TenantId = client.TenantId,
                        ClientId = client.AgentId.ToString("D"),
                        ConnectionEpoch = hello.ConnectionEpoch,
                        ConnectionId = hello.ConnectionId,
                        Sequence = 0,
                        Accepted = accepted
                    }, admissionCancellation.Token).ConfigureAwait(false);
                    if (registration.SupportsServices)
                    {
                        var policy = await watchPolicySource!.GetPolicyAsync(client, admissionCancellation.Token).ConfigureAwait(false);
                        if (policy.Client != client || !ClientServicesCoordinator.IsValidPolicy(policy.Policy, timeProvider.GetUtcNow()))
                            throw new RpcException(new Status(StatusCode.Unavailable, "The services watch policy is unavailable."));
                        await servicesRouter!.UpdateWatchPolicyAsync(policy, admissionCancellation.Token).ConfigureAwait(false);
                        var queued = false;
                        if (!registration.TryPublish(() => queued = sessions.TryPublishServicesPolicy(client, policy.Policy)))
                            throw new RpcException(new Status(StatusCode.Aborted, "Telemetry registration has been replaced."));
                        if (!queued) throw new RpcException(new Status(StatusCode.Unavailable, "The services policy could not be admitted."));
                    }
                }
                catch (OperationCanceledException) when (registration.CompletionToken.IsCancellationRequested && !context.CancellationToken.IsCancellationRequested)
                {
                    throw new RpcException(new Status(StatusCode.Aborted, "The gateway registration has been replaced."));
                }

                await GatewayDuplexSession.RunAsync(async cancellationToken =>
                {
                    ulong lastSequence = 0;
                    while (await requestStream.MoveNext(cancellationToken).ConfigureAwait(false))
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        var envelope = requestStream.Current;
                        var isServices = envelope.PayloadCase == AgentTelemetryFrame.PayloadOneofCase.ServicesChunk;
                        if ((!isServices && envelope.PayloadCase != AgentTelemetryFrame.PayloadOneofCase.Snapshot) ||
                            !MatchesSession(envelope, client) || envelope.ConnectionEpoch != hello.ConnectionEpoch ||
                            !string.Equals(envelope.ConnectionId, hello.ConnectionId, StringComparison.OrdinalIgnoreCase) || envelope.Sequence == 0 || envelope.Sequence <= lastSequence)
                            throw EvidenceFailure(StatusCode.InvalidArgument, "invalid_input");
                        if (isServices && !registration.SupportsServices)
                            throw new RpcException(new Status(StatusCode.FailedPrecondition, "Services capability was not negotiated."));
                        if (!isServices && (
                            envelope.Snapshot.Sequence != envelope.Sequence || envelope.Snapshot.ConnectionEpoch != envelope.ConnectionEpoch ||
                            !string.Equals(envelope.Snapshot.ConnectionId, envelope.ConnectionId, StringComparison.OrdinalIgnoreCase)))
                        {
                            throw EvidenceFailure(StatusCode.InvalidArgument, "invalid_input");
                        }

                        if (!isServices) AgentTelemetryGatewayMapper.ThrowIfInvalid(AgentTelemetryProtocolValidator.Validate(
                            envelope.Snapshot, identity, NetRatelAkkaOptions.ProtocolVersion, options.MaxTelemetryScopesPerFrame, timeProvider.GetUtcNow()));
                        await RequireActivePresenceAsync(client, envelope.ConnectionId, envelope.ConnectionEpoch, cancellationToken).ConfigureAwait(false);
                        if (!registration.IsCurrent)
                        {
                            throw new RpcException(new Status(StatusCode.Aborted, "Telemetry session has been replaced."));
                        }
                        ulong acceptedSequence;
                        if (isServices)
                        {
                            var chunk = ClientServicesGatewayMapper.Map(envelope, client, timeProvider.GetUtcNow(), registration.RegistrationId);
                            var servicesResult = await servicesRouter!.RecordAsync(new(chunk), cancellationToken).ConfigureAwait(false);
                            if (servicesResult.Disposition != ClientServicesMessageDisposition.Accepted)
                                throw new RpcException(new Status(servicesResult.Disposition switch
                                {
                                    ClientServicesMessageDisposition.PersistenceUnavailable => StatusCode.Unavailable,
                                    ClientServicesMessageDisposition.CapacityExceeded => StatusCode.ResourceExhausted,
                                    ClientServicesMessageDisposition.Invalid => StatusCode.InvalidArgument,
                                    _ => StatusCode.Aborted
                                }, "The services chunk was rejected by its projection fence."));
                            if (monitoring is not null)
                            {
                                if (servicesResult.State is not { } acceptedState || acceptedState.Client != client ||
                                    acceptedState.ConnectionEpoch != evidenceFence.ConnectionEpoch || acceptedState.LastAcceptedSequence != envelope.Sequence)
                                    throw new RpcException(new Status(StatusCode.Unavailable, "The accepted services evidence is unavailable."));
                                RequireMonitoringAccepted(await monitoring.RecordServicesAsync(new(evidenceFence, acceptedState), cancellationToken).ConfigureAwait(false), envelope.Sequence);
                            }
                            if (!registration.TryPublish(() =>
                            {
                                if (history is not null && evidenceFence is not null && servicesResult.State is { } state)
                                    OfferHistory(() => history.Offer(evidenceFence, state, chunk.PayloadBytes));
                            }))
                                throw new RpcException(new Status(StatusCode.Aborted, "Telemetry registration has been replaced."));
                            acceptedSequence = servicesResult.LastAcceptedSequence;
                        }
                        else
                        {
                            var snapshot = AgentTelemetryGatewayMapper.MapSnapshot(
                                envelope.Snapshot,
                                client,
                                checked((long)envelope.ConnectionEpoch),
                                timeProvider.GetUtcNow());
                            var result = await telemetryRouter.RecordAsync(new RecordTelemetrySnapshot(snapshot), cancellationToken).ConfigureAwait(false);
                            // An in-memory projection can outlive a failed durable write. Its
                            // duplicate cursor alone cannot supply monitoring ACK credit.
                            if (result.Disposition != TelemetryMessageDisposition.Accepted ||
                                result.LastAcceptedSequence != envelope.Sequence || result.Client != client)
                                throw EvidenceFailure(StatusCode.Aborted, "stale_sequence");
                            if (monitoring is not null)
                                RequireMonitoringAccepted(await monitoring.RecordTelemetryAsync(new(evidenceFence, snapshot), cancellationToken).ConfigureAwait(false), envelope.Sequence);
                            if (!registration.TryPublish(() =>
                            {
                                if (result.Disposition == TelemetryMessageDisposition.Accepted)
                                {
                                    compatibilityRegistry.Upsert(snapshot);
                                    liveRegistry.PublishAccepted(snapshot);
                                    if (history is not null && evidenceFence is not null)
                                        OfferHistory(() => history.Offer(evidenceFence, snapshot, envelope.CalculateSize()));
                                }
                            }))
                            {
                                throw new RpcException(new Status(StatusCode.Aborted, "Telemetry registration has been replaced."));
                            }
                            using var activity = NetRatelAkkaTelemetry.StartAuthorityActivity(
                                "telemetry", "akka", "snapshot", environment.EnvironmentName);
                            NetRatelAkkaTelemetry.RecordAuthorityRequest("telemetry", "akka", environment.EnvironmentName);
                            NetRatelAkkaTelemetry.RecordAuthorityEvent("telemetry", "akka", environment.EnvironmentName);
                            acceptedSequence = result.LastAcceptedSequence;
                        }
                        lastSequence = envelope.Sequence;
                        await registration.EnqueueReliableAsync(new GatewayTelemetryFrame
                        {
                            ProtocolVersion = NetRatelAkkaOptions.ProtocolVersion,
                            TenantId = client.TenantId,
                            ClientId = client.AgentId.ToString("D"),
                            ConnectionEpoch = envelope.ConnectionEpoch,
                            ConnectionId = envelope.ConnectionId,
                            Sequence = envelope.Sequence,
                            SnapshotAccepted = new TelemetrySnapshotAccepted { AcceptedSequence = acceptedSequence, AvailableCredits = 1 }
                        }, cancellationToken).ConfigureAwait(false);
                    }
                },
                async cancellationToken =>
                {
                    if (!registration.IsCurrent) return;

                    await foreach (var frame in registration.ReadOutboundAsync(cancellationToken).ConfigureAwait(false))
                    {
                        if (!registration.IsCurrent) return;
                        await responseStream.WriteAsync(frame, cancellationToken).ConfigureAwait(false);
                        cancellationToken.ThrowIfCancellationRequested();
                    }
                }, authority.Token, registration.CompletionToken, logger, context.GetHttpContext().Abort).ConfigureAwait(false);
            }
            finally
            {
                if (monitoring is not null)
                {
                    using var closeCancellation = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                    try
                    {
                        var ended = await monitoring.EndEvidenceStreamAsync(evidenceFence, closeCancellation.Token).ConfigureAwait(false);
                        if (ended.Disposition is not (MonitoringInputDisposition.Accepted or MonitoringInputDisposition.StaleEvidence))
                            logger.LogWarning("Monitoring evidence closure incomplete. Reason={Reason}", ended.Disposition);
                    }
                    catch (Exception closeError)
                    {
                        logger.LogWarning("Monitoring evidence closure incomplete. Reason={Reason}",
                            closeCancellation.IsCancellationRequested ? "close_deadline" : closeError.GetType().Name);
                    }
                }
            }
        }
    }

    private void RequireMonitoringAccepted(MonitoringInputResult result, ulong sequence)
    {
        if (result.Disposition == MonitoringInputDisposition.Accepted && result.LastAcceptedSequence == sequence) return;
        throw result.Disposition switch
        {
            MonitoringInputDisposition.PersistenceUnavailable => EvidenceFailure(StatusCode.Unavailable, "persistence_unavailable"),
            MonitoringInputDisposition.CapacityExceeded => EvidenceFailure(StatusCode.ResourceExhausted, "capacity"),
            MonitoringInputDisposition.Duplicate => EvidenceFailure(StatusCode.Aborted, "stale_sequence"),
            MonitoringInputDisposition.StaleEvidence => EvidenceFailure(StatusCode.Aborted, "stale_registration"),
            _ => EvidenceFailure(StatusCode.DataLoss, "mismatched_receipt")
        };
    }

    private RpcException EvidenceFailure(StatusCode status, string reason)
    {
        if (status == StatusCode.Cancelled) logger.LogDebug("Telemetry evidence cancelled by caller.");
        else logger.LogWarning("Telemetry evidence rejected. Reason={Reason} Status={Status}", reason, status);
        // Keep legacy gRPC status handling. Upgraded peers read only allowlisted reason codes.
        return new RpcException(new Status(status, "The monitoring input was rejected by its durable evidence fence."),
            new Metadata { { "netratel-evidence-reason", reason } });
    }

    private bool MatchesSession(AgentTelemetryFrame frame, ClientKey client) =>
        string.Equals(frame.ProtocolVersion, NetRatelAkkaOptions.ProtocolVersion, StringComparison.Ordinal) &&
        frame.TenantId == client.TenantId &&
        string.Equals(frame.ClientId, client.AgentId.ToString("D"), StringComparison.OrdinalIgnoreCase) &&
        Guid.TryParse(frame.ConnectionId, out var connectionId) && connectionId != Guid.Empty && frame.ConnectionEpoch is > 0 and <= long.MaxValue;

    private async Task RequireActivePresenceAsync(ClientKey client, string connectionId, ulong connectionEpoch, CancellationToken cancellationToken)
    {
        var presence = await presenceRouter.GetSnapshotAsync(client, cancellationToken).ConfigureAwait(false);
        if (presence.Status != ClientPresenceStatus.Online || !Guid.TryParse(connectionId, out var id) ||
            presence.ConnectionId != id || presence.ConnectionEpoch != checked((long)connectionEpoch))
        {
            throw EvidenceFailure(StatusCode.Aborted, "stale_owner");
        }
    }
}
