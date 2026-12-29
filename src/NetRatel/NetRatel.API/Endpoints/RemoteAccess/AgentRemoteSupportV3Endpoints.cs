using System.Text.Json;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using NetRatel.AgentGateway.Contracts.V1;
using NetRatel.API.Security;
using NetRatel.API.Services.RemoteSupport;
using NetRatel.Application.Presence;
using NetRatel.Application.RemoteSupport;
using NetRatel.Infrastructure.Identity.Authorization;
using NetRatel.Infrastructure.Persistence;
using NetRatel.Shared.Contracts.RemoteSupport;
using NuGet.Versioning;

namespace NetRatel.API.Endpoints;

internal static class AgentRemoteSupportV3Endpoints
{
    public const string AuthorizationPolicy = "RemoteSupportV3Account";
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    // The first published Client containing the attended V3 canary.
    private static readonly NuGetVersion FirstV3Client = NuGetVersion.Parse("0.1.7-beta.14");

    public static IEndpointRouteBuilder MapAgentRemoteSupportV3Endpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/v2/agents/{tenantId:int}/{agentId:guid}/remote-support/v3")
            .WithTags("Gateway Remote Support")
            .WithMetadata(new RemoteSupportV3ReplicaRoute())
            .RequireAuthorization(AuthorizationPolicy);
        group.AddEndpointFilter(LocalCookieMutationFilter.InvokeAsync);
        group.MapManagedDesktopEnrollment();
        group.MapGet("/capabilities", GetCapabilitiesAsync)
            .WithSummary("Check attended Remote Support readiness")
            .WithDescription("Checks whether the target has a current attended support control gateway and effective device policy. Requires human remote-support.access authority on the specified tenant and Client.")
            .Produces<RemoteSupportV3Availability>();
        group.MapGet("/inventory", GetInventoryAsync)
            .WithSummary("List eligible Windows desktops for attended support")
            .WithDescription("Reports attended readiness and the entitled dedicated managed desktop for the specified tenant and Client. Requires human remote-support.access authority. Includes Windows sign-in readiness and authorized credential metadata. Managed modes require recent authentication and separate grants.")
            .Produces<RemoteSupportV3InventoryResponse>();
        group.MapGet("/history", GetHistoryAsync).Produces<RemoteSupportV3HistoryEntry[]>();
        group.MapPost("/sessions", OpenAsync).WithMetadata(new RequestSizeLimitAttribute(4096))
            .WithSummary("Request a Remote Support view")
            .WithDescription("Starts attended consent, opens an enrolled dedicated desktop, or reserves a single browser Windows sign-in for a permitted tenant and Client. Managed modes require recent authentication and their own permissions. Saved credentials require profile use on that device.")
            .Produces<RemoteSupportV3SessionView>(StatusCodes.Status202Accepted);
        group.MapGet("/sessions/{sessionId:guid}", GetAsync)
            .WithSummary("Get attended support status")
            .WithDescription("Returns the caller's session state for the specified tenant and Client, including the current attended control blocker. Requires human remote-support.access authority and ownership of the session.")
            .Produces<RemoteSupportV3SessionView>();
        group.MapGet("/sessions/{sessionId:guid}/events", WatchAsync);
        group.MapPost("/sessions/{sessionId:guid}/viewer-ticket", IssueViewerTicketAsync);
        group.MapPost("/sessions/{sessionId:guid}/control-ticket", IssueControlTicketAsync)
            .WithSummary("Get a control or voice ticket")
            .WithDescription("Requests a single-use ticket for the authenticated operator’s current viewer on this tenant and Client. Control requires the applicable input permission and policy. With voice=1, only an explicit remote-support.attended-voice grant can open the separate call invitation. Each attended action requires Windows consent.")
            .Produces<RemoteSupportV3ViewerTicket>()
            .Produces(StatusCodes.Status403Forbidden)
            .Produces(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict);
        group.MapPost("/sessions/{sessionId:guid}/stop", StopAsync);
        // The binary media subprotocol is private to the same-origin viewer.
        group.MapMethods("/sessions/{sessionId:guid}/viewer", ["GET", "CONNECT"], ViewAsync).ExcludeFromDescription();
        group.MapMethods("/sessions/{sessionId:guid}/control", ["GET", "CONNECT"], ControlAsync).ExcludeFromDescription();
        return app;
    }

    private static async Task<IResult> GetCapabilitiesAsync(int tenantId, Guid agentId, HttpContext http,
        RemoteSupportV3Admission admission, RemoteSupportV3Runtime runtime, CancellationToken ct)
    {
        http.Response.Headers.CacheControl = "no-store";
        var client = new ClientKey(tenantId, agentId);
        var login = await ReadAuthorizedAsync(http, client, admission, ct).ConfigureAwait(false);
        if (login is null) return Results.Forbid();

        var (edge, unavailable, _, _) = await FindReadyEdgeAsync(client, http, admission, runtime, ct).ConfigureAwait(false);
        return Results.Ok(new RemoteSupportV3Availability(edge is not null, unavailable));
    }

    private static async Task<IResult> GetInventoryAsync(int tenantId, Guid agentId, HttpContext http,
        RemoteSupportV3Admission admission, RemoteSupportV3Runtime runtime, IAuthorizationService authorization,
        OrchestratorDbContext db, TimeProvider clock, CancellationToken ct)
    {
        http.Response.Headers.CacheControl = "no-store";
        var client = new ClientKey(tenantId, agentId);
        var login = await ReadAuthorizedAsync(http, client, admission, ct).ConfigureAwait(false);
        if (login is null) return Results.Forbid();

        var (edge, reason, clientVersion, hostStatus) = await FindReadyEdgeAsync(client, http, admission, runtime, ct,
            managedDesktop: true).ConfigureAwait(false);
        var inventory = edge?.Inventory;
        var attendedBlocker = await admission.PolicyBlockerAsync(client, ct).ConfigureAwait(false);
        var reserved = edge is not null && await RemoteSupportLifecycleStore.ActiveV3Reservations(db, clock.GetUtcNow())
            .AnyAsync(row => row.TenantId == tenantId && row.AgentId == agentId, ct).ConfigureAwait(false);
        var blocker = reason ?? attendedBlocker ?? (inventory switch
        {
            null => "client_inventory_pending",
            _ when !inventory.IsFresh(clock.GetTimestamp(), clock) => "client_inventory_stale",
            { Targets.Length: 0 } => "no_active_windows_session",
            _ when reserved => "target_busy",
            _ => null
        });
        var response = blocker is null && inventory is not null
            ? new RemoteSupportV3InventoryResponse(true, null, inventory.Generation,
                inventory.Targets.Select(target => new RemoteSupportV3TargetChoice(target.SessionId, target.Label)).ToArray())
            : new RemoteSupportV3InventoryResponse(false, blocker, 0, []);
        var canManagePolicy = (await authorization.AuthorizeAsync(login.Principal, "InstanceAdministrator").ConfigureAwait(false)).Succeeded;
        var (managedDesktop, managedBlocker, canControl) = await GetManagedDesktopReadinessAsync(client, login, admission, edge, reason,
            canManagePolicy, reserved, clock, ct).ConfigureAwait(false);
        var access = ActivatorUtilities.GetServiceOrCreateInstance<WindowsAccess>(http.RequestServices);
        var windows = await WindowsAccess.PreviewAsync(token => access.CheckAsync(client, login, canManagePolicy, reason, token),
            canManagePolicy, http.RequestServices.GetRequiredService<ILogger<WindowsAccess>>(), ct);
        return Results.Ok(response with
        {
            ClientVersion = clientVersion,
            CanManagePolicy = canManagePolicy,
            ManagedDesktop = managedDesktop is null ? null : new(managedDesktop.SessionId, managedDesktop.Label),
            ManagedDesktopInventoryGeneration = managedDesktop is null ? 0 : inventory!.Generation,
            ManagedDesktopLogonFingerprint = managedDesktop?.LogonFingerprint,
            ManagedDesktopControlAuthorized = canControl,
            CanManageDesktopEnrollment = canManagePolicy && admission.HasManagedStepUp(login),
            CanSignInToWindows = windows.Blocker is null,
            AttendedVoice = blocker is null && edge is not null && await admission.ExtensionAsync(login, edge,
                RemoteSupportV3AccessMode.Attended, NetRatelPermissions.RemoteSupportVoice, ct),
            AttendedPaste = blocker is null && edge is { AttendedInput: true } &&
                await admission.ExtensionAsync(login, edge, RemoteSupportV3AccessMode.Attended, NetRatelPermissions.RemoteSupportPaste, ct) &&
                await admission.IsControlAuthorizedAsync(login, client, ct),
            ManagedDesktopPaste = canControl == true && edge is not null &&
                await admission.ExtensionAsync(login, edge, RemoteSupportV3AccessMode.ManagedDesktop, NetRatelPermissions.RemoteSupportPaste, ct),
            WindowsMicrophone = windows.Blocker is null && edge is not null && await access.MicrophoneAsync(login, edge, ct),
            WindowsPaste = windows.Blocker is null && edge is not null && await access.PasteAsync(login, edge, ct),
            WindowsCredentials = windows.Credentials,
            WindowsCredentialReviews = windows.Reviews,
            WindowsProfilesDenied = windows.ProfilesDenied,
            WindowsSavedCredentialRequired = windows.RequireSaved,
            WindowsProfilesUnavailable = windows.ProfilesUnavailable,
            LocalReauthentication = login.UsesLocalSignIn,
            CanRequestManagedStepUp = (canManagePolicy || managedBlocker == RemoteSupportV3Readiness.ManagedStepUpRequired ||
                windows.Blocker == RemoteSupportV3Readiness.ManagedStepUpRequired) && !admission.HasManagedStepUp(login) &&
                (login.UsesLocalSignIn || login.Principal.Identities.Any(identity =>
                    identity.IsAuthenticated && identity.AuthenticationType == "Oidc")),
            ManagedSignInHostStatus = canManagePolicy ? hostStatus : null,
            UnavailableModes = [
                ..(managedBlocker is null ? [] : new[] { new RemoteSupportV3UnavailableMode(RemoteSupportV3AccessMode.ManagedDesktop, managedBlocker) }),
                ..(windows.Discover && windows.Blocker is { } blocked
                    ? new[] { new RemoteSupportV3UnavailableMode(RemoteSupportV3AccessMode.ManagedWindowsSignIn, blocked) } : [])
            ]
        });
    }

    private static async Task<(RemoteSupportV3WindowsTarget? Target, string? Blocker, bool? CanControl)> GetManagedDesktopReadinessAsync(
        ClientKey client, RemoteSupportV3Login login, RemoteSupportV3Admission admission, RemoteSupportV3ControlEdge? edge,
        string? gatewayBlocker, bool canManagePolicy, bool reserved, TimeProvider clock, CancellationToken ct)
    {
        var permitted = await admission.HasManagedDesktopPermissionAsync(login, client, control: false, ct).ConfigureAwait(false);
        if (!canManagePolicy && !permitted) return default;

        var policy = await admission.ReadPolicyAsync(client, ct).ConfigureAwait(false);
        var enrollment = policy.ManagedDesktop;
        if (!canManagePolicy && enrollment is null) return default;

        var inventory = edge?.Inventory;
        var blocker = gatewayBlocker ?? (enrollment switch
        {
            null => RemoteSupportV3Readiness.ManagedDesktopNotEnrolled,
            _ when !policy.IsValid => RemoteSupportV3Readiness.ManagedDesktopUnavailable,
            _ when enrollment.ExpiresAtUtc <= clock.GetUtcNow() => RemoteSupportV3Readiness.ManagedDesktopEnrollmentExpired,
            _ when !permitted => RemoteSupportV3Readiness.ManagedDesktopPermissionRequired,
            _ when !admission.HasManagedStepUp(login) => RemoteSupportV3Readiness.ManagedStepUpRequired,
            _ when edge?.ManagedDesktop != true => RemoteSupportV3Readiness.ManagedDesktopAccountNotReported,
            _ when inventory is null => "client_inventory_pending",
            _ when !inventory.IsFresh(clock.GetTimestamp(), clock) => "client_inventory_stale",
            _ when reserved => "target_busy",
            _ => null
        });
        if (blocker is not null) return (null, blocker, null);
        if (inventory!.FindManagedTarget(enrollment!) is not { } target)
            return (null, RemoteSupportV3Readiness.ManagedDesktopLogonUnavailable, null);

        var canControl = edge!.AttendedInput && enrollment!.AllowControl &&
            await admission.HasManagedDesktopPermissionAsync(login, client, control: true, ct).ConfigureAwait(false);
        return (target, null, canControl);
    }

    private static async Task<IResult> OpenAsync(int tenantId, Guid agentId, RemoteSupportV3OpenRequest request, HttpContext http,
        RemoteSupportV3Admission admission, RemoteSupportV3Runtime runtime, CancellationToken ct)
    {
        http.Response.Headers.CacheControl = "no-store";
        var client = new ClientKey(tenantId, agentId);
        var login = await admission.ReadLoginAsync(http).ConfigureAwait(false);
        if (login is null) return Results.Forbid();
        if (!await admission.IsAuthorizedAsync(login, client, ct).ConfigureAwait(false)) return Results.Forbid();

        if (request.RequestId == Guid.Empty || request.ViewerInstance == Guid.Empty ||
            !RemoteSupportV3Protocol.ValidText(request.Reason, RemoteSupportV3Protocol.MaximumReasonLength))
            return Failure("invalid_request", StatusCodes.Status400BadRequest);

        if (!Enum.IsDefined(request.AccessMode))
            return Failure("invalid_request", StatusCodes.Status400BadRequest);
        if (request.AccessMode == RemoteSupportV3AccessMode.ManagedWindowsSignIn)
        {
            if (request.WindowsSessionId != 0 || request.InventoryGeneration != 0 || request.ExpectedLogonFingerprint is not null)
                return Failure("invalid_request", StatusCodes.Status400BadRequest);
            var (owner, unavailable, _, _) = await FindReadyEdgeAsync(client, http, admission, runtime, ct, managedDesktop: true);
            var windows = http.RequestServices.GetRequiredService<WindowsAccess>();
            var check = await windows.CheckAsync(client, login, false, unavailable, ct);
            if (!check.Discover || !WindowsAccess.Eligible(check, request.WindowsProfileId, request.WindowsProfileRevision))
                return Results.Forbid();
            if (owner is null || check.Blocker is not null)
                return Failure(check.Blocker ?? "client_offline", StatusCodes.Status409Conflict);
            var policy = await admission.ReadPolicyAsync(client, ct);
            var row = await RemoteSupportLifecycleStore.ReserveWindowsAsync(
                http.RequestServices.GetRequiredService<OrchestratorDbContext>(), client, owner.Agent, login.Operator,
                request, login.ExpiresAtUtc, policy.Lifetime, ct);
            if (row is null) return Failure("support_capacity", StatusCodes.Status409Conflict);
            return Results.Accepted($"{RemoteSupportV3Protocol.AgentPath(tenantId, agentId)}/sessions/{row.Id:D}", WindowsAccess.View(row));
        }
        if (request.WindowsSessionId <= 0 || request.InventoryGeneration <= 0 ||
            request.WindowsProfileId.HasValue || request.WindowsProfileRevision.HasValue)
            return Failure("invalid_request", StatusCodes.Status400BadRequest);

        var (edge, reason, _, _) = await FindReadyEdgeAsync(client, http, admission, runtime, ct,
            managedDesktop: request.AccessMode == RemoteSupportV3AccessMode.ManagedDesktop).ConfigureAwait(false);
        if (edge is null) return Failure(reason!, StatusCodes.Status409Conflict);

        var organization = await admission.GetSupportOrganizationAsync(ct).ConfigureAwait(false);
        var opened = await runtime.OpenAsync(edge, login, request, organization, ct).ConfigureAwait(false);
        if (opened is { Disposition: RemoteSupportV3Disposition.Applied or RemoteSupportV3Disposition.Duplicate, Session: { } session })
            return Results.Accepted($"{RemoteSupportV3Protocol.AgentPath(tenantId, agentId)}/sessions/{session.Key.RemoteSupportSessionId:D}",
                await GetStatusAsync(session, http, admission, runtime, login, ct).ConfigureAwait(false));

        return Failure(opened.Disposition switch
        {
            RemoteSupportV3Disposition.TargetBusy => "target_busy",
            RemoteSupportV3Disposition.CapacityReached => "support_capacity",
            _ => request.AccessMode == RemoteSupportV3AccessMode.ManagedDesktop
                ? RemoteSupportV3Readiness.ManagedDesktopUnavailable : "target_changed"
        }, StatusCodes.Status409Conflict);
    }

    private static async Task<IResult> GetHistoryAsync(int tenantId, Guid agentId, string? search, DateTimeOffset? since,
        DateTimeOffset? before, Guid? beforeId, int? take,
        HttpContext http, RemoteSupportV3Admission admission, IEffectiveAccessService access,
        OrchestratorDbContext db, TimeProvider clock, CancellationToken ct)
    {
        http.Response.Headers.CacheControl = "no-store";
        var login = await ReadAuthorizedAsync(http, new(tenantId, agentId), admission, ct).ConfigureAwait(false);
        if (login is null) return Results.Forbid();
        if (search is { Length: > 120 }) return Failure("invalid_history_search", StatusCodes.Status400BadRequest);

        if (before.HasValue != beforeId.HasValue || take is < 1 or > 50)
            return Failure("invalid_history_page", StatusCodes.Status400BadRequest);

        var from = clock.GetUtcNow().Subtract(RemoteSupportV3Session.MetadataRetention);
        if (since is { } requested && requested > from) from = requested;
        var sessions = db.RemoteSupportSessions.AsNoTracking().Where(row => row.TenantId == tenantId && row.AgentId == agentId &&
            row.ContractVersion == RemoteSupportV3Session.ContractVersion && row.CreatedAtUtc >= from);
        if (!await access.AuthorizeAsync(login.Principal, NetRatelPermissions.TenantAdministration, tenantId, ct).ConfigureAwait(false))
            sessions = sessions.Where(row => row.InitiatingOperatorId == login.Operator.Subject);
        if (!string.IsNullOrWhiteSpace(search))
        {
            var text = search.Trim();
            if (Guid.TryParse(text, out var reference)) sessions = sessions.Where(row => row.Id == reference);
            else sessions = sessions.Where(row => row.V3RequestReason != null && row.V3RequestReason.Contains(text));
        }

        if (before is { } timestamp && beforeId is { } id)
        {
            var cutoff = timestamp.ToUniversalTime();
            sessions = sessions.Where(row => row.CreatedAtUtc < cutoff ||
                (row.CreatedAtUtc == cutoff && row.Id.CompareTo(id) < 0));
        }
        var results = await sessions.OrderByDescending(row => row.CreatedAtUtc).ThenByDescending(row => row.Id).Take(take ?? 25)
            .Select(row => new RemoteSupportV3HistoryEntry(row.Id, row.State, row.V3RequestReason, row.TerminalReasonCode,
                row.CreatedAtUtc, row.TerminalAtUtc)).ToArrayAsync(ct).ConfigureAwait(false);
        return Results.Ok(results);
    }

    private static async Task<IResult> GetAsync(int tenantId, Guid agentId, Guid sessionId, HttpContext http,
        RemoteSupportV3Admission admission, RemoteSupportV3Runtime runtime, IRemoteSupportV3Authority authority, CancellationToken ct)
    {
        http.Response.Headers.CacheControl = "no-store";
        var login = await ReadAuthorizedAsync(http, new(tenantId, agentId), admission, ct).ConfigureAwait(false);
        if (login is null) return Results.Forbid();

        var windows = await RemoteSupportLifecycleStore.WindowsRows(http.RequestServices.GetRequiredService<OrchestratorDbContext>())
            .AsNoTracking().SingleOrDefaultAsync(r => r.TenantId == tenantId && r.AgentId == agentId && r.Id == sessionId &&
                r.InitiatingOperatorId == login.Operator.Subject && r.V3OperatorLoginSession == login.Operator.LoginSession, ct);
        if (windows is not null) return Results.Ok(WindowsAccess.View(windows));
        var session = await authority.GetAsync(new(tenantId, agentId, sessionId), login.Operator, ct).ConfigureAwait(false);
        return session is null ? Results.NotFound() : Results.Ok(
            await GetStatusAsync(session, http, admission, runtime, login, ct).ConfigureAwait(false));
    }

    private static async Task WatchAsync(int tenantId, Guid agentId, Guid sessionId, HttpContext http,
        RemoteSupportV3Admission admission, RemoteSupportV3Runtime runtime, IRemoteSupportV3Authority authority,
        TimeProvider clock, CancellationToken ct)
    {
        var client = new ClientKey(tenantId, agentId);
        var login = await ReadAuthorizedAsync(http, client, admission, ct).ConfigureAwait(false);
        if (login is null)
        {
            http.Response.StatusCode = StatusCodes.Status403Forbidden;
            return;
        }

        var key = new RemoteSupportSessionKey(tenantId, agentId, sessionId);
        var snapshot = await authority.GetAsync(key, login.Operator, ct).ConfigureAwait(false);
        if (snapshot is null)
        {
            http.Response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }

        http.Response.ContentType = "text/event-stream";
        http.Response.Headers.CacheControl = "no-store";
        http.Response.Headers["X-Accel-Buffering"] = "no";
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1), clock);
        RemoteSupportV3SessionView? sent = null;
        while (snapshot is not null)
        {
            var current = await GetStatusAsync(snapshot, http, admission, runtime, login, ct).ConfigureAwait(false);
            if (current != sent)
            {
                await http.Response.WriteAsync($"data: {JsonSerializer.Serialize(current, Json)}\n\n", ct).ConfigureAwait(false);
                await http.Response.Body.FlushAsync(ct).ConfigureAwait(false);
                sent = current;
            }
            if (snapshot.IsTerminal || !await timer.WaitForNextTickAsync(ct).ConfigureAwait(false) ||
                !await admission.IsAuthorizedAsync(login, client, ct).ConfigureAwait(false))
                return;

            snapshot = await authority.GetAsync(key, login.Operator, ct).ConfigureAwait(false);
        }
    }

    private static async Task<IResult> IssueViewerTicketAsync(int tenantId, Guid agentId, Guid sessionId, HttpContext http,
        RemoteSupportV3Admission admission, RemoteSupportV3Runtime runtime, CancellationToken ct)
    {
        http.Response.Headers.CacheControl = "no-store";
        var client = new ClientKey(tenantId, agentId);
        var login = await ReadAuthorizedAsync(http, client, admission, ct).ConfigureAwait(false);
        if (login is null) return Results.Forbid();
        if (await OriginMismatchAsync(http, admission, ct).ConfigureAwait(false))
            return Failure("viewer_origin_mismatch", StatusCodes.Status409Conflict);
        var view = runtime.FindView(new(tenantId, agentId, sessionId));
        if (view is null || !await admission.IsSessionAuthorizedAsync(login, client, view.Session, control: false, ct).ConfigureAwait(false) ||
            !RemoteSupportV3Admission.Matches(await admission.GetPresenceAsync(client, ct).ConfigureAwait(false), view.Edge.Agent))
            return Results.NotFound();

        var instanceHeader = http.Request.Headers["X-NetRatel-Viewer-Instance"].ToString();
        Guid? instance = null;
        if (instanceHeader.Length > 0)
        {
            if (!Guid.TryParseExact(instanceHeader, "D", out var parsed) || parsed == Guid.Empty) return Results.NotFound();
            instance = parsed;
        }
        var ticket = view.IssueViewerTicket(login.Operator, instance);
        return ticket is null ? Results.NotFound() : Results.Ok(ticket);
    }

    private static async Task<IResult> IssueControlTicketAsync(int tenantId, Guid agentId, Guid sessionId, HttpContext http,
        [FromQuery(Name = "voice")] string? voiceMode, RemoteSupportV3Admission admission, RemoteSupportV3Runtime runtime,
        CancellationToken ct)
    {
        http.Response.Headers.CacheControl = "no-store";
        var client = new ClientKey(tenantId, agentId);
        var login = await ReadAuthorizedAsync(http, client, admission, ct).ConfigureAwait(false);
        if (login is null)
            return Results.Forbid();
        if (await OriginMismatchAsync(http, admission, ct).ConfigureAwait(false))
            return Failure("viewer_origin_mismatch", StatusCodes.Status409Conflict);

        var view = runtime.FindView(new(tenantId, agentId, sessionId));
        if (view?.Session.Operator != login.Operator ||
            !Guid.TryParseExact(http.Request.Headers["X-NetRatel-Viewer-Instance"].ToString(), "D", out var instance) ||
            instance != view.ViewerInstance ||
            !RemoteSupportV3Admission.Matches(await admission.GetPresenceAsync(client, ct).ConfigureAwait(false), view.Edge.Agent))
            return Results.NotFound();

        if (voiceMode == "1")
        {
            if (!await RemoteSupportVoiceRelay.AuthorizedAsync(admission, login, view, ct)) return Results.Forbid();
            return view.VoiceTicket(login.Operator, instance) is { } voice ? Results.Ok(voice) :
                Failure("voice_unavailable", StatusCodes.Status409Conflict);
        }

        if (await GetControlPolicyBlockerAsync(view.Session, client, admission, login, ct).ConfigureAwait(false) is { } policy)
            return Failure(policy, StatusCodes.Status403Forbidden);
        var ticket = view.IssueControlTicket(login.Operator, instance);
        return ticket is null ? Failure(view.GetControlBlocker(login.Operator) ?? RemoteSupportV3Readiness.ControlSessionNotReady,
            StatusCodes.Status409Conflict) : Results.Ok(ticket);
    }

    private static async Task ControlAsync(int tenantId, Guid agentId, Guid sessionId, HttpContext http,
        RemoteSupportV3Admission admission, RemoteSupportV3Runtime runtime, RemoteSupportV3ControlRelay relay, CancellationToken ct)
    {
        http.Response.Headers.CacheControl = "no-store";
        var client = new ClientKey(tenantId, agentId);
        var login = await ReadAuthorizedAsync(http, client, admission, ct).ConfigureAwait(false);
        if (!http.WebSockets.IsWebSocketRequest || !await admission.AllowsOriginAsync(http.Request.Headers.Origin.ToString(), ct).ConfigureAwait(false) ||
            login is null)
        {
            http.Response.StatusCode = StatusCodes.Status403Forbidden;
            return;
        }
        var view = runtime.FindView(new(tenantId, agentId, sessionId));
        if (http.Request.Query["voice"] == "1")
        {
            if (view is null || !await RemoteSupportVoiceRelay.AuthorizedAsync(admission, login, view, ct))
            {
                http.Response.StatusCode = StatusCodes.Status403Forbidden;
                return;
            }
            using var voice = await http.WebSockets.AcceptWebSocketAsync();
            await http.RequestServices.GetRequiredService<RemoteSupportVoiceRelay>().RunAsync(voice, view, login, ct);
            return;
        }
        if (view?.Session.Operator != login.Operator || !view.Edge.AttendedInput || !view.HasCurrentManagedTarget() ||
            !RemoteSupportV3Admission.Matches(await admission.GetPresenceAsync(client, ct).ConfigureAwait(false), view.Edge.Agent))
        {
            http.Response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }
        if (!await admission.IsSessionAuthorizedAsync(login, client, view.Session, control: true, ct).ConfigureAwait(false))
        {
            http.Response.StatusCode = StatusCodes.Status403Forbidden;
            return;
        }

        using var socket = await http.WebSockets.AcceptWebSocketAsync().ConfigureAwait(false);
        await relay.RunAsync(socket, view, login, http.Request.Query["inputResults"] == "1", ct, http.Request.Query["paste"] == "1").ConfigureAwait(false);
    }

    private static async Task<IResult> StopAsync(int tenantId, Guid agentId, Guid sessionId, HttpContext http,
        RemoteSupportV3Admission admission, RemoteSupportV3Runtime runtime, IRemoteSupportV3Authority authority, CancellationToken ct)
    {
        http.Response.Headers.CacheControl = "no-store";
        var login = await ReadAuthorizedAsync(http, new(tenantId, agentId), admission, ct).ConfigureAwait(false);
        if (login is null) return Results.Forbid();

        var key = new RemoteSupportSessionKey(tenantId, agentId, sessionId);
        var db = http.RequestServices.GetRequiredService<OrchestratorDbContext>();
        if (await RemoteSupportLifecycleStore.WindowsRows(db).AnyAsync(r => r.Id == sessionId && r.AgentId == agentId &&
            r.TenantId == tenantId && r.InitiatingOperatorId == login.Operator.Subject &&
            r.V3OperatorLoginSession == login.Operator.LoginSession, ct))
        {
            await RemoteSupportLifecycleStore.ChangeWindowsAsync(db, key, login.Operator, null, "stopped", ct);
            return Results.NoContent();
        }
        var view = runtime.FindView(key);
        if (view?.Session.Operator == login.Operator) view.Cancel();
        var result = await authority.ChangeAsync(new StopRemoteSupportV3(key, Guid.NewGuid(), login.Operator), ct).ConfigureAwait(false);
        if (result.Disposition == RemoteSupportV3Disposition.Applied) return Results.NoContent();

        var existing = await authority.GetAsync(key, login.Operator, ct).ConfigureAwait(false);
        return existing is { IsTerminal: true } ? Results.NoContent() : Results.NotFound();
    }

    private static async Task ViewAsync(int tenantId, Guid agentId, Guid sessionId, HttpContext http,
        RemoteSupportV3Admission admission, RemoteSupportV3Runtime runtime, RemoteSupportV3Relay relay, CancellationToken ct)
    {
        http.Response.Headers.CacheControl = "no-store";
        if (!http.WebSockets.IsWebSocketRequest || !await admission.AllowsOriginAsync(http.Request.Headers.Origin.ToString(), ct).ConfigureAwait(false))
        {
            http.Response.StatusCode = StatusCodes.Status403Forbidden;
            return;
        }
        var client = new ClientKey(tenantId, agentId);
        var login = await ReadAuthorizedAsync(http, client, admission, ct).ConfigureAwait(false);
        if (login is null)
        {
            http.Response.StatusCode = StatusCodes.Status403Forbidden;
            return;
        }
        if (http.WebSockets.WebSocketRequestedProtocols.Contains("netratel.windows.v1", StringComparer.Ordinal))
        {
            if (runtime.FindAgent(client) is not { BrowserRdp: true } edge || !admission.HasManagedStepUp(login))
            {
                http.Response.StatusCode = StatusCodes.Status403Forbidden;
                return;
            }
            await http.RequestServices.GetRequiredService<WindowsDesktopRelay>().RunAsync(http,
                new(tenantId, agentId, sessionId), login, edge, ct);
            return;
        }
        var view = runtime.FindView(new(tenantId, agentId, sessionId));
        if (view?.Session.Operator != login.Operator || !view.HasCurrentManagedTarget() ||
            !await admission.IsSessionAuthorizedAsync(login, client, view.Session, control: false, ct).ConfigureAwait(false) ||
            !RemoteSupportV3Admission.Matches(await admission.GetPresenceAsync(client, ct).ConfigureAwait(false), view.Edge.Agent))
        {
            http.Response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }

        using var socket = await http.WebSockets.AcceptWebSocketAsync(new WebSocketAcceptContext
        {
            KeepAliveInterval = TimeSpan.FromSeconds(15),
            KeepAliveTimeout = TimeSpan.FromSeconds(10)
        }).ConfigureAwait(false);
        await relay.RunAsync(socket, view, login, http.Request.Query["quality"] == "1", ct,
            displaysRequested: http.Request.Query["displays"] == "1").ConfigureAwait(false);
    }

    private static async Task<RemoteSupportV3Login?> ReadAuthorizedAsync(HttpContext http, ClientKey client,
        RemoteSupportV3Admission admission, CancellationToken ct)
    {
        var login = await admission.ReadLoginAsync(http).ConfigureAwait(false);
        return login is not null && await admission.IsAuthorizedAsync(login, client, ct).ConfigureAwait(false)
            ? login : null;
    }

    private static async Task<(RemoteSupportV3ControlEdge? Edge, string? Reason, string? ClientVersion, string? HostStatus)> FindReadyEdgeAsync(ClientKey client, HttpContext http,
        RemoteSupportV3Admission admission, RemoteSupportV3Runtime runtime, CancellationToken ct, bool managedDesktop = false)
    {
        string? hostStatus = null;
        (RemoteSupportV3ControlEdge?, string, string?, string?) Blocked(string code, string? clientVersion = null)
        {
            admission.LogBlocker(client, code);
            return (null, code, clientVersion, hostStatus);
        }

        if (await admission.GatewayPolicyBlockerAsync(client, managedDesktop, ct).ConfigureAwait(false) is { } policy)
            return Blocked(policy);
        if (await OriginMismatchAsync(http, admission, ct).ConfigureAwait(false)) return Blocked("viewer_origin_mismatch");
        var presence = await admission.GetPresenceAsync(client, ct).ConfigureAwait(false);
        if (!presence.IsAuthoritative || presence.Status != ClientPresenceStatus.Online) return Blocked("client_offline");
        hostStatus = RemoteSupportV3ManagedSignInHostStatus.Read(presence.Capabilities);
        var version = presence.AgentVersion is { Length: <= 80 } value && NuGetVersion.TryParse(value, out var parsed)
            ? parsed : null;
        var clientVersion = version?.ToNormalizedString();
        if (RemoteSupportV3Readiness.ClientBlocker(presence.Capabilities) is { } clientBlocker)
        {
            if (clientBlocker == RemoteSupportV3Readiness.MissingClientReadiness && version is not null && version < FirstV3Client)
                clientBlocker = RemoteSupportV3Readiness.UnsupportedClientVersion;
            return Blocked(clientBlocker, clientVersion);
        }
        var edge = runtime.FindAgent(client);
        return edge is not null && RemoteSupportV3Admission.Matches(presence, edge.Agent)
            ? (edge, null, clientVersion, hostStatus) : Blocked("client_gateway_unavailable", clientVersion);
    }

    private static async Task<bool> OriginMismatchAsync(HttpContext http, RemoteSupportV3Admission admission, CancellationToken ct) =>
        http.Request.Headers.Origin.ToString() is { Length: > 0 } origin &&
        !await admission.AllowsOriginAsync(origin, ct).ConfigureAwait(false);

    private static async Task<RemoteSupportV3SessionView> GetStatusAsync(RemoteSupportV3Session snapshot, HttpContext http,
        RemoteSupportV3Admission admission, RemoteSupportV3Runtime runtime, RemoteSupportV3Login login, CancellationToken ct)
    {
        var blocker = snapshot.IsTerminal ? null : await GetControlBlockerAsync(snapshot, http, admission, runtime, login, ct)
            .ConfigureAwait(false);
        return new(snapshot.Key.RemoteSupportSessionId, snapshot.State.ToString(), snapshot.FailureCode,
            snapshot.ExpiresAtUtc, snapshot.ConsentDeadlineUtc, snapshot.CreatedAtUtc, snapshot.ReconnectDeadlineUtc, snapshot.RouteEpoch,
            snapshot.IsTerminal ? snapshot.UpdatedAtUtc : null, !snapshot.IsTerminal && blocker is null)
        {
            ControlUnavailableReason = blocker,
            AccessMode = snapshot.ManagedDesktopEnrollmentId.HasValue
                ? RemoteSupportV3AccessMode.ManagedDesktop : RemoteSupportV3AccessMode.Attended
        };
    }

    private static async Task<string?> GetControlBlockerAsync(RemoteSupportV3Session snapshot, HttpContext http,
        RemoteSupportV3Admission admission, RemoteSupportV3Runtime runtime, RemoteSupportV3Login login, CancellationToken ct)
    {
        var client = new ClientKey(snapshot.Key.TenantId, snapshot.Key.AgentId);
        if (await GetControlPolicyBlockerAsync(snapshot, client, admission, login, ct).ConfigureAwait(false) is { } policy)
            return policy;
        var (edge, reason, _, _) = await FindReadyEdgeAsync(client, http, admission, runtime, ct,
            managedDesktop: snapshot.ManagedDesktopEnrollmentId.HasValue).ConfigureAwait(false);
        if (reason is not null) return reason;
        if (edge is not { AttendedInput: true }) return RemoteSupportV3Readiness.ClientInputUnsupported;
        var view = runtime.FindView(snapshot.Key);
        if (snapshot.State != RemoteSupportV3State.Viewing || view is null || view.Edge != edge)
            return RemoteSupportV3Readiness.ControlSessionNotReady;
        return view.GetControlBlocker(login.Operator);
    }

    private static async Task<string?> GetControlPolicyBlockerAsync(RemoteSupportV3Session snapshot, ClientKey client,
        RemoteSupportV3Admission admission, RemoteSupportV3Login login, CancellationToken ct)
    {
        if (snapshot.ManagedDesktopEnrollmentId.HasValue)
            return await admission.IsSessionAuthorizedAsync(login, client, snapshot, control: true, ct).ConfigureAwait(false)
                ? null : RemoteSupportV3Readiness.ControlPermissionRequired;
        return !await admission.HasControlPermissionAsync(login, client, ct).ConfigureAwait(false)
            ? RemoteSupportV3Readiness.ControlPermissionRequired
            : await admission.ControlPolicyBlockerAsync(client, ct).ConfigureAwait(false);
    }

    private static IResult Failure(string code, int status) => Results.Problem(statusCode: status,
        extensions: new Dictionary<string, object?> { ["code"] = code });
}
