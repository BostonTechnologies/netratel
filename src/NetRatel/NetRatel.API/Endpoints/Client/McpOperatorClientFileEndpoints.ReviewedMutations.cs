using NetRatel.API.Gateway;
using NetRatel.Application.Operations;
using NetRatel.Application.Presence;
using NetRatel.Infrastructure.Persistence;
using Npgsql;

namespace NetRatel.API.Endpoints.Client;

public static partial class McpOperatorClientFileEndpoints
{
    private const string FilePlanPrefix = "f1_";
    private const string FileMutationPurpose = "file-mutation-registration/v1";
    private const string OutcomeUnknown = "outcome_unknown";
    private static readonly TimeSpan FileMutationDeliveryBudget = TimeSpan.FromSeconds(35);
    private static readonly TimeSpan FileMutationReceiptBudget = TimeSpan.FromSeconds(5);

    private static bool NeedsFileOwner(HttpContext http, string planToken) =>
        http.RequestServices.GetService<GatewayCapabilityRouter>() is not null || GatewayReviewedPlan.IsWrapped(FilePlanPrefix, planToken);

    private static async Task<(McpOperatorConfirmationPlan? Plan, IResult? Response)> CreateFileMutationPlanAsync(
        HttpContext http, McpOperatorFileRouteContext context, IMcpOperatorConfirmationService confirmations,
        string payloadHash, CancellationToken ct)
    {
        var route = await ResolveFileMutationRouteAsync(http, context, null, ct).ConfigureAwait(false);
        if (route.Response is { } response) return (null, response);

        try
        {
            var plan = await confirmations.CreatePlanAsync(new McpOperatorConfirmationPlanRequest(context.Decision,
                GatewayReviewedPlan.Bind(FileMutationPurpose, payloadHash, route.RegistrationId)), ct).ConfigureAwait(false);
            return (plan with { PlanToken = GatewayReviewedPlan.Wrap(FilePlanPrefix, plan.PlanToken, route.RegistrationId) }, null);
        }
        catch (ArgumentException)
        {
            return (null, Failure("confirmation_plan_invalid", context));
        }
    }

    private static async Task<ReviewedFileMutationApproval> ConfirmFileMutationPlanAsync(HttpContext http, McpOperatorFileRouteContext context,
        IMcpOperatorConfirmationService confirmations, string planToken, string idempotencyKey, string payloadHash,
        Func<McpOperatorConfirmationAdmission, IResult> replayResponse, CancellationToken ct)
    {
        if (!GatewayReviewedPlan.TryRead(FilePlanPrefix, planToken, out var storedToken, out var registration))
            return new(Response: Failure("confirmation_plan_invalid", context));

        var confirmationRequest = new McpOperatorConfirmationRequest(storedToken, idempotencyKey,
            GatewayReviewedPlan.Bind(FileMutationPurpose, payloadHash, registration), context.Decision);
        GatewayCapabilityLease? owner = null;
        if (NeedsFileOwner(http, planToken))
        {
            // A committed receipt is owned by the admitted actor and payload. It
            // remains replayable after a disconnect or registration replacement.
            var replay = await confirmations.ConfirmAsync(confirmationRequest with { ReplayOnly = true }, ct).ConfigureAwait(false);
            if (replay.FailureCode is { } replayFailure) return new(Response: Failure(replayFailure, context));
            if (replay.IsReplay) return new(Response: replayResponse(replay));
            if (registration is null || http.RequestServices.GetService<GatewayCapabilityRouter>() is null)
                return new(Response: Failure("confirmation_plan_stale", context));

            var route = await ResolveFileMutationRouteAsync(http, context, registration, ct).ConfigureAwait(false);
            if (route.Response is { } response) return new(Response: response);
            owner = route.Lease;
        }

        var confirmation = await confirmations.ConfirmAsync(confirmationRequest, ct).ConfigureAwait(false);
        if (confirmation.FailureCode is { } failure) return new(Response: Failure(failure, context));
        if (confirmation.IsReplay) return new(Response: replayResponse(confirmation));
        return confirmation.IsNewDispatch && confirmation.IdempotencyId is { } dispatchId
            ? new(dispatchId, owner)
            : new(Response: Failure("confirmation_plan_invalid", context));
    }

    private static async Task<GatewayCapabilityRouteResolution> ResolveFileMutationRouteAsync(HttpContext http,
        McpOperatorFileRouteContext context, Guid? expectedRegistration, CancellationToken ct)
    {
        if (http.RequestServices.GetService<GatewayCapabilityRouter>() is not { } router) return default;

        var client = new ClientKey(context.TenantId, context.AgentId);
        var route = await router.ResolveAsync(http, client, GatewayCapability.File, () => Failure("capability_unavailable", context),
            ct, expectedRegistration, () => Failure("confirmation_plan_stale", context)).ConfigureAwait(false);
        if (route.Response is not null) return route;

        var registry = http.RequestServices.GetRequiredService<IAgentFileGatewaySessionRegistry>();
        if (route.Lease is { } owner && registry is IAgentFileRegistrationBoundMutations &&
            registry.GetAvailability(client) is { } local && local.RegistrationId == owner.RegistrationId &&
            local.ConnectionId == owner.Owner.ConnectionId && local.ConnectionEpoch == (ulong)owner.Owner.Epoch)
            return route;

        return new(Response: Failure(expectedRegistration is null ? "capability_unavailable" : "confirmation_plan_stale", context));
    }

    private static async Task<IResult> ExecuteFileMutationAsync(HttpContext http, McpOperatorFileRouteContext context,
        IMcpOperatorRouteAdmission admission, IMcpOperatorConfirmationService confirmations, ReviewedFileMutationApproval admitted,
        Func<CancellationToken, Task<string?>> recheck, Func<CancellationToken, Task> executeDirect,
        Func<IAgentFileRegistrationBoundMutations, Guid, CancellationToken, Task<Task>> enqueue,
        Func<(IResult Response, string Receipt)> onSuccess, CancellationToken requestToken)
    {
        var owner = admitted.Owner;
        Task? queued = null;
        var completing = false;
        async Task SaveAsync(McpOperatorIdempotencyOutcome outcome, string receipt)
        {
            completing = true;
            using var save = new CancellationTokenSource(FileMutationReceiptBudget);
            await confirmations.CompleteAsync(admitted.DispatchId, outcome, receipt, save.Token).ConfigureAwait(false);
        }

        try
        {
            await RecordFileAcceptedAuditAsync(admission, context, requestToken).ConfigureAwait(false);
            if (await recheck(requestToken).ConfigureAwait(false) is { } before)
            {
                await SaveAsync(McpOperatorIdempotencyOutcome.Failed, before).ConfigureAwait(false);
                return Failure(before, context);
            }

            if (owner is null)
            {
                await executeDirect(requestToken).ConfigureAwait(false);
            }
            else
            {
                var fence = http.RequestServices.GetRequiredService<IGatewayCapabilityEnqueueFence>();
                var registry = (IAgentFileRegistrationBoundMutations)http.RequestServices.GetRequiredService<IAgentFileGatewaySessionRegistry>();
                var lifetime = http.RequestServices.GetRequiredService<IHostApplicationLifetime>();
                using var delivery = CancellationTokenSource.CreateLinkedTokenSource(lifetime.ApplicationStopping);
                delivery.CancelAfter(FileMutationDeliveryBudget);
                try
                {
                    // Once the frame has queued, use the bounded native delivery
                    // token. A lost HTTP response cannot cancel receipt handling.
                    await fence.EnqueueOnCurrentAsync(owner, async token =>
                    {
                        token.ThrowIfCancellationRequested();
                        queued = await enqueue(registry, owner.RegistrationId, delivery.Token).ConfigureAwait(false);
                        return queued;
                    }, requestToken).ConfigureAwait(false);
                }
                catch (Exception error) when (queued is not null && error is NpgsqlException or TimeoutException or OperationCanceledException)
                {
                    http.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger(nameof(McpOperatorClientFileEndpoints))
                        .LogWarning("The file mutation owner transaction ended after enqueue ({FailureType}).", error.GetType().Name);
                }
                if (queued is null)
                {
                    await SaveAsync(McpOperatorIdempotencyOutcome.Failed, "confirmation_plan_stale").ConfigureAwait(false);
                    return Failure("confirmation_plan_stale", context);
                }
                await queued.ConfigureAwait(false);
            }

            var result = onSuccess();
            await SaveAsync(McpOperatorIdempotencyOutcome.Succeeded, result.Receipt).ConfigureAwait(false);
            if (await recheck(requestToken).ConfigureAwait(false) is { } after) return Failure(after, context);
            return result.Response;
        }
        catch (McpOperatorAdmissionRejectedException rejection) when (!completing)
        {
            await SaveAsync(McpOperatorIdempotencyOutcome.Failed, rejection.FailureCode).ConfigureAwait(false);
            return Failure(rejection.FailureCode, context);
        }
        catch (AgentFileGatewayOperationException error) when (!completing && error.Code != OutcomeUnknown)
        {
            await SaveAsync(McpOperatorIdempotencyOutcome.Failed, error.Code).ConfigureAwait(false);
            return GatewayFailure(error.Code, context);
        }
        catch (AgentFileGatewaySessionUnavailableException) when (!completing && queued is null)
        {
            var code = owner is null ? "session_unavailable" : "confirmation_plan_stale";
            await SaveAsync(McpOperatorIdempotencyOutcome.Failed, code).ConfigureAwait(false);
            return owner is null ? GatewayFailure(code, context) : Failure(code, context);
        }
        catch (Exception error) when (!completing && (queued is not null || error is AgentFileGatewayOperationException { Code: OutcomeUnknown }))
        {
            http.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger(nameof(McpOperatorClientFileEndpoints))
                .LogWarning("The file mutation ended without a confirmed outcome ({FailureType}).", error.GetType().Name);
            await SaveAsync(McpOperatorIdempotencyOutcome.Unknown, OutcomeUnknown).ConfigureAwait(false);
            return GatewayFailure(OutcomeUnknown, context);
        }
        catch (OperationCanceledException) when (!completing)
        {
            await SaveAsync(McpOperatorIdempotencyOutcome.Failed, "dispatch_cancelled").ConfigureAwait(false);
            throw;
        }
        catch when (!completing)
        {
            await SaveAsync(McpOperatorIdempotencyOutcome.Failed, "dispatch_failed").ConfigureAwait(false);
            throw;
        }
    }

    private readonly record struct ReviewedFileMutationApproval(Guid DispatchId = default,
        GatewayCapabilityLease? Owner = null, IResult? Response = null);
}
