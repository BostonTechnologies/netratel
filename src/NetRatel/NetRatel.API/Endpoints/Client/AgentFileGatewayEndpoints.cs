using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using NetRatel.API.Gateway;
using NetRatel.API.Middleware;
using NetRatel.API.Security;
using NetRatel.API.Security.Authorization;
using NetRatel.API.Security.Local;
using NetRatel.Akka.Observability;
using NetRatel.Application.Agents;
using NetRatel.Application.Presence;
using NetRatel.Infrastructure.Identity.Authorization;
using NetRatel.Infrastructure.Persistence;
using NetRatel.Shared.Contracts.Access;
using NetRatel.Shared.Contracts.FileSystem;

namespace NetRatel.API.Endpoints.Client;

/// <summary>
/// Agent-ID keyed V2 file endpoints.
/// </summary>
public static partial class AgentFileGatewayEndpoints
{
    internal const string EntryMutationPolicy = "FileEntryMutator";
    private const int DefaultPageSize = 128;
    private const string Authority = "akka";
    private const string Feature = "file-browser";

    public static IEndpointRouteBuilder MapAgentFileGatewayEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/v2/agents/{tenantId:int}/{agentId:guid}/filesystem")
            .WithTags("Gateway Filesystem")
            .AddEndpointFilter(LocalCookieMutationFilter.InvokeAsync);

        group.MapGet("", ListAsync).RequireAuthorization("FileReader")
            .WithMetadata(new GatewayCapabilityReadRoute(GatewayCapability.File));
        group.MapGet("/file", ReadAsync).RequireAuthorization("FileReader")
            .WithMetadata(new GatewayCapabilityReadRoute(GatewayCapability.File));
        group.MapPut("/file", WriteAsync).RequireAuthorization("FileWriter")
            .WithMetadata(new GatewayFileMutationRoute());
        group.MapPost("/directory", CreateDirectoryAsync).RequireAuthorization("FileWriter")
            .WithMetadata(new GatewayCapabilityPostRoute(GatewayCapability.File, 32 * 1024));
        group.MapDelete("/directory", DeleteDirectoryAsync).RequireAuthorization("FileDeleter")
            .WithMetadata(new GatewayFileMutationRoute());
        group.MapGet("/stat", StatEntryAsync).RequireAuthorization("FileReader")
            .WithMetadata(new GatewayCapabilityReadRoute(GatewayCapability.File));
        group.MapGet("/roots", RootsAsync).RequireAuthorization("FileReader")
            .WithMetadata(new GatewayCapabilityReadRoute(GatewayCapability.File));
        // The longest valid 128-entry selection can contain escaped source and destination names.
        group.MapPost("/entries", MutateEntriesAsync).RequireAuthorization(EntryMutationPolicy)
            .WithMetadata(new GatewayCapabilityPostRoute(GatewayCapability.File, 8 * 1024 * 1024, 64 * 1024));
        group.MapMethods("/content", ["GET", "HEAD"], ReadContentAsync).RequireAuthorization("FileReader")
            .WithMetadata(new GatewayCapabilityReadRoute(GatewayCapability.File, AllowHead: true));
        group.MapPut("/content", WriteContentAsync).RequireAuthorization("FileWriter")
            .WithMetadata(new GatewayFileMutationRoute(MaximumUploadBytes));
        return app;
    }

    // The handler checks the operation-specific grants after binding the batch.
    internal static void ConfigureEntryMutationPolicy(AuthorizationPolicyBuilder policy) =>
        policy.RequireAuthenticatedUser().RequireAssertion(context =>
            IntegrationCredentialAuthorizationBoundary.AllowsDefaultAuthenticatedRoute(context.User));

    private static Task<GatewayCapabilityRouteResolution> ResolveFileReadAsync(HttpContext http, ClientKey client,
        CancellationToken cancellationToken) =>
        http.RequestServices.GetService<GatewayCapabilityRouter>() is { } router
            ? router.ResolveAsync(http, client, GatewayCapability.File, () => FileProblem("session_unavailable"), cancellationToken)
            : Task.FromResult(default(GatewayCapabilityRouteResolution));

    private static IAgentFileRegistrationBoundReads BoundReads(IAgentFileGatewaySessionRegistry sessions, ClientKey client) =>
        sessions as IAgentFileRegistrationBoundReads ?? throw new AgentFileGatewaySessionUnavailableException(client);

    private static GatewayFileGatewayAvailability? ReadAvailability(IAgentFileGatewaySessionRegistry sessions,
        ClientKey client, Guid? registration) =>
        registration is { } expected ? BoundReads(sessions, client).GetAvailability(client, expected) : sessions.GetAvailability(client);

    private static async Task<IResult> ListAsync(
        int tenantId,
        Guid agentId,
        [FromQuery] string path,
        [FromQuery] int? pageSize,
        HttpContext http,
        IHostEnvironment environment,
        IServiceProvider services,
        CancellationToken cancellationToken)
    {
        var authorization = await AuthorizeTargetAsync(tenantId, agentId, NetRatelPermissions.FileRead, http, services, cancellationToken).ConfigureAwait(false);
        if (authorization is { } rejection) return rejection;
        if (!IsAllowedPath(path))
        {
            return FileProblem("invalid_path");
        }

        NetRatelAkkaTelemetry.RecordAuthorityRequest(Feature, Authority, environment.EnvironmentName);
        using var activity = NetRatelAkkaTelemetry.StartAuthorityActivity(
            Feature, Authority, "list", environment.EnvironmentName);
        try
        {
            var sessions = services.GetRequiredService<IAgentFileGatewaySessionRegistry>();
            var target = new ClientKey(tenantId, agentId);
            var route = await ResolveFileReadAsync(http, target, cancellationToken).ConfigureAwait(false);
            if (route.Response is { } forwarded) return forwarded;
            var policy = IsInteractiveFileAccount(http) ? GatewayFileAccessPolicy.Interactive : null;
            var limit = pageSize ?? DefaultPageSize;
            var entries = await (route.RegistrationId is { } registration
                ? BoundReads(sessions, target).ListAsync(target, registration, path, limit, policy, cancellationToken)
                : policy is not null ? sessions.ListAsync(target, path, limit, policy, cancellationToken)
                    : sessions.ListAsync(target, path, limit, cancellationToken)).ConfigureAwait(false);
            NetRatelAkkaTelemetry.RecordAuthorityEvent(Feature, Authority, environment.EnvironmentName);
            var capabilities = ReadAvailability(sessions, target, route.RegistrationId)?.NegotiatedCapabilities ?? [];
            var canWrite = await HasTargetPermissionAsync(tenantId, agentId, NetRatelPermissions.FileWrite, http, services, cancellationToken);
            var canDelete = await HasTargetPermissionAsync(tenantId, agentId, NetRatelPermissions.FileDelete, http, services, cancellationToken);
            var conditionalUpload = capabilities.Contains("file-write-conditional-v1", StringComparer.Ordinal);
            return Results.Ok(new GatewayFileSystemListResponse(
                tenantId,
                agentId,
                path,
                Authority,
                entries.Select(entry => new GatewayFileSystemEntryDto(entry.Name, entry.FullPath, entry.IsDirectory, entry.SizeBytes)
                {
                    CreatedUtc = entry.CreatedUtc,
                    LastModifiedUtc = entry.LastModifiedUtc
                }).ToArray())
            {
                CanWriteFiles = canWrite && (canDelete || conditionalUpload),
                CanCreateDirectory = canWrite && capabilities.Contains("file-create-directory-v1", StringComparer.Ordinal),
                CanDeleteDirectory = canDelete && capabilities.Contains("file-delete-directory-v1", StringComparer.Ordinal),
                Capabilities = new GatewayFileSystemCapabilities
                {
                    Stat = capabilities.Contains("file-stat-v1"),
                    CreateFile = canWrite && capabilities.Contains("file-create-v1"),
                    MoveEntry = canWrite && canDelete && capabilities.Contains("file-move-entry-v1"),
                    DeleteFile = canDelete && capabilities.Contains("file-delete-v1"),
                    DeleteRecursive = canDelete && capabilities.Contains("file-delete-recursive-v1"),
                    ReadRange = capabilities.Contains("file-read-range-v1"),
                    ConditionalUpload = canWrite && conditionalUpload,
                    ReplaceFile = canWrite && canDelete && conditionalUpload
                }
            });
        }
        catch (AgentFileGatewaySessionUnavailableException)
        {
            NetRatelAkkaTelemetry.RecordAuthorityFailure(Feature, Authority, environment.EnvironmentName);
            return FileProblem("session_unavailable");
        }
        catch (AgentFileGatewayOperationException exception)
        {
            NetRatelAkkaTelemetry.RecordAuthorityFailure(Feature, Authority, environment.EnvironmentName);
            return FileProblem(exception.Code);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            NetRatelAkkaTelemetry.RecordAuthorityFailure(Feature, Authority, environment.EnvironmentName);
            return Results.StatusCode(StatusCodes.Status499ClientClosedRequest);
        }
        catch (OperationCanceledException)
        {
            NetRatelAkkaTelemetry.RecordAuthorityFailure(Feature, Authority, environment.EnvironmentName);
            return FileProblem("session_unavailable");
        }
        catch
        {
            NetRatelAkkaTelemetry.RecordAuthorityFailure(Feature, Authority, environment.EnvironmentName);
            throw;
        }
    }

    private static async Task ReadAsync(
        int tenantId,
        Guid agentId,
        [FromQuery] string path,
        HttpContext context,
        IHostEnvironment environment,
        IServiceProvider services,
        CancellationToken cancellationToken)
    {
        var response = context.Response;
        var authorization = await AuthorizeTargetAsync(tenantId, agentId, NetRatelPermissions.FileRead, context, services, cancellationToken).ConfigureAwait(false);
        if (authorization is { } rejection)
        {
            await rejection.ExecuteAsync(context).ConfigureAwait(false);
            return;
        }
        if (!IsAllowedPath(path))
        {
            await FileProblem("invalid_path").ExecuteAsync(context).ConfigureAwait(false);
            return;
        }

        NetRatelAkkaTelemetry.RecordAuthorityRequest(Feature, Authority, environment.EnvironmentName);
        using var activity = NetRatelAkkaTelemetry.StartAuthorityActivity(
            Feature, Authority, "read", environment.EnvironmentName);
        GatewayFileReadOperation? operation = null;
        var completed = false;
        try
        {
            var sessions = services.GetRequiredService<IAgentFileGatewaySessionRegistry>();
            var target = new ClientKey(tenantId, agentId);
            var route = await ResolveFileReadAsync(context, target, cancellationToken).ConfigureAwait(false);
            if (route.Response is { } forwarded) { await forwarded.ExecuteAsync(context).ConfigureAwait(false); return; }
            var policy = IsInteractiveFileAccount(context) ? GatewayFileAccessPolicy.Interactive : null;
            operation = await (route.RegistrationId is { } registration
                ? BoundReads(sessions, target).ReadAsync(target, registration, path, policy, cancellationToken)
                : policy is not null ? sessions.ReadAsync(target, path, policy, cancellationToken)
                    : sessions.ReadAsync(target, path, cancellationToken)).ConfigureAwait(false);
            NetRatelAkkaTelemetry.RecordAuthorityEvent(Feature, Authority, environment.EnvironmentName);
            response.StatusCode = StatusCodes.Status200OK;
            response.ContentType = "application/octet-stream";
            response.Headers.ContentDisposition = "attachment";
            await using var chunks = operation.Chunks.ReadAllAsync(cancellationToken).GetAsyncEnumerator(cancellationToken);
            var hasChunk = await chunks.MoveNextAsync();
            while (hasChunk)
            {
                var current = chunks.Current;
                hasChunk = await chunks.MoveNextAsync();
                if (!hasChunk) await operation.Completion.ConfigureAwait(false);
                await response.Body.WriteAsync(current, cancellationToken).ConfigureAwait(false);
                await response.Body.FlushAsync(cancellationToken).ConfigureAwait(false);
            }

            await operation.Completion.ConfigureAwait(false);
            completed = true;
        }
        catch (AgentFileGatewaySessionUnavailableException)
        {
            NetRatelAkkaTelemetry.RecordAuthorityFailure(Feature, Authority, environment.EnvironmentName);
            await WriteFileProblemAsync(context, "session_unavailable").ConfigureAwait(false);
        }
        catch (AgentFileGatewayOperationException exception)
        {
            NetRatelAkkaTelemetry.RecordAuthorityFailure(Feature, Authority, environment.EnvironmentName);
            await WriteFileProblemAsync(context, exception.Code).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            NetRatelAkkaTelemetry.RecordAuthorityFailure(Feature, Authority, environment.EnvironmentName);
            if (operation is not null)
            {
                await operation.CancelAsync("operator_download_cancelled", CancellationToken.None).ConfigureAwait(false);
            }
            if (response.HasStarted) context.Abort();
            else response.StatusCode = StatusCodes.Status499ClientClosedRequest;
        }
        catch
        {
            NetRatelAkkaTelemetry.RecordAuthorityFailure(Feature, Authority, environment.EnvironmentName);
            throw;
        }
        finally
        {
            if (operation is not null && !completed && !cancellationToken.IsCancellationRequested)
            {
                await operation.CancelAsync("operator_download_ended", CancellationToken.None).ConfigureAwait(false);
            }
        }
    }

    private static async Task<IResult> WriteAsync(
        int tenantId,
        Guid agentId,
        [FromQuery] string path,
        HttpContext http,
        IHostEnvironment environment,
        IServiceProvider services,
        CancellationToken cancellationToken)
    {
        var authorization = await AuthorizeTargetAsync(tenantId, agentId, NetRatelPermissions.FileWrite, http, services, cancellationToken).ConfigureAwait(false);
        if (authorization is { } rejection) return rejection;
        if (!IsAllowedPath(path))
        {
            return FileProblem("invalid_path");
        }

        var target = new ClientKey(tenantId, agentId);
        var canReplace = await HasTargetPermissionAsync(tenantId, agentId, NetRatelPermissions.FileDelete, http, services, cancellationToken);
        var route = await ResolveFileMutationAsync(http, target, cancellationToken).ConfigureAwait(false);
        if (route.Response is { } response) return response;

        NetRatelAkkaTelemetry.RecordAuthorityRequest(Feature, Authority, environment.EnvironmentName);
        using var activity = NetRatelAkkaTelemetry.StartAuthorityActivity(
            Feature, Authority, "write", environment.EnvironmentName);
        try
        {
            var sessions = services.GetRequiredService<IAgentFileGatewaySessionRegistry>();
            var interactive = IsInteractiveFileAccount(http);
            if (route.Lease is { } owner)
            {
                var policy = interactive ? GatewayFileAccessPolicy.Interactive : null;
                await DispatchOnFileOwnerAsync(http, owner, sessions, (bound, registration, token) => canReplace
                    ? bound.WriteAsync(target, registration, path, http.Request.Body, policy, token)
                    : bound.WriteConditionalAsync(target, registration, path, http.Request.Body, true, "", policy, token),
                    cancellationToken).ConfigureAwait(false);
            }
            else if (canReplace)
            {
                await (interactive
                    ? sessions.WriteAsync(target, path, http.Request.Body, GatewayFileAccessPolicy.Interactive, cancellationToken)
                    : sessions.WriteAsync(target, path, http.Request.Body, cancellationToken)).ConfigureAwait(false);
            }
            else
            {
                var availability = sessions.GetAvailability(target);
                if (availability is null) return FileProblem("session_unavailable");
                if (!availability.NegotiatedCapabilities.Contains("file-write-conditional-v1", StringComparer.Ordinal))
                    return FileProblem("capability_unavailable");
                await (interactive
                    ? sessions.WriteConditionalAsync(target, path, http.Request.Body, true, "", GatewayFileAccessPolicy.Interactive, cancellationToken)
                    : sessions.WriteConditionalAsync(target, path, http.Request.Body, true, "", cancellationToken)).ConfigureAwait(false);
            }
            NetRatelAkkaTelemetry.RecordAuthorityEvent(Feature, Authority, environment.EnvironmentName);
            return Results.Ok(new GatewayFileSystemWriteResponse(tenantId, agentId, path, Authority));
        }
        catch (AgentFileGatewaySessionUnavailableException)
        {
            NetRatelAkkaTelemetry.RecordAuthorityFailure(Feature, Authority, environment.EnvironmentName);
            return FileProblem("session_unavailable");
        }
        catch (AgentFileGatewayOperationException exception)
        {
            NetRatelAkkaTelemetry.RecordAuthorityFailure(Feature, Authority, environment.EnvironmentName);
            return FileProblem(exception.Code);
        }
        catch (BadHttpRequestException exception) when (exception.StatusCode == StatusCodes.Status413PayloadTooLarge)
        {
            NetRatelAkkaTelemetry.RecordAuthorityFailure(Feature, Authority, environment.EnvironmentName);
            return Results.StatusCode(StatusCodes.Status413PayloadTooLarge);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            NetRatelAkkaTelemetry.RecordAuthorityFailure(Feature, Authority, environment.EnvironmentName);
            return Results.StatusCode(StatusCodes.Status499ClientClosedRequest);
        }
        catch (OperationCanceledException)
        {
            NetRatelAkkaTelemetry.RecordAuthorityFailure(Feature, Authority, environment.EnvironmentName);
            return FileProblem("session_unavailable");
        }
        catch
        {
            NetRatelAkkaTelemetry.RecordAuthorityFailure(Feature, Authority, environment.EnvironmentName);
            throw;
        }
    }

    private static Task<IResult> CreateDirectoryAsync(int tenantId, Guid agentId,
        GatewayFileSystemCreateDirectoryRequest request, HttpContext http, IHostEnvironment environment,
        IServiceProvider services, CancellationToken cancellationToken)
    {
        if (!RemoteFilePath.TryJoinDirectory(request.ParentPath, request.Name, out var path) ||
            !RemoteFilePath.TryGetDirectoryParent(path, out var parent))
            return Task.FromResult(FileProblem("invalid_folder_name"));

        return MutateDirectoryAsync(tenantId, agentId, path, parent, "create_directory", NetRatelPermissions.FileWrite,
            http, environment, services, cancellationToken);
    }

    private static Task<IResult> DeleteDirectoryAsync(int tenantId, Guid agentId, [FromQuery] string path,
        HttpContext http, IHostEnvironment environment, IServiceProvider services, CancellationToken cancellationToken)
    {
        if (!RemoteFilePath.TryNormalizeDirectory(path, out var normalizedPath))
            return Task.FromResult(FileProblem("invalid_path"));
        if (!RemoteFilePath.TryGetDirectoryParent(normalizedPath, out var parent))
            return Task.FromResult(FileProblem("protected_path"));

        return MutateDirectoryAsync(tenantId, agentId, normalizedPath, parent, "delete_directory", NetRatelPermissions.FileDelete,
            http, environment, services, cancellationToken);
    }

    private static async Task<IResult> MutateDirectoryAsync(int tenantId, Guid agentId, string path, string parent,
        string operation, string permission, HttpContext http, IHostEnvironment environment,
        IServiceProvider services, CancellationToken cancellationToken)
    {
        var authorization = await AuthorizeTargetAsync(tenantId, agentId, permission, http, services, cancellationToken).ConfigureAwait(false);
        if (authorization is { } rejection) return rejection;
        var target = new ClientKey(tenantId, agentId);
        var route = await ResolveFileMutationAsync(http, target, cancellationToken).ConfigureAwait(false);
        if (route.Response is { } response) return response;
        NetRatelAkkaTelemetry.RecordAuthorityRequest(Feature, Authority, environment.EnvironmentName);
        using var activity = NetRatelAkkaTelemetry.StartAuthorityActivity(Feature, Authority, operation, environment.EnvironmentName);
        try
        {
            var sessions = services.GetRequiredService<IAgentFileGatewaySessionRegistry>();
            // The selected existing parent is the physical boundary for a UI/CLI
            // folder operation. The native agent resolves links at that machine.
            var policy = new GatewayFileAccessPolicy([parent]) { UseNativeRoots = IsInteractiveFileAccount(http) };
            if (route.Lease is { } owner)
                await DispatchOnFileOwnerAsync(http, owner, sessions, (bound, registration, token) => operation == "create_directory"
                    ? bound.CreateDirectoryAsync(target, registration, path, policy, token)
                    : bound.DeleteDirectoryAsync(target, registration, path, policy, token), cancellationToken).ConfigureAwait(false);
            else if (operation == "create_directory")
                await sessions.CreateDirectoryAsync(target, path, policy, cancellationToken).ConfigureAwait(false);
            else
                await sessions.DeleteDirectoryAsync(target, path, policy, cancellationToken).ConfigureAwait(false);
            NetRatelAkkaTelemetry.RecordAuthorityEvent(Feature, Authority, environment.EnvironmentName);
            return Results.Ok(new GatewayFileSystemWriteResponse(tenantId, agentId, path, Authority));
        }
        catch (AgentFileGatewaySessionUnavailableException)
        {
            NetRatelAkkaTelemetry.RecordAuthorityFailure(Feature, Authority, environment.EnvironmentName);
            return FileProblem("session_unavailable");
        }
        catch (AgentFileGatewayOperationException exception)
        {
            NetRatelAkkaTelemetry.RecordAuthorityFailure(Feature, Authority, environment.EnvironmentName);
            return FileProblem(exception.Code);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            NetRatelAkkaTelemetry.RecordAuthorityFailure(Feature, Authority, environment.EnvironmentName);
            return Results.StatusCode(StatusCodes.Status499ClientClosedRequest);
        }
        catch (OperationCanceledException)
        {
            NetRatelAkkaTelemetry.RecordAuthorityFailure(Feature, Authority, environment.EnvironmentName);
            return FileProblem("session_unavailable");
        }
    }

    private static async Task<IResult?> AuthorizeTargetAsync(
        int tenantId, Guid agentId, string permission, HttpContext http, IServiceProvider services, CancellationToken cancellationToken)
    {
        if (http.Items.ContainsKey(McpOperatorDelegationMiddleware.HttpContextItemKey) ||
            http.User.HasClaim("integration_credential_purpose", "http_mcp"))
            return FileProblem("file_permission_denied");

        if (!await HasTargetPermissionAsync(tenantId, agentId, permission, http, services, cancellationToken))
            return FileProblem("file_permission_denied");
        var agent = await services.GetRequiredService<IAgentManagementService>()
            .GetAsync(tenantId, agentId, cancellationToken).ConfigureAwait(false);
        return agent is null || agent.TenantId != tenantId || agent.AgentId != agentId || agent.DeletedAtUtc is not null
            ? FileProblem("file_client_not_found") : null;
    }

    private static Task<bool> HasTargetPermissionAsync(int tenantId, Guid agentId, string permission,
        HttpContext http, IServiceProvider services, CancellationToken cancellationToken) =>
        services.GetRequiredService<IEffectiveAccessService>().AuthorizeResourceAsync(http.User, permission,
            tenantId, new(AccessResourceKind.Client, agentId), cancellationToken);

    private static bool IsInteractiveFileAccount(HttpContext http) =>
        IntegrationCredentialAuthorizationBoundary.AllowsDefaultAuthenticatedRoute(http.User) &&
        !http.User.HasClaim("auth_mode", "machine_token") &&
        !http.User.HasClaim("token_use", "system") &&
        !http.User.HasClaim("idtyp", "app") &&
        !http.User.HasClaim(claim => claim.Type == "agent_id") &&
        http.User.Identities.ToArray() is [var identity] && identity.IsAuthenticated &&
        (identity.AuthenticationType == LocalAuthenticationOptions.Scheme ||
         identity.AuthenticationType == "Oidc" && FileBrowserOidcAuthentication.HasSessionProof(http));

    private static bool IsAllowedPath(string? path) =>
        !string.IsNullOrWhiteSpace(path) && path.Length <= 4_096 && !path.Contains('\0');

    private static async Task WriteFileProblemAsync(HttpContext context, string code)
    {
        if (context.Response.HasStarted)
        {
            context.Abort();
            return;
        }

        context.Response.Clear();
        await FileProblem(code).ExecuteAsync(context).ConfigureAwait(false);
    }

    private static IResult FileProblem(string code)
    {
        var (statusCode, detail) = code switch
        {
            "invalid_path" or "invalid_dispatch" => (StatusCodes.Status400BadRequest, "The remote path is invalid."),
            "invalid_folder_name" => (StatusCodes.Status400BadRequest, "Enter one valid folder name within an absolute remote parent path."),
            "invalid_destination" or "overlapping_selection" => (StatusCodes.Status400BadRequest, "Choose distinct top-level sources and a destination outside the selected directories."),
            "not_a_file" => (StatusCodes.Status409Conflict, "The selected path is a directory."),
            "file_not_found" or "directory_not_found" or "path_not_found" => (StatusCodes.Status404NotFound, "The requested remote path does not exist."),
            "file_permission_denied" => (StatusCodes.Status403Forbidden, "Your file permissions do not allow this operation on the selected client."),
            "file_client_not_found" => (StatusCodes.Status404NotFound, "The selected client is unavailable in this tenant."),
            "access_denied" => (StatusCodes.Status403Forbidden, "The remote client denied access to the requested path."),
            "file_roots_not_configured" => (StatusCodes.Status403Forbidden, "File browsing requires an administrator to configure allowed folders on the server."),
            "file_path_outside_roots" => (StatusCodes.Status403Forbidden, "This path is outside the folders allowed by the server. Choose an allowed folder."),
            "protected_path" => (StatusCodes.Status403Forbidden, "Filesystem roots, approved roots, and symbolic links cannot be deleted through folder operations."),
            "path_already_exists" => (StatusCodes.Status409Conflict, "A file or folder already exists at this path."),
            OutcomeUnknown => (StatusCodes.Status409Conflict, "Refresh the affected paths before attempting the operation again."),
            "file_gateway_backpressured" => (StatusCodes.Status503ServiceUnavailable, "The file gateway queue was full before the operation could be sent."),
            "destination_already_exists" => (StatusCodes.Status409Conflict, "The destination already exists. No replacement was performed."),
            "file_changed" => (StatusCodes.Status412PreconditionFailed, "The remote file changed. Refresh and open it again."),
            "invalid_range" => (StatusCodes.Status416RangeNotSatisfiable, "The requested remote byte range is invalid."),
            "cross_volume_unsupported" => (StatusCodes.Status409Conflict, "Cross-volume moves are not supported. This item was not moved."),
            "file_listing_too_large" => (StatusCodes.Status413PayloadTooLarge, "This directory exceeds the 4,096-entry listing limit. Navigate to a child path directly."),
            "directory_not_empty" => (StatusCodes.Status409Conflict, "This folder is not empty. Only empty folders can be deleted."),
            "not_a_directory" => (StatusCodes.Status409Conflict, "The selected path is no longer a folder. Refresh the directory."),
            "capability_unavailable" => (StatusCodes.Status409Conflict, "This client does not support the requested folder operation. Update the client and try again."),
            "io_failure" => (StatusCodes.Status409Conflict, "The remote client could not complete the filesystem operation."),
            "cancelled" => (StatusCodes.Status499ClientClosedRequest, "The remote filesystem operation was cancelled."),
            "session_unavailable" => (StatusCodes.Status409Conflict, "No active file gateway session is available for this agent."),
            _ => (StatusCodes.Status502BadGateway, "The remote client could not complete the filesystem operation.")
        };

        return Results.Problem(
            statusCode: statusCode,
            title: code == OutcomeUnknown ? "Remote filesystem outcome unknown" : "Remote filesystem operation failed",
            detail: detail,
            extensions: new Dictionary<string, object?> { ["code"] = code });
    }
}
