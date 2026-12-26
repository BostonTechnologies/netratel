using Microsoft.AspNetCore.Mvc;
using NetRatel.API.Gateway;
using NetRatel.Akka.Observability;
using NetRatel.Application.Presence;
using NetRatel.Infrastructure.Identity.Authorization;
using NetRatel.Shared.Contracts.FileSystem;

namespace NetRatel.API.Endpoints.Client;

public static partial class AgentFileGatewayEndpoints
{
    private static async Task<IResult> RootsAsync(int tenantId, Guid agentId, HttpContext http,
        IServiceProvider services, CancellationToken cancellationToken)
    {
        var authorization = await AuthorizeTargetAsync(tenantId, agentId, NetRatelPermissions.FileRead, http, services, cancellationToken);
        if (authorization is { } rejection) return rejection;
        try
        {
            var sessions = services.GetRequiredService<IAgentFileGatewaySessionRegistry>();
            var target = new ClientKey(tenantId, agentId);
            var accessPolicy = IsInteractiveFileAccount(http) ? GatewayFileAccessPolicy.Interactive : null;
            var route = await ResolveFileReadAsync(http, target, cancellationToken).ConfigureAwait(false);
            if (route.Response is { } response) return response;

            var roots = await (route.RegistrationId is { } registration
                ? BoundReads(sessions, target).RootsAsync(target, registration, accessPolicy, cancellationToken)
                : accessPolicy is not null ? sessions.RootsAsync(target, accessPolicy, cancellationToken)
                    : sessions.RootsAsync(target, cancellationToken)).ConfigureAwait(false);
            return Results.Ok(new GatewayFileSystemListResponse(tenantId, agentId, "", Authority,
                roots.Select(entry => new GatewayFileSystemEntryDto(entry.Name, entry.FullPath, true, 0)).ToArray()));
        }
        catch (AgentFileGatewayOperationException exception) { return FileProblem(exception.Code); }
        catch (AgentFileGatewaySessionUnavailableException) { return FileProblem("session_unavailable"); }
    }

    private static async Task<IResult> StatEntryAsync(int tenantId, Guid agentId, [FromQuery] string path,
        HttpContext http, IServiceProvider services, CancellationToken cancellationToken)
    {
        var authorization = await AuthorizeTargetAsync(tenantId, agentId, NetRatelPermissions.FileRead, http, services, cancellationToken);
        if (authorization is { } rejection) return rejection;
        if (!RemoteFilePath.TryNormalizeDirectory(path, out path)) return FileProblem("invalid_path");
        try
        {
            var sessions = services.GetRequiredService<IAgentFileGatewaySessionRegistry>();
            var client = new ClientKey(tenantId, agentId);
            var route = await ResolveFileReadAsync(http, client, cancellationToken).ConfigureAwait(false);
            if (route.Response is { } forwarded) return forwarded;
            var policy = IsInteractiveFileAccount(http) ? GatewayFileAccessPolicy.Interactive : null;
            var stat = await (route.RegistrationId is { } registration
                ? BoundReads(sessions, client).StatAsync(client, registration, path, policy, cancellationToken)
                : policy is not null ? sessions.StatAsync(client, path, policy, cancellationToken)
                    : sessions.StatAsync(client, path, cancellationToken)).ConfigureAwait(false);
            return Results.Ok(new GatewayFileSystemStatResponse(tenantId, agentId, stat.FullPath, stat.IsDirectory,
                stat.SizeBytes, stat.LastModifiedUtc, stat.CreatedUtc, stat.ObservedVersion,
                ReadAvailability(sessions, client, route.RegistrationId)?.NegotiatedCapabilities.Contains("file-read-range-v1") == true));
        }
        catch (AgentFileGatewayOperationException exception) { return FileProblem(exception.Code); }
        catch (AgentFileGatewaySessionUnavailableException) { return FileProblem("session_unavailable"); }
    }

    private static async Task<IResult> MutateEntriesAsync(int tenantId, Guid agentId, GatewayFileSystemMutationRequest request,
        HttpContext http, IHostEnvironment environment, IServiceProvider services, CancellationToken cancellationToken)
    {
        if (request.Operation is not ("create_file" or "move" or "delete") || request.Items is null || request.Items.Count is 0 or > 128)
            return FileProblem("invalid_dispatch");
        var permission = request.Operation == "delete" ? NetRatelPermissions.FileDelete : NetRatelPermissions.FileWrite;
        var authorization = await AuthorizeTargetAsync(tenantId, agentId, permission, http, services, cancellationToken);
        if (authorization is { } rejection) return rejection;
        if (request.Operation == "move" && !await HasTargetPermissionAsync(tenantId, agentId, NetRatelPermissions.FileDelete, http, services, cancellationToken)) return FileProblem("file_permission_denied");

        // Preflight the complete selection before dispatching any item. Native
        // validation remains authoritative; the batch is explicitly not atomic.
        var items = new List<GatewayFileSystemMutationItem>();
        foreach (var item in request.Items)
        {
            if (!RemoteFilePath.TryNormalizeDirectory(item.Path, out var path) || !RemoteFilePath.TryGetDirectoryParent(path, out _))
                return FileProblem("protected_path");
            string? destination = null;
            if (request.Operation == "move" &&
                (!RemoteFilePath.TryNormalizeDirectory(item.DestinationPath, out destination) ||
                 !RemoteFilePath.TryGetDirectoryParent(destination, out _) || IsInvalidMoveDestination(path, destination)))
                return FileProblem("invalid_destination");
            if (items.Any(other => RemoteFilePath.IsWithin(path, other.Path) || RemoteFilePath.IsWithin(other.Path, path)))
                return FileProblem("overlapping_selection");
            items.Add(new(path, destination));
        }
        if (request.Operation == "move" && items.Any(item => items.Any(other =>
                !ReferenceEquals(item, other) && RemoteFilePath.IsWithin(item.DestinationPath!, other.Path)))) return FileProblem("invalid_destination");

        var client = new ClientKey(tenantId, agentId);
        var route = await ResolveFileMutationAsync(http, client, cancellationToken).ConfigureAwait(false);
        if (route.Response is { } response) return response;
        var sessions = services.GetRequiredService<IAgentFileGatewaySessionRegistry>();
        var useNativeRoots = IsInteractiveFileAccount(http);
        var outcomes = new List<GatewayFileSystemMutationResult>();
        var stop = false;
        foreach (var item in items)
        {
            if (stop || cancellationToken.IsCancellationRequested)
            {
                outcomes.Add(new(item.Path, item.DestinationPath, "cancelled", "not_dispatched"));
                continue;
            }
            RemoteFilePath.TryGetDirectoryParent(item.Path, out var parent);
            var policy = new GatewayFileAccessPolicy([parent]) { UseNativeRoots = useNativeRoots };
            using var activity = NetRatelAkkaTelemetry.StartAuthorityActivity(Feature, Authority, request.Operation, environment.EnvironmentName);
            activity?.SetTag("file.batch.items", items.Count);
            activity?.SetTag("enduser.id", http.User.Identity?.Name);
            try
            {
                long affected;
                if (request.Operation == "delete" && !request.Recursive)
                {
                    if (route.Lease is { } owner)
                        await DispatchOnFileOwnerAsync(http, owner, sessions,
                            (bound, registration, token) => bound.DeleteAsync(client, registration, item.Path, policy, token),
                            cancellationToken).ConfigureAwait(false);
                    else
                        await sessions.DeleteAsync(client, item.Path, policy, cancellationToken).ConfigureAwait(false);
                    affected = 1;
                }
                else
                {
                    GatewayFileMoveCopyAccessPolicy? movePolicy = null;
                    if (item.DestinationPath is { } destination)
                    {
                        RemoteFilePath.TryGetDirectoryParent(destination, out var destinationParent);
                        movePolicy = new([parent], [destinationParent]);
                    }
                    var operation = request.Operation switch
                    { "move" => "move_entry", "delete" => "delete_recursive", _ => "create_file" };
                    affected = await (route.Lease is { } owner
                        ? DispatchOnFileOwnerAsync<long>(http, owner, sessions, (bound, registration, token) => bound.MutateEntryAsync(
                            client, registration, operation, item.Path, item.DestinationPath, policy, movePolicy, token), cancellationToken)
                        : sessions.MutateEntryAsync(client, operation, item.Path, item.DestinationPath, policy, movePolicy, cancellationToken))
                        .ConfigureAwait(false);
                }
                outcomes.Add(new(item.Path, item.DestinationPath, "completed", AffectedEntries: affected));
                NetRatelAkkaTelemetry.RecordAuthorityEvent(Feature, Authority, environment.EnvironmentName);
            }
            catch (AgentFileGatewayOperationException exception)
            {
                outcomes.Add(new(item.Path, item.DestinationPath, exception.Code == OutcomeUnknown ? "unknown" :
                    exception.Code == "cancelled" ? "cancelled" : "failed", exception.Code, exception.AffectedEntries));
                stop = exception.Code == OutcomeUnknown;
                NetRatelAkkaTelemetry.RecordAuthorityFailure(Feature, Authority, environment.EnvironmentName);
            }
            catch (Exception exception) when (route.Lease is not null &&
                (exception is AgentFileGatewaySessionUnavailableException or OperationCanceledException))
            {
                outcomes.Add(new(item.Path, item.DestinationPath, "cancelled", "not_dispatched"));
                stop = true;
                NetRatelAkkaTelemetry.RecordAuthorityFailure(Feature, Authority, environment.EnvironmentName);
            }
            catch (Exception exception) when (exception is AgentFileGatewaySessionUnavailableException or OperationCanceledException)
            {
                outcomes.Add(new(item.Path, item.DestinationPath, "unknown", "connection_lost_or_cancelled"));
                stop = true;
                NetRatelAkkaTelemetry.RecordAuthorityFailure(Feature, Authority, environment.EnvironmentName);
            }
        }
        return Results.Ok(new GatewayFileSystemMutationResponse(outcomes));
    }

    private static bool IsInvalidMoveDestination(string source, string destination) =>
        RemoteFilePath.IsWithin(destination, source) && !(RemoteFilePath.IsWindows(source) &&
            !string.Equals(source, destination, StringComparison.Ordinal) && string.Equals(source, destination, StringComparison.OrdinalIgnoreCase));
}
