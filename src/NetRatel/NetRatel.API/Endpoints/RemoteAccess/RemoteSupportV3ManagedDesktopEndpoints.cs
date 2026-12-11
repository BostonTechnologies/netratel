using System.Globalization;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using NetRatel.API.Services.RemoteSupport;
using NetRatel.Application.Events;
using NetRatel.Application.Presence;
using NetRatel.Application.RemoteSupport;
using NetRatel.Infrastructure.Persistence;
using NetRatel.Shared.Contracts.RemoteSupport;

namespace NetRatel.API.Endpoints;

internal static class RemoteSupportV3ManagedDesktopEndpoints
{
    public static void MapManagedDesktopEnrollment(this RouteGroupBuilder parent)
    {
        var group = parent.MapGroup("/managed-desktop-enrollment")
            .RequireAuthorization("InstanceAdministrator", "InteractiveAccount");
        group.MapGet("", ReadAsync)
            .WithSummary("Read managed desktop enrollment and eligible active logons")
            .WithDescription("Requires an instance administrator with recent MFA. Returns the current enrollment and eligible interactive logons for the exact tenant and opted-in Client.")
            .Produces<RemoteSupportV3DesktopEnrollmentState>();
        group.MapPut("", EnrollAsync)
            .WithSummary("Authorize a dedicated Windows desktop")
            .WithDescription("Records or renews customer approval for the configured Windows account on the exact opted-in Client. Requires an instance administrator with recent MFA, a current inventory revision and the current logon fingerprint.")
            .Produces<RemoteSupportV3DesktopEnrollmentView>();
        group.MapDelete("", RevokeAsync)
            .WithSummary("Revoke dedicated desktop enrollment")
            .WithDescription("Revokes the matching enrollment revision, including active managed sessions. Requires an instance administrator with recent MFA.")
            .Produces(StatusCodes.Status204NoContent);
    }

    private static async Task<IResult> ReadAsync(int tenantId, Guid agentId, HttpContext http,
        RemoteSupportV3Admission admission, RemoteSupportV3Runtime runtime, OrchestratorDbContext db,
        TimeProvider clock, CancellationToken ct)
    {
        http.Response.Headers.CacheControl = "no-store";
        var client = new ClientKey(tenantId, agentId);
        if (await ReadAdministratorAsync(http, admission, client, ct) is null) return Results.Forbid();
        var agent = await db.Agents.AsNoTracking().SingleOrDefaultAsync(row => row.Id == agentId && row.TenantId == tenantId, ct);
        if (agent is null) return Results.NotFound();
        var inventory = await ReadInventoryAsync(client, admission, runtime, clock, ct);
        var enrolled = RemoteSupportV3ManagedDesktopEnrollment.ReadForClient(agent.ManagedDesktopEnrollmentJson, tenantId, agentId);
        return Results.Ok(new RemoteSupportV3DesktopEnrollmentState(enrolled is null ? null : ToView(enrolled),
            inventory?.Generation ?? 0, inventory?.FindEnrollmentTarget() is { } target
                ? [new(target.SessionId, target.Label) { EnrollmentLogonFingerprint = target.LogonFingerprint }]
                : []));
    }

    private static async Task<IResult> EnrollAsync(int tenantId, Guid agentId, RemoteSupportV3EnrollDesktopRequest request,
        HttpContext http, RemoteSupportV3Admission admission, RemoteSupportV3Runtime runtime, OrchestratorDbContext db,
        IEventRecorder events, ICorrelationContext correlation, TimeProvider clock, CancellationToken ct)
    {
        var client = new ClientKey(tenantId, agentId);
        if (await ReadAdministratorAsync(http, admission, client, ct) is not { } login) return Results.Forbid();
        var now = clock.GetUtcNow();
        if (request.WindowsSessionId <= 0 || request.InventoryGeneration <= 0 ||
            !RemoteSupportV3Protocol.ValidText(request.CustomerApprovalReference, 120) ||
            request.ExpiresAtUtc <= now || request.ExpiresAtUtc > now.AddDays(7))
            return Results.BadRequest(new { code = "invalid_managed_desktop_enrollment" });
        var inventory = await ReadInventoryAsync(client, admission, runtime, clock, ct);
        var target = inventory?.FindEnrollmentTarget();
        if (target is null || target.SessionId != request.WindowsSessionId ||
            inventory?.Generation != request.InventoryGeneration || target.LogonFingerprint != request.ExpectedLogonFingerprint)
            return Results.Conflict(new { code = "target_changed" });

        var tenant = await db.Tenants.SingleOrDefaultAsync(row => row.Id == tenantId && row.DeletedAtUtc == null, ct);
        var agent = await db.Agents.SingleOrDefaultAsync(row => row.Id == agentId && row.TenantId == tenantId &&
            row.IsEnabled && row.Status == AgentStatus.Active && row.RevokedAtUtc == null && row.DeletedAtUtc == null &&
            row.SupersededByAgentId == null, ct);
        if (tenant is null || agent is null) return Results.NotFound();
        var previous = RemoteSupportV3ManagedDesktopEnrollment.ReadForClient(agent.ManagedDesktopEnrollmentJson, tenantId, agentId);
        if (previous?.Id != request.ExpectedEnrollmentId) return EnrollmentChanged();

        var enrollment = new RemoteSupportV3ManagedDesktopEnrollment(Guid.NewGuid(), target.SessionId,
            target.LogonFingerprint, request.AllowControl, request.ExpiresAtUtc)
        {
            TenantId = tenantId,
            AgentId = agentId,
            AccountFingerprint = target.ManagedDesktopAccountFingerprint,
            ApprovedBy = login.Operator.Subject,
            ApprovedAtUtc = now,
            CustomerApprovalReference = request.CustomerApprovalReference,
            AllowAllDisplays = request.AllowAllDisplays
        };
        var json = JsonSerializer.Serialize(enrollment);
        if (json.Length > RemoteSupportV3ManagedDesktopEnrollment.MaximumJsonLength)
            return Results.BadRequest(new { code = "invalid_managed_desktop_enrollment" });
        agent.ManagedDesktopEnrollmentJson = json;
        tenant.Version++;
        tenant.UpdatedAtUtc = now;
        try
        {
            var action = previous is null ? "enrolled" : previous.AccountFingerprint == enrollment.AccountFingerprint
                ? "renewed" : "replaced";
            await RecordAsync(events, correlation, client, login.Operator, enrollment.Id, previous?.Id,
                action, enrollment, ct);
        }
        catch (DbUpdateConcurrencyException) { return EnrollmentChanged(); }

        if (previous is not null) runtime.CancelManagedDesktop(client, previous.Id);
        return Results.Ok(ToView(enrollment));
    }

    private static async Task<IResult> RevokeAsync(int tenantId, Guid agentId, Guid expectedEnrollmentId, HttpContext http,
        RemoteSupportV3Admission admission, RemoteSupportV3Runtime runtime, OrchestratorDbContext db,
        IEventRecorder events, ICorrelationContext correlation, TimeProvider clock, CancellationToken ct)
    {
        var client = new ClientKey(tenantId, agentId);
        if (await ReadAdministratorAsync(http, admission, client, ct) is not { } login) return Results.Forbid();
        var tenant = await db.Tenants.SingleOrDefaultAsync(row => row.Id == tenantId && row.DeletedAtUtc == null, ct);
        var agent = await db.Agents.SingleOrDefaultAsync(row => row.Id == agentId && row.TenantId == tenantId, ct);
        if (tenant is null || agent is null) return Results.NotFound();
        var prior = RemoteSupportV3ManagedDesktopEnrollment.ReadForClient(agent.ManagedDesktopEnrollmentJson, tenantId, agentId);
        if (prior?.Id != expectedEnrollmentId) return EnrollmentChanged();
        agent.ManagedDesktopEnrollmentJson = null;
        tenant.Version++;
        tenant.UpdatedAtUtc = clock.GetUtcNow();
        try
        {
            await RecordAsync(events, correlation, client, login.Operator, expectedEnrollmentId, null, "revoked", null, ct);
        }
        catch (DbUpdateConcurrencyException) { return EnrollmentChanged(); }

        runtime.CancelManagedDesktop(client, expectedEnrollmentId);
        return Results.NoContent();
    }

    private static RemoteSupportV3DesktopEnrollmentView ToView(RemoteSupportV3ManagedDesktopEnrollment enrollment) =>
        new(enrollment.Id, enrollment.WindowsSessionId, enrollment.AllowControl, enrollment.ExpiresAtUtc)
        {
            AccountBound = enrollment.AccountFingerprint is not null,
            ApprovedBy = enrollment.ApprovedBy,
            ApprovedAtUtc = enrollment.ApprovedAtUtc,
            CustomerApprovalReference = enrollment.CustomerApprovalReference,
            AllowAllDisplays = enrollment.AllowAllDisplays
        };

    private static async Task<RemoteSupportV3Login?> ReadAdministratorAsync(HttpContext http,
        RemoteSupportV3Admission admission, ClientKey client, CancellationToken ct)
    {
        var login = await admission.ReadLoginAsync(http);
        return login is not null && admission.HasManagedStepUp(login) && await admission.IsAuthorizedAsync(login, client, ct)
            ? login : null;
    }

    private static async Task<RemoteSupportV3Inventory?> ReadInventoryAsync(ClientKey client,
        RemoteSupportV3Admission admission, RemoteSupportV3Runtime runtime, TimeProvider clock, CancellationToken ct)
    {
        var edge = runtime.FindAgent(client);
        return edge is { ManagedDesktop: true, Inventory: { } inventory } &&
            inventory.IsFresh(clock.GetTimestamp(), clock) &&
            RemoteSupportV3Admission.Matches(await admission.GetPresenceAsync(client, ct), edge.Agent)
            ? inventory : null;
    }

    private static Task RecordAsync(IEventRecorder events, ICorrelationContext correlation, ClientKey client,
        RemoteSupportV3Operator actor, Guid enrollment, Guid? previous, string action,
        RemoteSupportV3ManagedDesktopEnrollment? approval, CancellationToken ct) =>
        events.RecordAsync(new DomainEvent
        {
            EventType = $"remote-support.managed-desktop.{action}",
            Source = "Orchestration",
            CorrelationId = correlation.GetOrCreate(),
            TenantId = client.TenantId.ToString(CultureInfo.InvariantCulture),
            EntityId = client.AgentId.ToString("D"),
            Severity = "Info",
            Message = $"Managed desktop enrollment {action}.",
            Payload = new
            {
                client.AgentId, EnrollmentId = enrollment, PreviousEnrollmentId = previous, actor.Subject,
                CustomerApprovalReference = approval?.CustomerApprovalReference, ExpiresAtUtc = approval?.ExpiresAtUtc,
                AllowControl = approval?.AllowControl, AllowAllDisplays = approval?.AllowAllDisplays
            }
        }, ct);

    private static IResult EnrollmentChanged() => Results.Conflict(new { code = "managed_desktop_enrollment_changed" });
}
