using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using NetRatel.API.Services.RemoteSupport;
using NetRatel.Application.Events;
using NetRatel.Application.RemoteSupport;
using NetRatel.Infrastructure.Persistence;
using NetRatel.Shared.Contracts.RemoteSupport;

namespace NetRatel.API.Endpoints;

internal static class RemoteSupportSettingsEndpoints
{
    private const string Path = "/api/v2/tenants/{tenantId:int}/remote-support/settings";

    public static void MapRemoteSupportSettingsEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup(Path).RequireAuthorization("InstanceAdministrator", "InteractiveAccount");
        group.MapGet("", ReadAsync);
        group.MapPut("", UpdateAsync);
    }

    private static async Task<IResult> ReadAsync(int tenantId, Guid? agentId, string? search, HttpContext http,
        OrchestratorDbContext db, RemoteSupportV3Admission admission, CancellationToken ct)
    {
        http.Response.Headers.CacheControl = "no-store";
        if (await admission.ReadLoginAsync(http).ConfigureAwait(false) is null) return Results.Forbid();

        var tenant = await db.Tenants.AsNoTracking().SingleOrDefaultAsync(item => item.Id == tenantId && item.DeletedAtUtc == null, ct);
        if (tenant is null) return Results.NotFound();
        var name = search?.Trim().ToLowerInvariant();
        if (name?.Length > 128) return Results.BadRequest(new { code = "invalid_device_search" });

        var devices = Devices(db, tenantId).AsNoTracking();
        if (agentId is not null)
            devices = devices.Where(agent => agent.Id == agentId);
        if (!string.IsNullOrEmpty(name))
            devices = devices.Where(agent => (agent.FriendlyName ?? agent.Name ?? "").ToLower().Contains(name));
        var rows = await devices.OrderBy(agent => agent.FriendlyName ?? agent.Name).ThenBy(agent => agent.Id)
            .Select(agent => new { agent.Id, Name = agent.FriendlyName ?? agent.Name, agent.RemoteSupportMode })
            .Take(50).ToArrayAsync(ct);
        var settings = rows.Select(device => new RemoteSupportDeviceSettings(device.Id,
            device.Name ?? device.Id.ToString("D"), device.RemoteSupportMode,
            RemoteSupportV3Policy.EffectiveMode(tenant.RemoteSupportMode, device.RemoteSupportMode))).ToArray();
        var origin = await admission.GetViewerOriginAsync(ct).ConfigureAwait(false);
        return Results.Ok(new RemoteSupportSettings(tenant.RemoteSupportMode, origin is not null, admission.TopologySupported, settings));
    }

    private static async Task<IResult> UpdateAsync(int tenantId, [FromBody] UpdateRemoteSupportSettings request, HttpContext http,
        OrchestratorDbContext db, RemoteSupportV3Admission admission, IEventRecorder events, ICorrelationContext correlation,
        TimeProvider clock, CancellationToken ct)
    {
        if (await admission.ReadLoginAsync(http).ConfigureAwait(false) is not { } login ||
            login.Principal.HasClaim("auth_mode", "local") && http.Request.Headers["X-NetRatel-Account-Request"] != "1")
            return Results.Forbid();
        if (request.AgentId == Guid.Empty || request.AgentId is null && request.Mode is null ||
            request.Mode is { } mode && !Enum.IsDefined(mode) ||
            request.AgentId is not null && request.Mode == RemoteSupportAccessMode.SelectedDevicesOnly)
            return Results.BadRequest(new { code = "invalid_remote_support_mode" });

        var tenant = await db.Tenants.SingleOrDefaultAsync(item => item.Id == tenantId && item.DeletedAtUtc == null, ct);
        if (tenant is null) return Results.NotFound();
        var agent = request.AgentId is { } agentId
            ? await Devices(db, tenantId).SingleOrDefaultAsync(item => item.Id == agentId, ct)
            : null;
        if (request.AgentId is not null && agent is null) return Results.NotFound();

        RemoteSupportAccessMode? previous = agent is null ? tenant.RemoteSupportMode : agent.RemoteSupportMode;
        if (previous == request.Mode) return Results.NoContent();
        if (previous != request.ExpectedMode) return PolicyChanged();
        var effective = agent is null ? request.Mode!.Value : RemoteSupportV3Policy.EffectiveMode(tenant.RemoteSupportMode, request.Mode);
        if (effective != RemoteSupportAccessMode.Disabled)
        {
            if (!admission.TopologySupported) return Results.Conflict(new { code = "unsupported_topology" });
            if (await admission.GetViewerOriginAsync(ct).ConfigureAwait(false) is null)
                return Results.Conflict(new { code = "invalid_viewer_origin" });
        }

        if (agent is null)
        {
            tenant.RemoteSupportMode = request.Mode!.Value;
            tenant.UpdatedAtUtc = clock.GetUtcNow();
            tenant.Version++;
        }
        else agent.RemoteSupportMode = request.Mode;

        try
        {
            // The existing outbox recorder saves tracked changes and their audit row together.
            await events.RecordAsync(new DomainEvent
            {
                EventType = "remote-support.settings.updated",
                Source = "Orchestration",
                CorrelationId = correlation.GetOrCreate(),
                TenantId = tenantId.ToString(System.Globalization.CultureInfo.InvariantCulture),
                EntityId = request.AgentId?.ToString("D") ?? tenantId.ToString(System.Globalization.CultureInfo.InvariantCulture),
                Severity = "Info",
                Message = "Attended remote support settings updated.",
                Payload = new { tenantId, request.AgentId, Operator = login.Operator.Subject, PreviousMode = previous, request.Mode }
            }, ct);
        }
        catch (DbUpdateConcurrencyException) { return PolicyChanged(); }
        return Results.NoContent();
    }

    private static IQueryable<Agent> Devices(OrchestratorDbContext db, int tenantId) =>
        db.Agents.Where(agent => agent.TenantId == tenantId && agent.IsEnabled && agent.Status == AgentStatus.Active &&
            agent.RevokedAtUtc == null && agent.DeletedAtUtc == null && agent.SupersededByAgentId == null);

    private static IResult PolicyChanged() => Results.Conflict(new { code = "remote_support_settings_changed" });
}
