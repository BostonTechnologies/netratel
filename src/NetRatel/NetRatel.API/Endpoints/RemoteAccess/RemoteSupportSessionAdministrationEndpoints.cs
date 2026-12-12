using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using NetRatel.API.Security;
using NetRatel.API.Services.RemoteSupport;
using NetRatel.Application.RemoteSupport;
using NetRatel.Infrastructure.Persistence;
using NetRatel.Shared.Contracts.RemoteSupport;

namespace NetRatel.API.Endpoints;

internal static class RemoteSupportSessionAdministrationEndpoints
{
    public static void MapRemoteSupportSessionAdministration(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/v2/tenants/{tenantId:int}/remote-support/v3/sessions")
            .WithTags("Gateway Remote Support")
            .RequireAuthorization("RemoteSupportOperator", "InteractiveAccount");
        group.AddEndpointFilter(LocalCookieMutationFilter.InvokeAsync);
        group.MapGet("", ListAsync)
            .Produces<RemoteSupportV3SessionAdministrationEntry[]>()
            .Produces(StatusCodes.Status400BadRequest)
            .Produces(StatusCodes.Status403Forbidden);
        group.MapPost("/{sessionId:guid}/terminate", TerminateAsync)
            .WithMetadata(new RequestSizeLimitAttribute(1024))
            .Produces(StatusCodes.Status204NoContent)
            .Produces(StatusCodes.Status400BadRequest)
            .Produces(StatusCodes.Status403Forbidden)
            .Produces(StatusCodes.Status404NotFound)
            .Produces(StatusCodes.Status409Conflict);
    }

    private static async Task<IResult> ListAsync(int tenantId, bool? history, Guid? agentId, Guid? sessionId,
        string? state, DateTimeOffset? since, DateTimeOffset? before, HttpContext http,
        RemoteSupportV3Admission admission, OrchestratorDbContext db, TimeProvider clock, CancellationToken ct)
    {
        http.Response.Headers.CacheControl = "no-store";
        if (await admission.ReadTenantAdministratorAsync(http, tenantId, ct).ConfigureAwait(false) is null)
            return Results.Forbid();
        if (agentId == Guid.Empty || sessionId == Guid.Empty || since >= before ||
            state is not null && !Enum.GetNames<RemoteSupportV3State>().Contains(state, StringComparer.OrdinalIgnoreCase))
            return Results.BadRequest(new { code = "invalid_session_filter" });

        var now = clock.GetUtcNow();
        var cutoff = now.Subtract(RemoteSupportV3Session.MetadataRetention);
        var sessions = ForTenant(db, tenantId);
        sessions = history == true
            ? sessions.Where(row => row.TerminalAtUtc >= cutoff)
            : sessions.Where(row => row.TerminalAtUtc == null && row.ExpiresAtUtc > now);
        if (agentId is { } agent) sessions = sessions.Where(row => row.AgentId == agent);
        if (sessionId is { } id) sessions = sessions.Where(row => row.Id == id);
        if (since is { } from) sessions = sessions.Where(row => row.CreatedAtUtc >= from.ToUniversalTime());
        if (before is { } until) sessions = sessions.Where(row => row.CreatedAtUtc < until.ToUniversalTime());
        if (state is not null)
        {
            var name = Enum.Parse<RemoteSupportV3State>(state, ignoreCase: true).ToString();
            sessions = sessions.Where(row => row.State == name);
        }
        var results = await sessions.OrderByDescending(row => row.CreatedAtUtc).ThenByDescending(row => row.Id)
            .Take(100).Select(row => new RemoteSupportV3SessionAdministrationEntry(row.Id, row.AgentId,
                row.TargetKind, row.State, row.TerminalReasonCode, row.CreatedAtUtc, row.UpdatedAtUtc,
                row.ExpiresAtUtc, row.TerminalAtUtc)).ToArrayAsync(ct).ConfigureAwait(false);
        return Results.Ok(results);
    }

    private static async Task<IResult> TerminateAsync(int tenantId, Guid sessionId, RemoteSupportV3TerminateRequest request,
        HttpContext http, RemoteSupportV3Admission admission, OrchestratorDbContext db, IRemoteSupportV3Authority authority,
        RemoteSupportV3Runtime runtime, CancellationToken ct)
    {
        http.Response.Headers.CacheControl = "no-store";
        if (await admission.ReadTenantAdministratorAsync(http, tenantId, ct).ConfigureAwait(false) is not { } login)
            return Results.Forbid();
        if (request.RequestId == Guid.Empty) return Results.BadRequest(new { code = "invalid_request" });
        var row = await ForTenant(db, tenantId).Where(row => row.Id == sessionId)
            .Select(row => new { row.AgentId, row.TerminalAtUtc, row.TargetKind }).SingleOrDefaultAsync(ct).ConfigureAwait(false);
        if (row is null) return Results.NotFound();
        if (row.TerminalAtUtc is not null) return Results.NoContent();
        var key = new RemoteSupportSessionKey(tenantId, row.AgentId, sessionId);
        if (row.TargetKind == RemoteSupportLifecycleStore.WindowsTarget)
        {
            await RemoteSupportLifecycleStore.ChangeWindowsAsync(db, key, null, null,
                "administrator_stop", ct, login.Operator.Subject);
            return Results.NoContent();
        }
        var result = await authority.ChangeAsync(new TerminateRemoteSupportV3(key, request.RequestId, login.Operator.Subject), ct)
            .ConfigureAwait(false);
        if (result is { Disposition: RemoteSupportV3Disposition.Applied or RemoteSupportV3Disposition.Duplicate, Session.IsTerminal: true })
        {
            runtime.FindView(key)?.Cancel();
            RemoteSupportV3Diagnostics.Lifecycle.Add(1, new KeyValuePair<string, object?>("stage", "administrator_stop"));
            return Results.NoContent();
        }
        var ended = await ForTenant(db, tenantId).AnyAsync(row => row.Id == sessionId && row.TerminalAtUtc != null, ct)
            .ConfigureAwait(false);
        return ended ? Results.NoContent() : Results.Conflict(new { code = "session_termination_conflict" });
    }

    private static IQueryable<RemoteSupportSessionRecord> ForTenant(OrchestratorDbContext db, int tenantId) =>
        db.RemoteSupportSessions.AsNoTracking().Where(row => row.TenantId == tenantId &&
            row.ContractVersion == RemoteSupportV3Session.ContractVersion);
}
