using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using NetRatel.API.Services.AgentDirectory;
using NetRatel.API.Services.RemoteSupport;
using NetRatel.Application.Events;
using NetRatel.Application.RemoteSupport;
using NetRatel.Infrastructure.Persistence;
using NetRatel.ServiceDefaults;
using NetRatel.Shared.Contracts.RemoteSupport;

namespace NetRatel.API.Endpoints;

internal static class RemoteSupportSettingsEndpoints
{
    private const string Path = "/api/v2/tenants/{tenantId:int}/remote-support/settings";
    private const int DeviceLimit = 50;

    public static void MapRemoteSupportSettingsEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup(Path).RequireAuthorization("InstanceAdministrator", "InteractiveAccount");
        group.MapGet("", ReadAsync).Produces<RemoteSupportSettings>();
        group.MapPut("", UpdateAsync).Produces(StatusCodes.Status204NoContent);
    }

    private static bool Verified(HttpContext http, RemoteSupportV3Admission admission, RemoteSupportV3Login login,
        ManagedPolicyProof proof) => admission.HasManagedStepUp(login) ||
            !login.UsesLocalSignIn && proof.Matches(http.Request.Headers[ManagedPolicyProof.Header],
                http.Request.Headers.Authorization.ToString());

    private static async Task<IResult> ReadAsync(int tenantId, Guid? agentId, string? search, HttpContext http,
        OrchestratorDbContext db, RemoteSupportV3Admission admission, ManagedPolicyProof proof, CancellationToken ct)
    {
        http.Response.Headers.CacheControl = "no-store";
        if (await admission.ReadLoginAsync(http).ConfigureAwait(false) is not { } login) return Results.Forbid();

        var tenant = await db.Tenants.AsNoTracking().SingleOrDefaultAsync(item => item.Id == tenantId && item.DeletedAtUtc == null, ct);
        if (tenant is null) return Results.NotFound();
        var name = search?.Trim();
        if (name?.Length > 128) return Results.BadRequest(new { code = "invalid_device_search" });

        var devices = Devices(db, tenantId).AsNoTracking();
        if (agentId is not null)
            devices = devices.Where(agent => agent.Id == agentId);
        if (!string.IsNullOrEmpty(name))
        {
            var term = name.ToLowerInvariant();
            devices = devices.Where(agent => agent.DeviceInfoJson != null ||
                (agent.FriendlyName ?? "").ToLower().Contains(term) || (agent.Name ?? "").ToLower().Contains(term));
        }

        var rows = devices.OrderBy(agent => agent.FriendlyName ?? agent.Name).ThenBy(agent => agent.Id)
            .Select(agent => new { agent.Id, agent.Name, agent.FriendlyName, agent.DeviceInfoJson, agent.RemoteSupportMode });
        if (string.IsNullOrEmpty(name)) rows = rows.Take(DeviceLimit);

        var settings = new List<RemoteSupportDeviceSettings>(DeviceLimit);
        await foreach (var device in rows.AsAsyncEnumerable().WithCancellation(ct))
        {
            var enrollmentName = Guid.TryParse(device.Name, out var storedId) && storedId == device.Id ? null : device.Name;
            var directory = AgentDirectoryPresentation.Create(tenantId, device.Id, enrollmentName, true,
                device.DeviceInfoJson, tenant.Name, friendlyName: device.FriendlyName);
            var label = directory.FriendlyName ?? directory.HostName ?? directory.DisplayName;
            if (directory.HostName is { } host && !string.Equals(label, host, StringComparison.OrdinalIgnoreCase))
                label = $"{label} ({host})";
            if (!string.IsNullOrEmpty(name) && !label.Contains(name, StringComparison.OrdinalIgnoreCase) &&
                enrollmentName?.Contains(name, StringComparison.OrdinalIgnoreCase) != true)
                continue;

            settings.Add(new(device.Id, label, device.RemoteSupportMode,
                RemoteSupportV3Policy.EffectiveMode(tenant.RemoteSupportMode, device.RemoteSupportMode)));
            if (settings.Count == DeviceLimit) break;
        }

        var selected = await Devices(db, tenantId).AsNoTracking()
            .Where(agent => agent.RemoteSupportMode == RemoteSupportAccessMode.ViewOnly ||
                agent.RemoteSupportMode == RemoteSupportAccessMode.AttendedControl)
            .OrderBy(agent => agent.Id).Select(agent => new { agent.Id, agent.RemoteSupportMode }).ToArrayAsync(ct);
        var origin = await admission.GetViewerOriginAsync(ct).ConfigureAwait(false);
        return Results.Ok(new RemoteSupportSettings(tenant.RemoteSupportMode, origin is not null, admission.TopologySupported,
            settings.OrderBy(device => device.Name, StringComparer.OrdinalIgnoreCase).ToArray())
        {
            Extensions = TenantRemoteSupportExtensions.Read(tenant),
            ExtensionDefaults = admission.ExtensionDefaults(tenantId),
            ManagedVerificationRequired = !Verified(http, admission, login, proof),
            LocalReauthentication = login.UsesLocalSignIn,
            ManagedAccess = ManagedAccessPolicy.Read(tenant.ManagedAccessPolicyJson),
            AvailableGroups = await db.ExecutionGroups.AsNoTracking().Where(g => g.TenantId == tenantId && g.Enabled && !g.Archived)
                .ToDictionaryAsync(g => g.Id, g => g.Name, ct),
            TenantVersion = tenant.Version,
            SessionLimits = new(tenant.RemoteSupportMaximumSessionMinutes, tenant.RemoteSupportConsentTimeoutSeconds),
            SelectedAgentIds = selected.Select(agent => agent.Id).ToArray(),
            SelectedAccess = selected.Length > 0 && selected.All(agent => agent.RemoteSupportMode == RemoteSupportAccessMode.AttendedControl)
                ? RemoteSupportAccessMode.AttendedControl : RemoteSupportAccessMode.ViewOnly
        });
    }

    private static async Task<IResult> UpdateAsync(int tenantId, [FromBody] UpdateRemoteSupportSettings request, HttpContext http,
        OrchestratorDbContext db, RemoteSupportV3Admission admission, ManagedPolicyProof proof, IEventRecorder events, ICorrelationContext correlation,
        TimeProvider clock, CancellationToken ct)
    {
        if (await admission.ReadLoginAsync(http).ConfigureAwait(false) is not { } login ||
            login.Principal.HasClaim("auth_mode", "local") && http.Request.Headers["X-NetRatel-Account-Request"] != "1")
            return Results.Forbid();
        if (request.AgentId == Guid.Empty || request.AgentId is null && request.Mode is null ||
            request.Mode is { } mode && (!Enum.IsDefined(mode) || request.AgentId is not null && !RemoteSupportV3Policy.IsDeviceMode(mode)))
            return Results.BadRequest(new { code = "invalid_remote_support_mode" });
        if (request.SessionLimits is { } limits && (request.AgentId is not null || request.ExpectedTenantVersion is null || !limits.IsValid()))
            return Results.BadRequest(new { code = "invalid_remote_support_session_limits" });
        if (request.Extensions is not null && (request.AgentId is not null || request.ExpectedTenantVersion is null))
            return Results.BadRequest(new { code = "invalid_remote_support_extensions" });
        var selection = request.Selection;
        var retainsSelection = request.Mode == request.ExpectedMode &&
            (request.SessionLimits is not null || request.ManagedAccess is not null || request.Extensions is not null);
        var missingSelection = request.Mode == RemoteSupportAccessMode.SelectedDevicesOnly && selection is null && !retainsSelection;
        if (missingSelection || selection is not null && (request.Mode != RemoteSupportAccessMode.SelectedDevicesOnly ||
                selection.Access is not (RemoteSupportAccessMode.ViewOnly or RemoteSupportAccessMode.AttendedControl) ||
                selection.AgentIds is null || selection.AgentIds.Contains(Guid.Empty)))
            return Results.BadRequest(new { code = "invalid_remote_support_selection" });

        var tenant = await db.Tenants.SingleOrDefaultAsync(item => item.Id == tenantId && item.DeletedAtUtc == null, ct);
        if (tenant is null) return Results.NotFound();
        var agent = request.AgentId is { } agentId
            ? await Devices(db, tenantId).SingleOrDefaultAsync(item => item.Id == agentId, ct)
            : null;
        if (request.AgentId is not null && agent is null) return Results.NotFound();

        RemoteSupportAccessMode? previous = agent is null ? tenant.RemoteSupportMode : agent.RemoteSupportMode;
        var previousLimits = new RemoteSupportSessionLimits(tenant.RemoteSupportMaximumSessionMinutes, tenant.RemoteSupportConsentTimeoutSeconds);
        var previousExtensions = TenantRemoteSupportExtensions.Read(tenant);
        var managedChange = request.ManagedAccess is not null || request.Extensions?.ManagedSettingsDifferFrom(previousExtensions) == true;
        if (managedChange && !Verified(http, admission, login, proof))
            return Results.Json(new { code = "managed_policy_verification_required" },
                statusCode: StatusCodes.Status428PreconditionRequired);
        if (request.ManagedAccess is { } managed)
        {
            if (agent is not null || request.ExpectedTenantVersion is null || !managed.Valid())
                return Results.BadRequest(new { code = "invalid_managed_access_policy" });
            var ids = managed.Include.Concat(managed.Exclude).Distinct().ToArray();
            if (await db.Agents.CountAsync(a => a.TenantId == tenantId && ids.Contains(a.Id), ct) != ids.Length ||
                await db.ExecutionGroups.CountAsync(g => g.TenantId == tenantId && g.Enabled && !g.Archived &&
                    managed.Groups.Contains(g.Id), ct) != managed.Groups.Distinct().Count())
                return Results.BadRequest(new { code = "invalid_managed_access_scope" });
            tenant.ManagedAccessPolicyJson = System.Text.Json.JsonSerializer.Serialize(managed);
        }
        if (previous != request.ExpectedMode || selection is not null && tenant.Version != selection.ExpectedTenantVersion ||
            request.ExpectedTenantVersion is { } expected && tenant.Version != expected)
            return PolicyChanged();
        if (request.ManagedAccess is null && selection is null && previous == request.Mode &&
            (request.SessionLimits is null || request.SessionLimits == previousLimits) &&
            (request.Extensions is null || request.Extensions == previousExtensions))
            return Results.NoContent();
        var effective = agent is null ? request.Mode!.Value : RemoteSupportV3Policy.EffectiveMode(tenant.RemoteSupportMode, request.Mode);
        if (effective != RemoteSupportAccessMode.Disabled)
        {
            if (!admission.TopologySupported) return Results.Conflict(new { code = "unsupported_topology" });
            if (await admission.GetViewerOriginAsync(ct).ConfigureAwait(false) is null)
                return Results.Conflict(new { code = "invalid_viewer_origin" });
        }

        Guid[]? previousSelection = null;
        if (selection is not null)
        {
            var selectedIds = selection.AgentIds.ToHashSet();
            if (await Devices(db, tenantId).CountAsync(device => selectedIds.Contains(device.Id), ct) != selectedIds.Count)
                return Results.NotFound(new { code = "remote_support_device_not_available" });

            var affected = await db.Agents.Where(device => device.TenantId == tenantId &&
                (selectedIds.Contains(device.Id) || device.RemoteSupportMode == RemoteSupportAccessMode.ViewOnly ||
                    device.RemoteSupportMode == RemoteSupportAccessMode.AttendedControl)).ToArrayAsync(ct);
            previousSelection = affected.Where(device => device.RemoteSupportMode is
                    RemoteSupportAccessMode.ViewOnly or RemoteSupportAccessMode.AttendedControl)
                .Select(device => device.Id).Order().ToArray();
            foreach (var device in affected)
                device.RemoteSupportMode = selectedIds.Contains(device.Id) ? selection.Access : null;
        }

        if (agent is null) tenant.RemoteSupportMode = request.Mode!.Value;
        else agent.RemoteSupportMode = request.Mode;
        if (request.SessionLimits is { } sessionLimits)
        {
            tenant.RemoteSupportMaximumSessionMinutes = sessionLimits.MaximumSessionMinutes;
            tenant.RemoteSupportConsentTimeoutSeconds = sessionLimits.ConsentTimeoutSeconds;
        }
        if (request.Extensions is { } extensions) TenantRemoteSupportExtensions.Apply(tenant, extensions);
        tenant.UpdatedAtUtc = clock.GetUtcNow();
        tenant.Version++;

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
                Message = "Remote support settings updated.",
                Payload = new
                {
                    tenantId, request.AgentId, request.ManagedAccess, Operator = login.Operator.Subject, PreviousMode = previous, request.Mode,
                    PreviousSelectedAgentIds = previousSelection, SelectedAgentIds = selection?.AgentIds, SelectedAccess = selection?.Access,
                    PreviousExtensions = previousExtensions, Extensions = request.Extensions ?? previousExtensions,
                    PreviousSessionLimits = previousLimits, EffectiveSessionLimits = request.SessionLimits ?? previousLimits
                }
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
