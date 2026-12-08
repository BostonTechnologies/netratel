using System.Text.Json;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using NetRatel.Application.Events;
using NetRatel.Application.RatelDesk;
using NetRatel.Shared.SystemPairing;
using NetRatel.Shared.Contracts.RatelDesk;

namespace NetRatel.Infrastructure.RatelDesk;

public sealed class RatelDeskConnectorReceiver(IRatelDeskConnectorStore connectors,
    IRatelDeskConnectorBindingStore references, IRatelDeskConnectorReadinessStore observations,
    IRatelDeskConnectorReadiness readiness, IRatelDeskOutboundBindingResolver bindings,
    IRatelDeskReceiverTransport transport, IFlowSourceIdentityResolver source,
    RatelDeskReceiverNetworkPolicy network, TimeProvider clock,
    ICorrelationContext? correlation = null, ILogger<RatelDeskConnectorReceiver>? logger = null)
{
    public string ValidateApiBase(RatelDeskConnectorAuthentication authentication, string api) =>
        network.ValidateApprovedApiBase(authentication.Mode, api);

    public Task<(bool Available, string Code)> CurrentAsync(RatelDeskConnectorState state, CancellationToken ct) =>
        readiness.CurrentAsync(state, ct);

    public Task<RatelDeskConnectionTestResult> TestAsync(RatelDeskConnectorState state, CancellationToken ct, bool includeQueueRouting = true) =>
        VerifyAsync(state, persistReadiness: true, includeQueueRouting, ct);

    public Task<RatelDeskConnectionTestResult> ProbeAsync(RatelDeskConnectorState state, CancellationToken ct) =>
        VerifyAsync(state, persistReadiness: false, includeQueueRouting: true, ct);

    internal Task<RatelDeskConnectionTestResult> ReconcileAsync(RatelDeskConnectorState state,
        Func<RatelDeskReadinessObservation, CancellationToken, Task<bool>> persist, CancellationToken ct) =>
        VerifyAsync(state, persistReadiness: false, includeQueueRouting: false, ct, persist);

    private async Task<RatelDeskConnectionTestResult> VerifyAsync(RatelDeskConnectorState state, bool persistReadiness,
        bool includeQueueRouting, CancellationToken ct, Func<RatelDeskReadinessObservation, CancellationToken, Task<bool>>? reconcile = null)
    {
        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(20), clock);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, budget.Token);
        var token = linked.Token;
        var stage = "readiness-invalidation";
        var reference = PairingReadinessDiagnostics.NewReference(correlation?.GetOrCreate());
        RatelDeskConnectorState? manualClaim = null;
        RatelDeskConnectionTestResult Failure(string code, RatelDeskConnectionTestStatus status = RatelDeskConnectionTestStatus.Unavailable,
            int? httpStatus = null, int? retry = null)
        {
            if (!PairingReadinessDiagnostics.IsAllowedReason(code)) code = "receiver-readiness-unverified";
            var diagnostic = new PairingReadinessDiagnostic(stage, code, reference, httpStatus);
            logger?.LogWarning("Receiver readiness failed Stage={Stage} Code={Code} Reference={Reference} HttpStatus={HttpStatus}",
                stage, code, reference, httpStatus);
            return new(status, code, false, retry, diagnostic);
        }
        async Task<RatelDeskConnectionTestResult> FailureAsync(RatelDeskConnectionTestResult failure)
        {
            if (manualClaim is null) return failure;
            using var completion = new CancellationTokenSource(TimeSpan.FromSeconds(5), clock);
            using var completionToken = CancellationTokenSource.CreateLinkedTokenSource(ct, completion.Token);
            try { _ = await observations.CompleteReadinessCheckAsync(manualClaim, null, failure, completionToken.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return failure; }
            catch (Exception error) when (error is DbException or DbUpdateException or IOException or InvalidDataException or InvalidOperationException)
            {
                logger?.LogWarning("Receiver readiness cleanup failed Stage={Stage} Code={Code} Reference={Reference}",
                    stage, "receiver-persistence-unavailable", reference);
            }
            return failure;
        }
        try
        {
            if (persistReadiness)
            {
                manualClaim = await observations.BeginManualReadinessCheckAsync(state, token).ConfigureAwait(false);
                if (manualClaim is null)
                {
                    var concurrent = await connectors.GetAsync(state.TenantId, state.Id, token).ConfigureAwait(false);
                    if (concurrent is null) return Failure("connector-changed-during-readiness");
                    if (ConnectorChange(state, concurrent) is { } change) return Failure(change);
                    if (await ReuseObservationAsync(state, concurrent, includeQueueRouting, token).ConfigureAwait(false) is { } completed)
                        return completed;
                    manualClaim = await observations.BeginManualReadinessCheckAsync(concurrent, token).ConfigureAwait(false);
                    if (manualClaim is null) return Failure("connector-busy", retry: 5);
                }
                state = manualClaim;
            }
            stage = "paired-binding";
            var authentication = await references.GetAuthenticationAsync(state.TenantId, state.Id, token);
            var flowSource = await source.EnsureAsync(token);
            var peer = await bindings.CaptureAsync(state, authentication, flowSource, token);
            if (reconcile is not null && state.Readiness is { } previous && !PairingRatelDeskBindingResolver.SameApprovedRoute(previous.Peer, peer))
                return Failure("receiver-current-grant-rejected", RatelDeskConnectionTestStatus.AuthenticationRejected);
            stage = "receipt-token";
            var bearer = await bindings.GetBearerAsync(state, peer, "rateldesk.incident-receipts.read", token);
            stage = "receiver-capabilities";
            var capability = await transport.CapabilitiesAsync(peer, bearer, token);
            stage = "target-token";
            bearer = await bindings.GetBearerAsync(state, peer, "rateldesk.incident-targets.read", token);
            stage = "receiver-targets";
            await transport.ValidateTargetsAsync(peer, capability, bearer, token);
            // The current resolver rechecks local owner/source/profile after every network phase.
            stage = "create-token";
            await bindings.VerifyCredentialAsync(state, peer, "rateldesk.incidents.create", token);
            stage = "readiness-persistence";
            var after = await connectors.GetAsync(state.TenantId, state.Id, token);
            if (after is null) return await FailureAsync(Failure("connector-changed-during-readiness"));
            if (ConnectorChange(state, after) is { } changed) return await FailureAsync(Failure(changed));
            if (!persistReadiness && reconcile is null)
            {
                var current = await readiness.CurrentAsync(after, token).ConfigureAwait(false);
                return await WithQueueRoutingAsync(new(RatelDeskConnectionTestStatus.MappingValidated, "receiver-mapping-verified", current.Available)
                    { PersistedReadinessCode = current.Code }, after, peer, includeQueueRouting, token).ConfigureAwait(false);
            }
            var observed = new RatelDeskReadinessObservation(state.Revision, peer, capability, clock.GetUtcNow());
            var result = new RatelDeskConnectionTestResult(RatelDeskConnectionTestStatus.MappingValidated, "receiver-ready", true)
                { PersistedReadinessCode = "receiver-ready" };
            // Complete only the original claim. An intervening RowVersion can never be used as a new write fence.
            if (!(reconcile is null ? await observations.CompleteReadinessCheckAsync(state, observed, result, token) : await reconcile(observed, token)))
            {
                var latest = await connectors.GetAsync(state.TenantId, state.Id, token).ConfigureAwait(false);
                if (latest is null) return await FailureAsync(Failure("connector-changed-during-readiness"));
                if (ConnectorChange(state, latest) is { } change) return await FailureAsync(Failure(change));
                return await ReuseObservationAsync(state, latest, includeQueueRouting, token).ConfigureAwait(false)
                    ?? await FailureAsync(Failure("connector-busy", retry: 5));
            }
            return await WithQueueRoutingAsync(result, after, peer, includeQueueRouting, token).ConfigureAwait(false);
        }
        catch (RatelDeskReceiverReadException error)
        {
            var status = error.HttpStatus switch
            {
                401 or 403 => RatelDeskConnectionTestStatus.AuthenticationRejected,
                400 or 422 => RatelDeskConnectionTestStatus.MappingRejected,
                _ => RatelDeskConnectionTestStatus.Unavailable
            };
            return await FailureAsync(Failure(error.Code, status, error.HttpStatus, error.RetryAfter is null ? null :
                (int)Math.Clamp(Math.Ceiling(error.RetryAfter.Value.TotalSeconds), 1, 300)));
        }
        catch (UnauthorizedAccessException error)
        {
            return await FailureAsync(Failure(PairingReadinessDiagnostics.IsAllowedReason(error.Message) ? error.Message : "receiver-current-authority-denied",
                RatelDeskConnectionTestStatus.AuthenticationRejected));
        }
        catch (Exception error) when (error is InvalidDataException or IOException or JsonException or ArgumentException or InvalidOperationException or
            HttpRequestException or NetRatel.Shared.SystemPairing.PairingException or DbException or DbUpdateException)
        {
            var (code, status) = Classify(error);
            return await FailureAsync(Failure(code, status is 401 or 403 ? RatelDeskConnectionTestStatus.AuthenticationRejected :
                RatelDeskConnectionTestStatus.Unavailable, status));
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        { return await FailureAsync(Failure("receiver-readiness-timeout")); }
    }

    private static string? ConnectorChange(RatelDeskConnectorState before, RatelDeskConnectorState after)
    {
        if (after.Id != before.Id || after.TenantId != before.TenantId || after.Revision != before.Revision ||
            !RatelDeskConnectorSemantics.Equivalent(before.Configuration, after.Configuration))
            return "connector-changed-during-readiness";
        if (after.OwnerPrincipalId != before.OwnerPrincipalId) return "receiver-current-authority-denied";
        if (after.CredentialRevision != before.CredentialRevision || after.Authentication != before.Authentication)
            return "receiver-current-grant-rejected";
        return null;
    }

    private async Task<RatelDeskConnectionTestResult?> ReuseObservationAsync(RatelDeskConnectorState previous,
        RatelDeskConnectorState current, bool includeQueueRouting, CancellationToken ct)
    {
        if (current.Readiness is not { } observation ||
            previous.Readiness is { } prior && observation.TargetValidatedAtUtc <= prior.TargetValidatedAtUtc ||
            !(await readiness.CurrentAsync(current, ct).ConfigureAwait(false)).Available)
            return null;
        return await WithQueueRoutingAsync(new(RatelDeskConnectionTestStatus.MappingValidated, "receiver-ready", true)
            { PersistedReadinessCode = "receiver-ready" }, current, observation.Peer, includeQueueRouting, ct).ConfigureAwait(false);
    }

    private async Task<RatelDeskConnectionTestResult> WithQueueRoutingAsync(RatelDeskConnectionTestResult result,
        RatelDeskConnectorState connector, RatelDeskSemanticPeer peer, bool include, CancellationToken ct) =>
        include && transport is IRatelDeskQueueTransport queues
            ? result with { QueueRouting = await RatelDeskSupportGroupService.ProbeAsync(queues, bindings, connector, peer, clock, ct) }
            : result;

    private static (string Code, int? Status) Classify(Exception error)
    {
        // Only known scalar reasons cross the boundary. Exception text, URLs and token responses never do.
        var depth = 0;
        for (Exception? current = error; current is not null && depth++ < 8; current = current.InnerException)
        {
            if (current.Data["Pairing.NetworkPolicyRejected"] is true) return ("receiver-address-blocked", null);
            if (current is PairingException pairing && PairingReadinessDiagnostics.IsAllowedReason(pairing.Code))
                return (pairing.Code, pairing.StatusCode);
            if (current is InvalidDataException or InvalidOperationException or UnauthorizedAccessException && PairingReadinessDiagnostics.IsAllowedReason(current.Message))
                return (current.Message, null);
            if (current is AuthenticationException) return ("receiver-tls-unverified", null);
            if (current is SocketException socket && socket.SocketErrorCode is SocketError.HostNotFound or SocketError.TryAgain or SocketError.NoData)
                return ("receiver-dns-unavailable", null);
        }
        return error switch
        {
            JsonException => ("receiver-json-unverified", null),
            DbException or DbUpdateException => ("receiver-persistence-unavailable", null),
            HttpRequestException => ("receiver-transport-unavailable", null),
            IOException => ("receiver-response-interrupted", null),
            _ => ("receiver-readiness-unverified", null)
        };
    }

    public static RatelDeskConnectorAuthentication Parse(RatelDeskConnectorAuthenticationDto? value,
        RatelDeskConnectorAuthentication? existing = null)
    {
        if (value is null && existing?.Mode == RatelDeskAuthenticationMode.PairedSystem) return existing;
        if (value is { Mode: "pairing", ManagedLinkId: { } id } && Guid.TryParseExact(id, "D", out _)) return new(RatelDeskAuthenticationMode.PairedSystem, id);
        throw new ArgumentException("invalid-connector-authentication-reference");
    }

    public static RatelDeskConnectorAuthenticationDto ToDto(RatelDeskConnectorAuthentication? value) => new("pairing", value?.ManagedLinkId);
}
