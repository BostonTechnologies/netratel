using System.Text.Json;
using Google.Protobuf;
using Google.Protobuf.WellKnownTypes;
using Grpc.Core;
using Microsoft.AspNetCore.Authorization;
using NetRatel.AgentGateway.Contracts.V1;
using NetRatel.API.Services.Sensors;
using NetRatel.Application.Presence;
using NetRatel.Application.Secrets;
using NetRatel.Infrastructure.Identity.Authorization;
using NetRatel.Infrastructure.Persistence;
using NetRatel.Shared.Contracts.Sensors;
using NetRatel.Shared.Sensors;

namespace NetRatel.API.Gateway;

[Authorize(Policy = "AgentGatewayAccess")]
public sealed class AgentSensorGatewayService(SensorStore store, SensorExecutor executor, SensorAdmission admission,
    SensorClientTestTransport tests, IClientPresenceRouter presence, TimeProvider clock, ILogger<AgentSensorGatewayService>? logger = null)
    : AgentSensorGateway.AgentSensorGatewayBase
{
    public override async Task<SensorGatewayOffer> Lease(SensorGatewayHello request, ServerCallContext context)
    {
        if (request.Version != SensorLimits.GatewayVersion || request.SupportedKinds == 0 ||
            (request.SupportedKinds & ~SensorLimits.AllKinds) != 0 || request.ClientVersion is not { Length: > 0 and <= 64 } ||
            request.ClientVersion.Any(character => !char.IsAsciiLetterOrDigit(character) && character is not ('.' or '-' or '+')))
            throw InvalidFrame();
        var session = await RequirePresenceAsync(request.ConnectionId, request.ConnectionEpoch, context).ConfigureAwait(false);
        await using var lifetime = await AgentGatewayAuthenticationLifetime.AttachAsync(context, session.Client, session.Id, request.ConnectionEpoch)
            .ConfigureAwait(false);
        var ct = lifetime.Token;
        if (!await store.AnnounceClientAsync(session.Client.TenantId, session.Client.AgentId, session.Epoch, session.Id,
            request.SupportedKinds, request.ClientVersion, ct).ConfigureAwait(false))
            throw StaleSession();
        var enabled = await store.HasEnabledClientSensorAsync(session.Client.TenantId, session.Client.AgentId, ct).ConfigureAwait(false);
        var empty = new SensorGatewayOffer { Version = SensorLimits.GatewayVersion, RetryAfterMilliseconds = enabled ? 1000u : 15000u };
        var test = await tests.TryLeaseAsync(session.Client.TenantId, session.Client.AgentId, session.Id, session.Epoch,
            request.SupportedKinds, context.GetHttpContext().Request.IsHttps, ct).ConfigureAwait(false);
        if (test is { } attempt)
        {
            var offer = CreateOffer(attempt.Lease, attempt.Execution, true);
            return offer.CalculateSize() <= SensorLimits.MaximumGatewayOfferBytes ? offer : empty;
        }
        if (!enabled) return empty;
        var lease = await store.TakeClientPollAsync(session.Client.TenantId, session.Client.AgentId, session.Epoch, session.Id, ct)
            .ConfigureAwait(false);
        if (lease is null) return empty;

        try
        {
            var prepared = await executor.PrepareAsync(lease, ct).ConfigureAwait(false);
            if (prepared is null) return empty;
            var kind = SensorValidation.Endpoint(prepared.Settings.Target).Kind;
            if ((request.SupportedKinds & SensorLimits.Capability(kind)) == 0)
            {
                await RecordUnknownAsync(lease, SensorFailure.Unsupported, ct).ConfigureAwait(false);
                return empty;
            }
            if (prepared.Secret is not null && !context.GetHttpContext().Request.IsHttps)
            {
                await RecordUnknownAsync(lease, SensorFailure.PolicyDenied, ct).ConfigureAwait(false);
                return empty;
            }
            var offer = CreateOffer(lease, prepared, false);
            if (offer.CalculateSize() > SensorLimits.MaximumGatewayOfferBytes)
            {
                await RecordUnknownAsync(lease, SensorFailure.PolicyDenied, ct).ConfigureAwait(false);
                return empty;
            }
            var bound = await store.BindClientPolicyAsync(lease, prepared.Policy, ct).ConfigureAwait(false);
            var now = clock.GetUtcNow();
            logger?.LogDebug("Sensor offer poll={PollId} lease={LeaseId} revision={Revision} epoch={Epoch} bound={Bound} slotAgeMs={Age} remainingMs={Remaining}",
                lease.PollId, lease.LeaseId, lease.Revision, lease.ClientEpoch, bound,
                (now - lease.SlotUtc).TotalMilliseconds, (lease.DeadlineUtc - now).TotalMilliseconds);
            return bound ? offer : empty;
        }
        catch (UnauthorizedAccessException error)
        {
            await RecordUnknownAsync(lease, SensorAdmissionException.Classify(error), ct).ConfigureAwait(false);
            return empty;
        }
        catch (SecretProviderException)
        {
            await RecordUnknownAsync(lease, SensorFailure.CredentialUnavailable, ct).ConfigureAwait(false);
            return empty;
        }
        catch (SensorStoreException error) when (error.Failure == SensorStoreFailure.NotFound) { return empty; }
    }

    public override async Task<SensorGatewayAcknowledgement> Check(SensorGatewayPoll request, ServerCallContext context)
    {
        if (request.CalculateSize() > 512 || !ValidScopeFingerprint(request.ScopeFingerprint)) throw InvalidFrame();
        var session = await RequirePresenceAsync(request.ConnectionId, request.ConnectionEpoch, context).ConfigureAwait(false);
        await using var lifetime = await AgentGatewayAuthenticationLifetime.AttachAsync(context, session.Client, session.Id, request.ConnectionEpoch)
            .ConfigureAwait(false);
        if (request.TestOnly) return await CheckTestAsync(request, session, null, lifetime.Token).ConfigureAwait(false);
        var lease = await ReadLeaseAsync(request, session, lifetime.Token).ConfigureAwait(false);
        return new() { Accepted = lease is not null &&
            await PolicyFailureAsync(lease, request.ScopeFingerprint, lifetime.Token).ConfigureAwait(false) is null };
    }

    public override async Task<SensorGatewayAcknowledgement> Complete(SensorGatewayResult request, ServerCallContext context)
    {
        if (request.Poll is not { } poll || !ValidScopeFingerprint(poll.ScopeFingerprint) ||
            request.CalculateSize() > 1024 || request.ObservedAt is null ||
            request.Outcome > (uint)SensorOutcome.Down || request.Failure > (uint)SensorFailure.ExecutorPermissionDenied)
            throw InvalidFrame();
        var session = await RequirePresenceAsync(poll.ConnectionId, poll.ConnectionEpoch, context).ConfigureAwait(false);
        await using var lifetime = await AgentGatewayAuthenticationLifetime.AttachAsync(context, session.Client, session.Id, poll.ConnectionEpoch)
            .ConfigureAwait(false);
        var ct = lifetime.Token;
        if (poll.TestOnly) return await CheckTestAsync(poll, session, ReadResult(request), ct).ConfigureAwait(false);
        var lease = await ReadLeaseAsync(poll, session, ct).ConfigureAwait(false);
        if (lease is null) return new();
        var result = ReadResult(request);
        if (await PolicyFailureAsync(lease, poll.ScopeFingerprint, ct).ConfigureAwait(false) is { } failure)
            result = SensorProbeRunner.Unknown(failure);
        var accepted = await store.CompleteAsync(lease, result, ReadTimestamp(request.ObservedAt), ct).ConfigureAwait(false);
        logger?.LogDebug("Sensor completion poll={PollId} lease={LeaseId} revision={Revision} epoch={Epoch} accepted={Accepted} outcome={Outcome}",
            lease.PollId, lease.LeaseId, lease.Revision, lease.ClientEpoch, accepted, result.Outcome);
        if (accepted) SensorTelemetry.Completed(result.Outcome, SensorSourceKind.Client);
        return new() { Accepted = accepted };
    }

    private async Task<SensorFailure?> PolicyFailureAsync(SensorPollLease lease, string scopeFingerprint, CancellationToken ct)
    {
        try
        {
            if (!await store.IsCurrentAsync(lease, ct).ConfigureAwait(false)) return SensorFailure.Cancelled;
            var authority = await store.GetAuthorityAsync(lease.TenantId, lease.SensorId, lease.Revision, ct).ConfigureAwait(false);
            if (authority is null) return SensorFailure.Cancelled;
            var principal = SensorAdmission.Principal(authority);
            await admission.RequireExecutionAsync(authority, lease.TenantId, ct).ConfigureAwait(false);
            var definition = await store.GetAsync(lease.TenantId, lease.SensorId, ct).ConfigureAwait(false);
            if (definition.Revision != lease.Revision) return SensorFailure.Cancelled;
            if (definition.Settings.Target is HttpSensorTarget { Authentication: not null })
                await admission.RequireAsync(principal, lease.TenantId, NetRatelPermissions.SecretUse, ct).ConfigureAwait(false);
            var restrictions = await admission.RestrictionsAsync(ct).ConfigureAwait(false);
            if (restrictions.Fingerprint != scopeFingerprint) return SensorFailure.DestinationDenied;
            var policy = await admission.RequireApprovalAsync(lease.TenantId, definition.Settings, ct, restrictions).ConfigureAwait(false);
            return await store.ClientPolicyMatchesAsync(lease, policy, ct).ConfigureAwait(false)
                ? null : SensorFailure.DestinationDenied;
        }
        catch (UnauthorizedAccessException error) { return SensorAdmissionException.Classify(error); }
        catch (SensorStoreException error) when (error.Failure == SensorStoreFailure.NotFound) { return SensorFailure.Cancelled; }
    }

    private static SensorGatewayOffer CreateOffer(SensorPollLease lease, SensorExecution execution, bool testOnly)
    {
        var settings = execution.Settings with { Name = "Sensor", Description = null, Conditions = [], Tags = [] };
        var approval = execution.Policy.Approval;
        if (settings.Target is HttpSensorTarget { Authentication: { } authentication })
            approval = approval with { HttpSecrets = [..approval.HttpSecrets.Where(item => item.Secret == authentication.Secret)] };
        else
            approval = approval with { HttpSecrets = [] };
        var offer = new SensorGatewayOffer
        {
            Version = SensorLimits.GatewayVersion, RetryAfterMilliseconds = 1000,
            Poll = new()
            {
                ConnectionId = lease.ClientConnectionId!.Value.ToString("D"), ConnectionEpoch = checked((ulong)lease.ClientEpoch!.Value),
                SensorId = lease.SensorId.ToString("D"), Revision = lease.Revision, PollId = lease.PollId.ToString("D"),
                LeaseId = lease.LeaseId.ToString("D"), TestOnly = testOnly, ScopeFingerprint = execution.Restrictions.Fingerprint
            },
            Deadline = Timestamp.FromDateTimeOffset(lease.DeadlineUtc),
            Settings = ByteString.CopyFrom(JsonSerializer.SerializeToUtf8Bytes(settings, SensorJsonContext.Default.SensorSettings)),
            Approval = ByteString.CopyFrom(JsonSerializer.SerializeToUtf8Bytes(approval, SensorJsonContext.Default.SensorTargetApproval))
        };
        offer.ProtectedHosts.Add(execution.Restrictions.Hosts);
        offer.ProtectedNetworks.Add(execution.Restrictions.Networks);
        if (execution.Secret is { } secret) offer.Credential = ByteString.CopyFromUtf8(secret);
        return offer;
    }

    private async Task<NativeSession> RequirePresenceAsync(string connection, ulong epoch, ServerCallContext context)
    {
        if (epoch is 0 or > long.MaxValue || !Guid.TryParseExact(connection, "D", out var id) || id == Guid.Empty)
            throw InvalidFrame();
        if (!AgentGatewayIdentityResolver.TryResolve(context.GetHttpContext().User, out var identity, out _) || identity is null)
            throw new RpcException(new Status(StatusCode.PermissionDenied, "An authenticated Client is required."));
        var client = new ClientKey(identity.TenantId, identity.AgentId);
        var snapshot = await presence.GetSnapshotAsync(client, context.CancellationToken).ConfigureAwait(false);
        if (snapshot.Status != ClientPresenceStatus.Online || snapshot.ConnectionId != id || snapshot.ConnectionEpoch != (long)epoch)
            throw StaleSession();
        return new(client, id, (long)epoch);
    }

    private Task<SensorPollLease?> ReadLeaseAsync(SensorGatewayPoll request, NativeSession session, CancellationToken ct)
    {
        if (request.Revision <= 0 || !Guid.TryParseExact(request.SensorId, "D", out var sensor) ||
            !Guid.TryParseExact(request.PollId, "D", out var poll) || !Guid.TryParseExact(request.LeaseId, "D", out var lease) ||
            sensor == Guid.Empty || poll == Guid.Empty || lease == Guid.Empty)
            throw InvalidFrame();
        return store.ReadClientLeaseAsync(session.Client.TenantId, session.Client.AgentId, session.Epoch, session.Id,
            sensor, poll, request.Revision, lease, ct);
    }

    private async Task<SensorGatewayAcknowledgement> CheckTestAsync(SensorGatewayPoll request, NativeSession session,
        SensorProbeResult? result, CancellationToken ct)
    {
        if (request.Revision != 1 || request.SensorId != request.PollId ||
            !Guid.TryParseExact(request.PollId, "D", out var id) || id == Guid.Empty ||
            !Guid.TryParseExact(request.LeaseId, "D", out var lease) || lease == Guid.Empty) throw InvalidFrame();
        return new() { Accepted = await tests.CheckAsync(session.Client.TenantId, session.Client.AgentId, session.Id,
            session.Epoch, id, lease, request.ScopeFingerprint, result, ct).ConfigureAwait(false) };
    }

    private static bool ValidScopeFingerprint(string value) => value.Length == 64 && value.All(Uri.IsHexDigit);

    private async Task RecordUnknownAsync(SensorPollLease lease, SensorFailure reason, CancellationToken ct)
    {
        if (await store.CompleteAsync(lease, SensorProbeRunner.Unknown(reason), clock.GetUtcNow(), ct).ConfigureAwait(false))
            SensorTelemetry.Completed(SensorOutcome.Unknown, SensorSourceKind.Client);
    }

    private static SensorProbeResult ReadResult(SensorGatewayResult result) =>
        new((SensorOutcome)result.Outcome, (SensorFailure)result.Failure, new(
            result.HasElapsedMilliseconds ? result.ElapsedMilliseconds : null, result.HasHttpStatus ? result.HttpStatus : null,
            result.HasResponseBytes ? result.ResponseBytes : null, result.HasHeadersMilliseconds ? result.HeadersMilliseconds : null,
            result.HasConnectMilliseconds ? result.ConnectMilliseconds : null, result.HasDnsAnswers ? result.DnsAnswers : null,
            result.HasRoundTripMilliseconds ? result.RoundTripMilliseconds : null,
            result.CertificateExpiry is null ? null : ReadTimestamp(result.CertificateExpiry),
            result.HasCertificateDaysRemaining ? result.CertificateDaysRemaining : null, result.ResponseTruncated));

    private static DateTimeOffset ReadTimestamp(Timestamp timestamp)
    {
        try { return timestamp.ToDateTimeOffset(); }
        catch (Exception error) when (error is InvalidOperationException or ArgumentException or OverflowException) { throw InvalidFrame(); }
    }

    private static RpcException InvalidFrame() => new(new Status(StatusCode.InvalidArgument, "The sensor gateway frame is invalid."));
    private static RpcException StaleSession() => new(new Status(StatusCode.Aborted, "The sensor session no longer owns Client presence."));
    private sealed record NativeSession(ClientKey Client, Guid Id, long Epoch);
}
