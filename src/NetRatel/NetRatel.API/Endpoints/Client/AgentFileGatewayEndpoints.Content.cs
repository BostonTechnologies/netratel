using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Http.Features;
using NetRatel.API.Gateway;
using NetRatel.Application.Presence;
using NetRatel.Infrastructure.Identity.Authorization;
using NetRatel.Shared.Contracts.FileSystem;

namespace NetRatel.API.Endpoints.Client;

public static partial class AgentFileGatewayEndpoints
{
    private static async Task ReadContentAsync(int tenantId, Guid agentId, [FromQuery] string path,
        [FromQuery] string expectedVersion, HttpContext http, IServiceProvider services, CancellationToken cancellationToken)
    {
        var authorization = await AuthorizeTargetAsync(tenantId, agentId, NetRatelPermissions.FileRead, http, services, cancellationToken);
        if (authorization is { } rejection) { await rejection.ExecuteAsync(http); return; }
        if (!RemoteFilePath.TryNormalizeDirectory(path, out path) || string.IsNullOrEmpty(expectedVersion) || expectedVersion.Length > 256)
        { await FileProblem("invalid_path").ExecuteAsync(http); return; }
        GatewayFileReadOperation? operation = null;
        var completed = false;
        try
        {
            var sessions = services.GetRequiredService<IAgentFileGatewaySessionRegistry>();
            var client = new ClientKey(tenantId, agentId);
            var route = await ResolveFileReadAsync(http, client, cancellationToken).ConfigureAwait(false);
            if (route.Response is { } forwarded) { await forwarded.ExecuteAsync(http).ConfigureAwait(false); return; }
            var policy = IsInteractiveFileAccount(http) ? GatewayFileAccessPolicy.Interactive : null;
            var stat = await (route.RegistrationId is { } registration
                ? BoundReads(sessions, client).StatAsync(client, registration, path, policy, cancellationToken)
                : policy is not null ? sessions.StatAsync(client, path, policy, cancellationToken)
                    : sessions.StatAsync(client, path, cancellationToken)).ConfigureAwait(false);
            if (stat.IsDirectory) { await FileProblem("not_a_file").ExecuteAsync(http); return; }
            if (stat.ObservedVersion != expectedVersion) { await FileProblem("file_changed").ExecuteAsync(http); return; }
            var supportsRange = ReadAvailability(sessions, client, route.RegistrationId)?.NegotiatedCapabilities.Contains("file-read-range-v1") == true;
            if (!supportsRange) { await FileProblem("capability_unavailable").ExecuteAsync(http); return; }
            // Only a weak metadata validator is available. If-Range cannot match
            // it; ignore Range and return the complete current representation.
            if (!RemoteByteRange.TryResolve(http.Request.Headers.Range, stat.SizeBytes,
                    HttpMethods.IsHead(http.Request.Method) || http.Request.Headers.ContainsKey("If-Range"), out var range))
            {
                http.Response.Headers.ContentRange = $"bytes */{stat.SizeBytes}";
                http.Response.StatusCode = StatusCodes.Status416RangeNotSatisfiable;
                return;
            }
            http.Response.Headers.CacheControl = "no-store";
            http.Response.Headers.XContentTypeOptions = "nosniff";
            http.Response.Headers.AcceptRanges = "bytes";
            http.Response.Headers.ETag = $"W/\"{Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(expectedVersion)))}\"";
            http.Response.Headers.LastModified = stat.LastModifiedUtc.ToString("R");
            http.Response.ContentType = "application/octet-stream";
            if (HttpMethods.IsHead(http.Request.Method))
            {
                // Range is defined for GET. HEAD describes the complete representation.
                http.Response.ContentLength = stat.SizeBytes;
                return;
            }
            operation = await (route.RegistrationId is { } rangeRegistration
                ? BoundReads(sessions, client).ReadRangeAsync(client, rangeRegistration, path, range.Offset, range.Length,
                    expectedVersion, policy, cancellationToken)
                : policy is not null ? sessions.ReadRangeAsync(client, path, range.Offset, range.Length, expectedVersion, policy, cancellationToken)
                    : sessions.ReadRangeAsync(client, path, range.Offset, range.Length, expectedVersion, cancellationToken)).ConfigureAwait(false);
            await using var chunks = operation.Chunks.ReadAllAsync(cancellationToken).GetAsyncEnumerator(cancellationToken);
            // Await the first native result before committing HTTP headers, so
            // denied/missing/changed reads cannot masquerade as empty files.
            var hasChunk = await chunks.MoveNextAsync();
            if (!hasChunk) await operation.Completion;
            http.Response.StatusCode = range.Partial ? StatusCodes.Status206PartialContent : StatusCodes.Status200OK;
            http.Response.ContentLength = range.Length;
            if (range.Partial) http.Response.Headers.ContentRange = $"bytes {range.Offset}-{range.Offset + range.Length - 1}/{stat.SizeBytes}";
            while (hasChunk)
            {
                var current = chunks.Current;
                hasChunk = await chunks.MoveNextAsync();
                // Withhold the final bounded chunk until native completion is
                // validated, so a late failure cannot look like a complete body.
                if (!hasChunk) await operation.Completion;
                await http.Response.Body.WriteAsync(current, cancellationToken);
            }
            await operation.Completion;
            completed = true;
        }
        catch (AgentFileGatewayOperationException exception)
        {
            if (http.Response.HasStarted) http.Abort();
            else { http.Response.ContentLength = null; await FileProblem(exception.Code).ExecuteAsync(http); }
        }
        catch (AgentFileGatewaySessionUnavailableException)
        {
            if (http.Response.HasStarted) http.Abort();
            else { http.Response.ContentLength = null; await FileProblem("session_unavailable").ExecuteAsync(http); }
        }
        finally
        {
            if (operation is not null && !completed) await operation.CancelAsync("content_request_ended", CancellationToken.None);
        }
    }

    private static async Task<IResult> WriteContentAsync(int tenantId, Guid agentId, [FromQuery] string path,
        [FromQuery] bool replace, [FromQuery] string? expectedVersion, HttpContext http, IServiceProvider services,
        CancellationToken cancellationToken)
    {
        var authorization = await AuthorizeTargetAsync(tenantId, agentId, NetRatelPermissions.FileWrite, http, services, cancellationToken);
        if (authorization is { } rejection) return rejection;
        if (replace && !await HasTargetPermissionAsync(tenantId, agentId, NetRatelPermissions.FileDelete, http, services, cancellationToken)) return FileProblem("file_permission_denied");
        if (!RemoteFilePath.TryNormalizeDirectory(path, out path) || RemoteFilePath.IsRoot(path) ||
            (replace && string.IsNullOrEmpty(expectedVersion)) || expectedVersion is { Length: > 256 }) return FileProblem("invalid_dispatch");
        if (http.Request.ContentLength > MaximumUploadBytes) return Results.StatusCode(StatusCodes.Status413PayloadTooLarge);
        // Override only this bounded streaming route. Other API requests keep
        // their existing host limit; gRPC/SignalR frame limits are unchanged.
        if (http.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } size)
            size.MaxRequestBodySize = MaximumUploadBytes;

        var target = new ClientKey(tenantId, agentId);
        var route = await ResolveFileMutationAsync(http, target, cancellationToken).ConfigureAwait(false);
        if (route.Response is { } response) return response;
        try
        {
            var sessions = services.GetRequiredService<IAgentFileGatewaySessionRegistry>();
            var policy = IsInteractiveFileAccount(http) ? GatewayFileAccessPolicy.Interactive : null;
            var expected = expectedVersion ?? string.Empty;
            if (route.Lease is { } owner)
                await DispatchOnFileOwnerAsync(http, owner, sessions, (bound, registration, token) => bound.WriteConditionalAsync(
                    target, registration, path, http.Request.Body, !replace, expected, policy, token), cancellationToken).ConfigureAwait(false);
            else
                await (policy is not null
                    ? sessions.WriteConditionalAsync(target, path, http.Request.Body, !replace, expected, policy, cancellationToken)
                    : sessions.WriteConditionalAsync(target, path, http.Request.Body, !replace, expected, cancellationToken)).ConfigureAwait(false);
            return Results.Ok(new GatewayFileSystemWriteResponse(tenantId, agentId, path, Authority));
        }
        catch (AgentFileGatewayOperationException exception) { return FileProblem(exception.Code); }
        catch (BadHttpRequestException exception) when (exception.StatusCode == StatusCodes.Status413PayloadTooLarge)
        { return Results.StatusCode(StatusCodes.Status413PayloadTooLarge); }
        catch (Exception exception) when (exception is AgentFileGatewaySessionUnavailableException or OperationCanceledException)
        { return FileProblem(route.Lease is null ? OutcomeUnknown : "session_unavailable"); }
    }
}
