using System.Threading.Channels;
using NetRatel.API.Gateway;
using NetRatel.Application.Presence;
using NetRatel.Infrastructure.Persistence;
using Npgsql;

namespace NetRatel.API.Endpoints.Client;

public static partial class AgentFileGatewayEndpoints
{
    private const long MaximumUploadBytes = 16L * 1024 * 1024 * 1024;
    private const string OutcomeUnknown = "outcome_unknown";
    private static readonly TimeSpan MutationFenceBudget = TimeSpan.FromSeconds(3);

    private static Task<GatewayCapabilityRouteResolution> ResolveFileMutationAsync(HttpContext http, ClientKey client,
        CancellationToken ct) => http.RequestServices.GetService<GatewayCapabilityRouter>() is { } router
        ? router.ResolveAsync(http, client, GatewayCapability.File, () => FileProblem("session_unavailable"), ct,
            forwardingFailed: () => FileProblem(OutcomeUnknown))
        : Task.FromResult(default(GatewayCapabilityRouteResolution));

    private static Task DispatchOnFileOwnerAsync(HttpContext http, GatewayCapabilityLease owner,
        IAgentFileGatewaySessionRegistry sessions, Func<IAgentFileRegistrationBoundMutations, Guid, CancellationToken, Task<Task>> enqueue,
        CancellationToken ct) => DispatchOnFileOwnerAsync<bool>(http, owner, sessions,
            async (bound, registration, token) => WithAcknowledgementAsync(await enqueue(bound, registration, token).ConfigureAwait(false)), ct);

    private static async Task<bool> WithAcknowledgementAsync(Task operation)
    {
        await operation.ConfigureAwait(false);
        return true;
    }

    private static async Task<TResult> DispatchOnFileOwnerAsync<TResult>(HttpContext http, GatewayCapabilityLease owner,
        IAgentFileGatewaySessionRegistry sessions,
        Func<IAgentFileRegistrationBoundMutations, Guid, CancellationToken, Task<Task<TResult>>> enqueue, CancellationToken ct)
    {
        if (sessions is not IAgentFileRegistrationBoundMutations bound)
            throw new AgentFileGatewaySessionUnavailableException(owner.Owner.Client);

        var directory = http.RequestServices.GetRequiredService<IGatewayCapabilityEnqueueFence>();
        Task<TResult>? queued = null;
        try
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
            deadline.CancelAfter(MutationFenceBudget);
            // Only the initial dispatch is protected by the database fence.
            // Streaming and waiting for the agent happen after its release.
            await directory.EnqueueOnCurrentAsync(owner, async token =>
            {
                token.ThrowIfCancellationRequested();
                queued = await enqueue(bound, owner.RegistrationId, ct).ConfigureAwait(false);
                return queued;
            }, deadline.Token).ConfigureAwait(false);
        }
        catch (Exception error) when ((queued is not null || !ct.IsCancellationRequested) &&
            error is NpgsqlException or TimeoutException or OperationCanceledException)
        {
            if (queued is not null)
                http.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger(nameof(AgentFileGatewayEndpoints))
                    .LogWarning("The File owner transaction ended after enqueue ({FailureType}).", error.GetType().Name);
        }

        if (queued is null) throw new AgentFileGatewaySessionUnavailableException(owner.Owner.Client);
        try
        {
            return await queued.ConfigureAwait(false);
        }
        catch (Exception error) when (error is AgentFileGatewaySessionUnavailableException or OperationCanceledException or ChannelClosedException ||
            error is IOException and not BadHttpRequestException)
        {
            throw new AgentFileGatewayOperationException(OutcomeUnknown);
        }
    }
}
