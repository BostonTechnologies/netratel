using Microsoft.AspNetCore.Mvc;
using NetRatel.AgentGateway.Contracts.V1;
using NetRatel.API.Gateway;
using NetRatel.API.Services.Secrets;
using NetRatel.Application.Presence;
using NetRatel.Application.Secrets;
using NetRatel.Infrastructure.Persistence;
using NetRatel.Shared.Contracts.Secrets;
using NetRatel.Shared.Contracts.Terminals;

namespace NetRatel.API.Endpoints;

public static partial class AgentTerminalGatewayEndpoints
{
    private static async Task<GatewayTerminalSession> OpenForCallerAsync(IAgentTerminalSessionRegistry terminals, HttpContext http,
        ClientKey key, OpenTerminalRequest request, string shell, int columns, int rows, GatewayCapabilityLease? route, CancellationToken ct)
    {
        var accounts = http.RequestServices.GetService<ExecutionAccountService>();
        var client = accounts is null ? null : await accounts.GetClientAsync(key.TenantId, key.AgentId, ct);
        var requested = request.RunAs;
        if (requested is { IsValid: false }) throw new ArgumentException("Choose a valid terminal account.");
        if (requested is null && client?.DefaultTerminalCredentialProfileId is null)
        {
            if (accounts is not null && !await accounts.HasTenantTerminalPermissionAsync(http.User, key.TenantId, ct))
                throw new ExecutionAccountException("run_as_required", "Choose an approved saved account for this client.", 403);
            if (route is null) return await terminals.OpenAsync(key, shell, request.WorkingDirectory, columns, rows, ct);
            if (terminals is not IAgentTerminalRegistrationBoundLeaseRegistry bound)
                throw new AgentTerminalSessionUnavailableException(key);
            return await EnqueueBrowserOpenAsync(http, route, token => bound.OpenOnRegistrationAsync(key,
                route.RegistrationId, Guid.NewGuid().ToString("N"), 1, shell, request.WorkingDirectory, columns, rows, token), ct);
        }
        if (terminals is not AgentTerminalSessionRegistry registry || accounts is null || client is null)
            throw new TerminalGatewayActionException("terminal_run_as_unsupported", "Saved execution accounts are unavailable on this terminal gateway.");

        var owner = ExecutionAccountService.PrincipalKey(http.User)
            ?? throw new ExecutionAccountException("run_as_denied", "An authenticated operator is required for this terminal account.", 403);
        if (requested is null)
        {
            var id = client.DefaultTerminalCredentialProfileId!.Value;
            await accounts.RequireTerminalProfileAsync(http.User, key, id, ct);
            var profile = await accounts.GetEligibleAsync(client, id, true, ct);
            requested = new(profile.Mode, profile.Id);
        }

        await accounts.RequireTerminalProfileAsync(http.User, key, requested.CredentialProfileId, ct);
        var (credential, revision) = await ResolveTerminalCredentialAsync(accounts, client, requested, ct);
        try
        {
            await accounts.RequireTerminalProfileAsync(http.User, key, requested.CredentialProfileId, ct);
            return await EnqueueBrowserOpenAsync(http, route, token => registry.OpenWithAccountAsync(key, shell,
                request.WorkingDirectory, columns, rows, requested with { BoundMappingRevision = revision }, credential, owner,
                token, route?.RegistrationId), ct);
        }
        finally { ExecutionAccountServiceCapability.Clear(credential); }
    }

    private static async Task<IResult> SwitchAccountAsync(string sessionId, SwitchTerminalAccountRequest request, HttpContext http,
        [FromServices] IAgentTerminalSessionRegistry terminals, CancellationToken ct)
    {
        if (request.SwitchId == Guid.Empty || request.RunAs is not { IsValid: true })
            return Results.BadRequest(new TerminalActionResponse(NewTrackingId(), "Choose a valid terminal account.", sessionId));
        if (terminals.Get(sessionId) is not { } original) return Results.NotFound();
        var attachments = BrowserAttachments(http.RequestServices);
        if (original.Generation != request.Generation || attachments?.HasCurrentLease(original, request.AttachmentLeaseId) != true)
            return GatewayFailure(new TerminalGatewayActionException("terminal_browser_attachment_stale", "This terminal attachment is no longer current."), sessionId);
        if (terminals is not AgentTerminalSessionRegistry registry)
            return GatewayFailure(new TerminalGatewayActionException("terminal_run_as_unsupported", "Terminal account switching is unavailable."), sessionId);

        var accounts = http.RequestServices.GetRequiredService<ExecutionAccountService>();
        if (ExecutionAccountService.PrincipalKey(http.User) is not { } owner) return Results.Forbid();
        try
        {
            await accounts.RequireTerminalProfileAsync(http.User, new(original.TenantId, original.AgentId), request.RunAs.CredentialProfileId, ct);
            var replacement = await registry.BeginAccountSwitchWithMappingAsync(sessionId, request.Generation, request.SwitchId,
                request.RunAs, owner, async (key, token) =>
                {
                    var client = await accounts.GetClientAsync(key.TenantId, key.AgentId, token);
                    var resolved = await ResolveTerminalCredentialAsync(accounts, client, request.RunAs, token);
                    try
                    {
                        await accounts.RequireTerminalProfileAsync(http.User, key, request.RunAs.CredentialProfileId, token);
                        return resolved;
                    }
                    catch
                    {
                        ExecutionAccountServiceCapability.Clear(resolved.Credential);
                        throw;
                    }
                }, ct, async (begin, token) =>
                {
                    var route = await FindBrowserActionOwnerAsync(http, original, token).ConfigureAwait(false);
                    return await EnqueueBrowserOpenAsync(http, route, dispatch => begin(route?.RegistrationId, dispatch), token).ConfigureAwait(false);
                });
            var lease = await TrackBrowserSessionAsync(http, terminals, replacement, ct).ConfigureAwait(false);
            return Results.Accepted($"/api/v2/gateway-terminal/{replacement.SessionId}", ToDto(replacement, lease));
        }
        catch (ExecutionAccountException error) { return AccountFailure(error); }
        catch (SecretProviderException error) { return Results.Conflict(new TerminalActionResponse(NewTrackingId(), error.Message, sessionId, "terminal_run_as_secret_unavailable")); }
        catch (TerminalGatewayActionException error) { return GatewayFailure(error, sessionId); }
    }

    private static async Task<GatewayTerminalSession> EnqueueBrowserOpenAsync(HttpContext http, GatewayCapabilityLease? route,
        Func<CancellationToken, Task<GatewayTerminalSession>> start, CancellationToken ct)
    {
        if (route is null) return await start(ct).ConfigureAwait(false);
        try
        {
            var fence = http.RequestServices.GetRequiredService<IGatewayCapabilityEnqueueFence>();
            return await fence.EnqueueOnCurrentAsync(route, start, ct).ConfigureAwait(false)
                ?? throw new AgentTerminalSessionUnavailableException(route.Owner.Client);
        }
        catch (TerminalGatewayActionException exception) when (exception.Code == "confirmation_plan_stale")
        {
            throw new AgentTerminalSessionUnavailableException(route.Owner.Client);
        }
    }

    private static async Task<GatewayCapabilityLease?> FindBrowserActionOwnerAsync(HttpContext http,
        GatewayTerminalSession session, CancellationToken ct)
    {
        if (http.RequestServices.GetService<GatewayCapabilityRouter>() is not { } router) return null;
        var client = new ClientKey(session.TenantId, session.AgentId);
        return await router.FindLocalTerminalAsync(client, ct).ConfigureAwait(false)
            ?? throw new AgentTerminalSessionUnavailableException(client);
    }

    private static async Task EnqueueBrowserActionAsync(HttpContext http, IAgentTerminalSessionRegistry terminals,
        GatewayTerminalSession session, Func<CancellationToken, Task> enqueue, CancellationToken ct)
    {
        var owner = await FindBrowserActionOwnerAsync(http, session, ct).ConfigureAwait(false);
        if (owner is null)
        {
            await enqueue(ct).ConfigureAwait(false);
            return;
        }

        if (terminals is not IAgentTerminalRegistrationBoundSessionRegistry bound)
            throw new AgentTerminalSessionUnavailableException(owner.Owner.Client);
        var fence = http.RequestServices.GetRequiredService<IGatewayCapabilityEnqueueFence>();
        try
        {
            var queued = await fence.EnqueueOnCurrentAsync(owner, token => Task.FromResult(bound.OnRegistration(owner.Owner.Client,
                owner.RegistrationId, session.SessionId, session.Generation, () => enqueue(token))), ct).ConfigureAwait(false);
            if (queued is null) throw new AgentTerminalSessionUnavailableException(owner.Owner.Client);
            await queued.ConfigureAwait(false);
        }
        catch (TerminalGatewayActionException exception) when (exception.Code == "capability_unavailable")
        {
            throw new AgentTerminalSessionUnavailableException(owner.Owner.Client);
        }
    }

    private static async Task<string?> TrackBrowserSessionAsync(HttpContext http, IAgentTerminalSessionRegistry terminals,
        GatewayTerminalSession session, CancellationToken ct)
    {
        var attachments = BrowserAttachments(http.RequestServices);
        var attachmentId = attachments?.GetAttachmentLeaseId(session) ?? attachments?.Track(session);
        if (http.RequestServices.GetService<GatewayCapabilityRouter>() is not { } router) return attachmentId;

        try
        {
            await BrowserTerminalRoutingMiddleware.RegisterAsync(http, router, terminals, session, ct).ConfigureAwait(false);
            return attachmentId;
        }
        catch
        {
            attachments?.MarkClosePending(session);
            try { await terminals.CloseAsync(session.SessionId, session.Generation, "terminal_route_registration_failed", CancellationToken.None).ConfigureAwait(false); }
            catch (TerminalGatewayActionException error)
            {
                http.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger(nameof(AgentTerminalGatewayEndpoints))
                    .LogDebug("Browser terminal cleanup after routing failure is pending ({Code}).", error.Code);
            }
            throw;
        }
    }

    private static async Task<(RunAsCredential? Credential, long? MappingRevision)> ResolveTerminalCredentialAsync(ExecutionAccountService accounts, Agent client,
        ExecutionIdentitySetting requested, CancellationToken ct)
    {
        if (requested.CredentialProfileId is not { } id) return (null, null);
        var profile = await accounts.GetEligibleAsync(client, id, true, ct);
        if (profile.Mode != requested.Mode) throw new ExecutionAccountException("run_as_mode_mismatch", "Choose the execution mode of the saved credential.");
        var binding = await accounts.BindAccountAsync(client, new(profile.Id, profile.Mode, profile.MappingRevision), true, ct);
        return (await accounts.ResolveAsync(client, binding, true, ct), profile.MappingRevision);
    }

    private static IResult AccountFailure(ExecutionAccountException error) => Results.Json(
        new TerminalActionResponse(NewTrackingId(), error.Message, Code: error.Code), statusCode: error.StatusCode);
}
