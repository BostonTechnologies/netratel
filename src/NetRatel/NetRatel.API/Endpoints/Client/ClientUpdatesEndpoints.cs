using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using NetRatel.API.Gateway;
using NetRatel.API.Services;
using NetRatel.API.Services.AgentDirectory;
using NetRatel.Infrastructure.Persistence;
using NetRatel.Shared;

namespace NetRatel.API.Endpoints.Client;

public static class ClientUpdatesEndpoints
{
    public static IEndpointRouteBuilder MapClientUpdatesEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapClientReleaseDeletionEndpoints();
        var admin = app.MapGroup("/api/v1/client-updates")
            .RequireAuthorization("ArtifactPublisher")
            .WithTags("Client Updates");

        admin.MapGet("/releases", async (OrchestratorDbContext db, [FromQuery] string? runtimeId,
            [FromQuery] int? tenantId, [FromQuery] ClientEnvironment? environment, CancellationToken cancellationToken) =>
        {
            var rows = await db.ClientUpdateReleases.AsNoTracking()
                .Where(x => string.IsNullOrWhiteSpace(runtimeId) || x.RuntimeId == runtimeId)
                .OrderByDescending(x => x.PublishedAtUtc)
                .Select(x => new ClientUpdateReleaseDto(x.Id, null, null, x.RuntimeId, x.Version,
                    $"/api/v1/client-artifacts/{x.RuntimeId}/{x.Version}/raw-download", x.Sha256, x.Enabled,
                    x.PublishedAtUtc, x.PublishedBy ?? string.Empty, x.PublicId, x.Revision, x.SizeBytes, x.Channel))
                .ToListAsync(cancellationToken).ConfigureAwait(false);
            return Results.Ok(rows);
        });

        // The management view has its own bounded page contract.  Keep the legacy
        // release list above intact for existing callers that consume its array shape.
        admin.MapGet("/management/releases", async (
            OrchestratorDbContext db,
            [FromQuery] int? page,
            [FromQuery] int? pageSize,
            [FromQuery] string? search,
            [FromQuery] string? runtimeId,
            [FromQuery] string? version,
            [FromQuery] string? channel,
            [FromQuery] bool? enabled,
            CancellationToken cancellationToken) =>
        {
            if (!TryResolvePage(page, pageSize, out var resolvedPage, out var resolvedPageSize, out var error))
            {
                return Results.ValidationProblem(error!);
            }

            var query = db.ClientUpdateReleases.AsNoTracking().AsQueryable();
            if (!string.IsNullOrWhiteSpace(runtimeId)) query = query.Where(release => release.RuntimeId == runtimeId.Trim());
            if (!string.IsNullOrWhiteSpace(version))
            {
                var like = ToLikePattern(version);
                query = db.Database.IsNpgsql()
                    ? query.Where(release => EF.Functions.ILike(release.Version, like))
                    : query.Where(release => EF.Functions.Like(release.Version.ToUpper(), like.ToUpper(), "\\"));
            }
            if (!string.IsNullOrWhiteSpace(channel)) query = query.Where(release => release.Channel == channel.Trim());
            if (enabled.HasValue) query = query.Where(release => release.Enabled == enabled.Value);
            if (!string.IsNullOrWhiteSpace(search))
            {
                var like = ToLikePattern(search);
                query = db.Database.IsNpgsql()
                    ? query.Where(release =>
                        EF.Functions.ILike(release.RuntimeId, like) || EF.Functions.ILike(release.Version, like) ||
                        EF.Functions.ILike(release.Channel, like) || EF.Functions.ILike(release.Sha256, like))
                    : query.Where(release =>
                        EF.Functions.Like(release.RuntimeId.ToUpper(), like.ToUpper(), "\\") || EF.Functions.Like(release.Version.ToUpper(), like.ToUpper(), "\\") ||
                        EF.Functions.Like(release.Channel.ToUpper(), like.ToUpper(), "\\") || EF.Functions.Like(release.Sha256.ToUpper(), like.ToUpper(), "\\"));
            }

            var total = await query.CountAsync(cancellationToken).ConfigureAwait(false);
            var releases = await query
                .OrderByDescending(release => release.PublishedAtUtc)
                .ThenByDescending(release => release.PublicId)
                .Skip(resolvedPage * resolvedPageSize)
                .Take(resolvedPageSize)
                .Select(release => new ClientUpdateReleaseDto(
                    release.Id, null, null, release.RuntimeId, release.Version,
                    $"/api/v1/client-artifacts/{release.RuntimeId}/{release.Version}/raw-download", release.Sha256,
                    release.Enabled, release.PublishedAtUtc, release.PublishedBy ?? string.Empty, release.PublicId,
                    release.Revision, release.SizeBytes, release.Channel))
                .ToListAsync(cancellationToken)
                .ConfigureAwait(false);

            return Results.Ok(new ClientUpdateReleasePageDto(releases, total, resolvedPage, resolvedPageSize));
        });

        admin.MapGet("/attempts", async (OrchestratorDbContext db, [FromQuery] string? clientIdentity,
            [FromQuery] int? releaseId, [FromQuery] string? status, CancellationToken cancellationToken) =>
        {
            var query = db.ClientUpdateAttempts.AsNoTracking().AsQueryable();
            if (Guid.TryParse(clientIdentity, out var agentId)) query = query.Where(x => x.AgentId == agentId);
            if (releaseId.HasValue) query = query.Where(x => x.ReleaseId == releaseId.Value);
            if (Enum.TryParse<ClientUpdateAttemptState>(status, true, out var state)) query = query.Where(x => x.State == state);
            var rows = await (
                from attempt in query.OrderByDescending(x => x.UpdatedAtUtc).Take(500)
                join agent in db.Agents.IgnoreQueryFilters() on attempt.AgentId equals agent.Id into agents
                from agent in agents.DefaultIfEmpty()
                join tenant in db.Tenants on attempt.TenantId equals tenant.Id into tenants
                from tenant in tenants.DefaultIfEmpty()
                select new ClientUpdateAttemptDto(attempt.Id, attempt.AgentId.ToString(), attempt.ReleaseId, attempt.RuntimeId,
                    attempt.TargetVersion, attempt.State.ToString(), attempt.Message, attempt.CreatedAtUtc, attempt.UpdatedAtUtc,
                    attempt.PublicId, attempt.TenantId, attempt.AgentId, attempt.FailureCode, tenant.Name, agent.Name))
                .ToListAsync(cancellationToken).ConfigureAwait(false);
            return Results.Ok(rows);
        });

        admin.MapGet("/history", async (
            OrchestratorDbContext db,
            [FromQuery] int? page,
            [FromQuery] int? pageSize,
            [FromQuery] string? search,
            [FromQuery] string? status,
            [FromQuery] int? releaseId,
            [FromQuery] string? runtimeId,
            [FromQuery] int? tenantId,
            [FromQuery] string? version,
            [FromQuery] bool? overview,
            CancellationToken cancellationToken) =>
        {
            if (!TryResolvePage(page, pageSize, out var resolvedPage, out var resolvedPageSize, out var error))
            {
                return Results.ValidationProblem(error!);
            }
            ClientUpdateAttemptState? parsedStatus = null;
            if (!string.IsNullOrWhiteSpace(status))
            {
                if (!Enum.TryParse<ClientUpdateAttemptState>(status, true, out var parsed))
                {
                    return Results.ValidationProblem(new Dictionary<string, string[]> { ["status"] = ["Status is not a recognized update state."] });
                }
                parsedStatus = parsed;
            }

            var query = BuildHistoryQuery(db, search, parsedStatus, releaseId, runtimeId, tenantId, version, out var matching);
            var total = await query.CountAsync(cancellationToken).ConfigureAwait(false);
            var rows = await query
                .Skip(resolvedPage * resolvedPageSize)
                .Take(resolvedPageSize)
                .ToListAsync(cancellationToken)
                .ConfigureAwait(false);

            return Results.Ok(new ClientUpdateHistoryPageDto(
                rows.Select(MapHistoryItem).ToList(),
                total,
                resolvedPage,
                resolvedPageSize)
            {
                Rollout = overview == true ? await RolloutAsync(db, matching, cancellationToken) : null
            });
        });

        admin.MapGet("/management/suspended", async (
            OrchestratorDbContext db,
            [FromQuery] int? page,
            [FromQuery] int? pageSize,
            [FromQuery] string? search,
            [FromQuery] int? tenantId,
            CancellationToken cancellationToken) =>
        {
            if (!TryResolvePage(page, pageSize, out var resolvedPage, out var resolvedPageSize, out var error))
            {
                return Results.ValidationProblem(error!);
            }

            IQueryable<AgentClientUpdateStateRecord> states = db.AgentClientUpdateStates.AsNoTracking()
                .Where(state => state.SuspendedAtUtc != null);
            if (tenantId.HasValue) states = states.Where(state => state.TenantId == tenantId.Value);

            var query = from state in states
                        join agent in db.Agents.IgnoreQueryFilters().AsNoTracking() on state.AgentId equals agent.Id into agents
                        from agent in agents.DefaultIfEmpty()
                        join tenant in db.Tenants.AsNoTracking() on state.TenantId equals tenant.Id into tenants
                        from tenant in tenants.DefaultIfEmpty()
                        select new { State = state, Agent = agent, Tenant = tenant };
            if (!string.IsNullOrWhiteSpace(search))
            {
                var like = ToLikePattern(search);
                query = db.Database.IsNpgsql()
                    ? query.Where(row =>
                        (row.State.SuspensionReason != null && EF.Functions.ILike(row.State.SuspensionReason, like)) ||
                        (row.Agent != null && row.Agent.Name != null && EF.Functions.ILike(row.Agent.Name, like)) ||
                        (row.Agent != null && row.Agent.DeviceInfoJson != null && EF.Functions.ILike(row.Agent.DeviceInfoJson, like)) ||
                        (row.Tenant != null && EF.Functions.ILike(row.Tenant.Name, like)))
                    : query.Where(row =>
                        (row.State.SuspensionReason != null && EF.Functions.Like(row.State.SuspensionReason.ToUpper(), like.ToUpper(), "\\")) ||
                        (row.Agent != null && row.Agent.Name != null && EF.Functions.Like(row.Agent.Name.ToUpper(), like.ToUpper(), "\\")) ||
                        (row.Agent != null && row.Agent.DeviceInfoJson != null && EF.Functions.Like(row.Agent.DeviceInfoJson.ToUpper(), like.ToUpper(), "\\")) ||
                        (row.Tenant != null && EF.Functions.Like(row.Tenant.Name.ToUpper(), like.ToUpper(), "\\")));
            }

            var total = await query.CountAsync(cancellationToken).ConfigureAwait(false);
            var rows = await query
                .OrderByDescending(row => row.State.SuspendedAtUtc)
                .ThenByDescending(row => row.State.AgentId)
                .Skip(resolvedPage * resolvedPageSize)
                .Take(resolvedPageSize)
                .Select(row => new ClientUpdateStateRow(
                    row.State.AgentId, row.State.TenantId, row.State.SuspendedAtUtc, row.State.SuspensionReason,
                    row.State.SuppressedReleaseId, row.State.PolicyRevision, row.State.ResumedAtUtc, row.State.ResumedBy,
                    row.Tenant == null ? null : row.Tenant.Name, row.Agent == null ? null : row.Agent.Name,
                    row.Agent == null ? null : row.Agent.DeviceInfoJson, row.Agent != null && row.Agent.IsEnabled))
                .ToListAsync(cancellationToken)
                .ConfigureAwait(false);

            return Results.Ok(new AgentClientUpdateStatePageDto(
                rows.Select(MapState).ToList(), total, resolvedPage, resolvedPageSize));
        });

        admin.MapGet("/attempts/{attemptId:guid}", async (Guid attemptId, OrchestratorDbContext db,
            CancellationToken cancellationToken) =>
        {
            var attempt = await db.ClientUpdateAttempts.AsNoTracking()
                .SingleOrDefaultAsync(x => x.PublicId == attemptId, cancellationToken).ConfigureAwait(false);
            return attempt is null ? Results.NotFound() : Results.Ok(new ClientUpdateAttemptDiagnosticDto(
                attempt.PublicId, attempt.ReleaseId, attempt.TenantId, attempt.AgentId, attempt.FromVersion,
                attempt.TargetVersion, attempt.RuntimeId, attempt.State.ToString(), attempt.FailureCode,
                attempt.Message, attempt.CreatedAtUtc, attempt.UpdatedAtUtc, attempt.GatewayConnectionId,
                attempt.GatewayConnectionEpoch, attempt.ReadmittedAtUtc, attempt.ConfirmedAtUtc, attempt.ConfirmationId));
        });

        admin.MapGet("/agent-states", async (OrchestratorDbContext db, CancellationToken cancellationToken) =>
        {
            var rows = await (
                from state in db.AgentClientUpdateStates.AsNoTracking().OrderByDescending(x => x.SuspendedAtUtc).Take(500)
                join agent in db.Agents.IgnoreQueryFilters() on state.AgentId equals agent.Id into agents
                from agent in agents.DefaultIfEmpty()
                join tenant in db.Tenants on state.TenantId equals tenant.Id into tenants
                from tenant in tenants.DefaultIfEmpty()
                select new
                {
                    State = state,
                    TenantName = tenant.Name,
                    AgentName = agent == null ? null : agent.Name,
                    AgentDeviceInfoJson = agent == null ? null : agent.DeviceInfoJson,
                    AgentIsEnabled = agent != null && agent.IsEnabled
                })
                .ToListAsync(cancellationToken).ConfigureAwait(false);
            var states = rows.Select(row =>
            {
                var presentation = AgentDirectoryPresentation.Create(
                    row.State.TenantId,
                    row.State.AgentId,
                    row.AgentName,
                    row.AgentIsEnabled,
                    row.AgentDeviceInfoJson,
                    row.TenantName ?? $"Tenant {row.State.TenantId}");
                return new AgentClientUpdateStateDto(
                    row.State.AgentId,
                    row.State.TenantId,
                    row.State.SuspendedAtUtc,
                    row.State.SuspensionReason,
                    row.State.SuppressedReleaseId,
                    row.State.PolicyRevision,
                    row.State.ResumedAtUtc,
                    row.State.ResumedBy,
                    row.TenantName,
                    row.AgentName,
                    presentation.DisplayName,
                    presentation.HostName);
            });
            return Results.Ok(states);
        });

        admin.MapPost("/releases/{releaseId:guid}/enable", async (Guid releaseId,
            [FromServices] ClientReleaseManagementService management, CancellationToken ct) =>
        {
            try
            {
                await management.SetEnabledAsync(releaseId, true, string.Empty, ct);
                return Results.NoContent();
            }
            catch (KeyNotFoundException) { return Results.NotFound(); }
            catch (Exception e) when (e is InvalidOperationException or IOException)
            { return Results.Conflict(new { message = "The approved local package could not be verified. Refresh its integrity and cleanup state before enabling updates." }); }
        });

        admin.MapPost("/releases/{releaseId:guid}/disable", async (Guid releaseId, HttpContext http,
            [FromServices] ClientReleaseManagementService management, CancellationToken ct) =>
        {
            try
            {
                await management.SetEnabledAsync(releaseId, false, http.User.Identity?.Name, ct);
                return Results.NoContent();
            }
            catch (KeyNotFoundException) { return Results.NotFound(); }
        });

        // A release is normally created as part of an artifact upload. This additive repair
        // endpoint is deliberately limited to an already immutable stored artifact so an
        // interrupted deployment can be reconciled without replacing its bytes.
        admin.MapPost("/releases/reconcile", async (ClientUpdateReleaseReconcileRequest request, HttpContext http,
            IClientArtifactsService artifacts, IClientUpdatePublisher updates, CancellationToken cancellationToken) =>
        {
            var artifact = await artifacts.GetMetadataAsync(request.RuntimeId, request.Version, cancellationToken)
                .ConfigureAwait(false);
            if (artifact is null)
            {
                return Results.NotFound(new
                {
                    message = "The requested stored client artifact was not found.",
                    request.RuntimeId,
                    request.Version
                });
            }

            var manifestJson = await ClientArtifactManifestValidator.ValidateAsync(artifacts, artifact, cancellationToken)
                .ConfigureAwait(false);
            var release = await updates.PublishArtifactAsync(artifact, manifestJson, http.User.Identity?.Name, cancellationToken)
                .ConfigureAwait(false);
            return Results.Ok(ToDto(release));
        });

        admin.MapPost("/tenants/{tenantId:int}/agents/{agentId:guid}/resume", async (int tenantId, Guid agentId,
            HttpContext http, ClientUpdateAuthorityService updates, CancellationToken cancellationToken) =>
        {
            await updates.ResumeAsync(tenantId, agentId, http.User.Identity?.Name, cancellationToken).ConfigureAwait(false);
            return Results.Accepted();
        });

        admin.MapPost("/recheck/{clientIdentity}", () => Results.Problem(title: "Legacy recheck retired",
            detail: "Akka clients discover releases from the next presence acknowledgement.",
            statusCode: StatusCodes.Status410Gone));

        var agent = app.MapGroup("/api/v2/agent-updates")
            .RequireAuthorization("AgentGatewayAccess").WithTags("Agent Updates");

        agent.MapPost("/releases/{releaseId:guid}/claim", async (Guid releaseId, ClientUpdateClaimRequest request,
            HttpContext http, ClientUpdateAuthorityService updates, CancellationToken cancellationToken) =>
        {
            if (!AgentGatewayIdentityResolver.TryResolve(http.User, out var identity, out var error) || identity is null)
                return Results.Problem(error, statusCode: StatusCodes.Status403Forbidden);
            var result = await updates.ClaimAsync(identity, releaseId, request.RuntimeId, request.CurrentVersion, request.Channel,
                    request.AdmissionNonce, cancellationToken)
                .ConfigureAwait(false);
            return result is null ? Results.Conflict(new { message = "Release is not eligible for this agent." }) : Results.Ok(result);
        });

        agent.MapPost("/attempts/{attemptId:guid}/result", async (Guid attemptId, ClientUpdateResultRequest request,
            HttpContext http, ClientUpdateAuthorityService updates, CancellationToken cancellationToken) =>
        {
            if (!AgentGatewayIdentityResolver.TryResolve(http.User, out var identity, out var error) || identity is null)
                return Results.Problem(error, statusCode: StatusCodes.Status403Forbidden);
            if (!ClientUpdateAuthorityService.TryParseReportState(request.State, out var state))
                return Results.BadRequest(new ClientUpdateReportResult(ClientUpdateReportOutcome.InvalidState, "invalid_report_state"));
            var result = await updates.ReportAsync(identity, attemptId, state, request.FailureCode, request.Message,
                cancellationToken, request.AdmissionNonce).ConfigureAwait(false);
            return result.Outcome switch
            {
                ClientUpdateReportOutcome.Applied or ClientUpdateReportOutcome.Duplicate => Results.Accepted(value: result),
                ClientUpdateReportOutcome.InvalidState => Results.BadRequest(result),
                ClientUpdateReportOutcome.NotFound => Results.NotFound(result),
                ClientUpdateReportOutcome.Conflict => Results.Conflict(result),
                _ => throw new InvalidOperationException("Unexpected client update report outcome.")
            };
        });

        return app;
    }

    private static ClientUpdateReleaseDto ToDto(ClientUpdateReleaseRecord release) => new(
        release.Id,
        null,
        null,
        release.RuntimeId,
        release.Version,
        $"/api/v1/client-artifacts/{release.RuntimeId}/{release.Version}/raw-download",
        release.Sha256,
        release.Enabled,
        release.PublishedAtUtc,
        release.PublishedBy ?? string.Empty,
        release.PublicId,
        release.Revision,
        release.SizeBytes,
        release.Channel);

    // Summarize across the filtered history, independently of the visible page. Each
    // Client contributes one result, even when a failed installation was retried.
    private static async Task<ClientRolloutDto[]> RolloutAsync(OrchestratorDbContext db,
        IQueryable<ClientUpdateAttemptRecord> matching, CancellationToken ct)
    {
        var cutoff = DateTimeOffset.UtcNow.AddHours(-24);
        var latest = matching.Where(a => a.UpdatedAtUtc >= cutoff && a.RetiredAtUtc == null)
            .GroupBy(a => new { a.TenantId, a.AgentId })
            .Select(group => group.Max(a => a.Id));
        var counts = db.ClientUpdateAttempts.AsNoTracking().Where(a => latest.Contains(a.Id))
            .GroupBy(a => a.TenantId)
            .Select(group => new
            {
                TenantId = group.Key,
                Total = group.Count(),
                Accepted = group.Count(a => a.State == ClientUpdateAttemptState.Accepted && a.ReconciliationState == null),
                Updating = group.Count(a => a.State == ClientUpdateAttemptState.Claimed ||
                    a.State == ClientUpdateAttemptState.Downloading || a.State == ClientUpdateAttemptState.Staged ||
                    a.State == ClientUpdateAttemptState.Activating || a.State == ClientUpdateAttemptState.GatewayReadmitted),
                LastChange = group.Max(a => a.UpdatedAtUtc)
            });
        return await (from row in counts
                      join tenant in db.Tenants.AsNoTracking() on row.TenantId equals tenant.Id into tenants
                      from tenant in tenants.DefaultIfEmpty()
                      orderby row.Updating descending, row.LastChange descending, row.TenantId
                      select new ClientRolloutDto(row.TenantId, tenant.Name, row.Accepted, row.Updating,
                          row.Total - row.Accepted - row.Updating, row.LastChange)).ToArrayAsync(ct);
    }

    private static IQueryable<ClientUpdateHistoryRow> BuildHistoryQuery(
        OrchestratorDbContext db,
        string? search,
        ClientUpdateAttemptState? status,
        int? releaseId,
        string? runtimeId,
        int? tenantId,
        string? version,
        out IQueryable<ClientUpdateAttemptRecord> matching)
    {
        IQueryable<ClientUpdateAttemptRecord> attempts = db.ClientUpdateAttempts.AsNoTracking();
        if (status.HasValue)
        {
            attempts = attempts.Where(attempt => attempt.State == status.Value);
        }
        if (releaseId.HasValue)
        {
            attempts = attempts.Where(attempt => attempt.ReleaseId == releaseId.Value);
        }
        if (!string.IsNullOrWhiteSpace(runtimeId))
        {
            attempts = attempts.Where(attempt => attempt.RuntimeId == runtimeId.Trim());
        }
        if (tenantId.HasValue)
        {
            attempts = attempts.Where(attempt => attempt.TenantId == tenantId.Value);
        }
        if (!string.IsNullOrWhiteSpace(version))
        {
            var like = ToLikePattern(version);
            attempts = db.Database.IsNpgsql()
                ? attempts.Where(attempt => EF.Functions.ILike(attempt.TargetVersion, like))
                : attempts.Where(attempt => EF.Functions.Like(attempt.TargetVersion.ToUpper(), like.ToUpper(), "\\"));
        }

        var query = from attempt in attempts
                    join agent in db.Agents.IgnoreQueryFilters().AsNoTracking() on attempt.AgentId equals agent.Id into agents
                    from agent in agents.DefaultIfEmpty()
                    join tenant in db.Tenants.AsNoTracking() on attempt.TenantId equals tenant.Id into tenants
                    from tenant in tenants.DefaultIfEmpty()
                    join owner in db.ClientConnectionOwners.AsNoTracking()
                        on new { attempt.TenantId, attempt.AgentId } equals new { owner.TenantId, owner.AgentId } into owners
                    from owner in owners.DefaultIfEmpty()
                    join state in db.AgentClientUpdateStates.AsNoTracking()
                        on new { attempt.TenantId, attempt.AgentId } equals new { state.TenantId, state.AgentId } into states
                    from state in states.DefaultIfEmpty()
                    select new { Attempt = attempt, Agent = agent, Tenant = tenant, Owner = owner, UpdateState = state };

        if (!string.IsNullOrWhiteSpace(search))
        {
            var like = ToLikePattern(search);
            query = db.Database.IsNpgsql()
                ? query.Where(row =>
                    EF.Functions.ILike(row.Attempt.RuntimeId, like) || EF.Functions.ILike(row.Attempt.TargetVersion, like) ||
                    (row.Attempt.FailureCode != null && EF.Functions.ILike(row.Attempt.FailureCode, like)) ||
                    (row.Attempt.Message != null && EF.Functions.ILike(row.Attempt.Message, like)) ||
                    (row.Agent != null && row.Agent.Name != null && EF.Functions.ILike(row.Agent.Name, like)) ||
                    (row.Agent != null && row.Agent.DeviceInfoJson != null && EF.Functions.ILike(row.Agent.DeviceInfoJson, like)) ||
                    (row.Tenant != null && EF.Functions.ILike(row.Tenant.Name, like)))
                : query.Where(row =>
                    EF.Functions.Like(row.Attempt.RuntimeId.ToUpper(), like.ToUpper(), "\\") || EF.Functions.Like(row.Attempt.TargetVersion.ToUpper(), like.ToUpper(), "\\") ||
                    (row.Attempt.FailureCode != null && EF.Functions.Like(row.Attempt.FailureCode.ToUpper(), like.ToUpper(), "\\")) ||
                    (row.Attempt.Message != null && EF.Functions.Like(row.Attempt.Message.ToUpper(), like.ToUpper(), "\\")) ||
                    (row.Agent != null && row.Agent.Name != null && EF.Functions.Like(row.Agent.Name.ToUpper(), like.ToUpper(), "\\")) ||
                    (row.Agent != null && row.Agent.DeviceInfoJson != null && EF.Functions.Like(row.Agent.DeviceInfoJson.ToUpper(), like.ToUpper(), "\\")) ||
                    (row.Tenant != null && EF.Functions.Like(row.Tenant.Name.ToUpper(), like.ToUpper(), "\\")));
        }

        matching = string.IsNullOrWhiteSpace(search) ? attempts : query.Select(row => row.Attempt);
        return query
            .OrderByDescending(row => row.Attempt.UpdatedAtUtc)
            .ThenByDescending(row => row.Attempt.PublicId)
            .Select(row => new ClientUpdateHistoryRow(
            row.Attempt.PublicId,
            row.Attempt.ReleaseId,
            row.Attempt.RuntimeId,
            row.Attempt.TargetVersion,
            row.Attempt.State.ToString(),
            row.Attempt.FailureCode,
            row.Attempt.Message,
            row.Attempt.CreatedAtUtc,
            row.Attempt.UpdatedAtUtc,
            row.Attempt.TenantId,
            row.Attempt.AgentId,
            row.Tenant == null ? null : row.Tenant.Name,
            row.Agent == null ? null : row.Agent.Name,
            row.Agent == null ? null : row.Agent.DeviceInfoJson,
            row.Agent != null && row.Agent.IsEnabled,
            row.Attempt.PurgedReleasePublicId != null,
            row.Attempt.FromVersion,
            row.Attempt.ConfirmedAtUtc,
            row.Attempt.ConfirmationId,
            row.Attempt.ReconciliationState,
            row.Attempt.ReportedState == null ? null : row.Attempt.ReportedState.ToString(),
            row.Attempt.ReportedFailureCode,
            row.Attempt.ReportedMessage,
            row.Attempt.ReportedAtUtc,
            row.Attempt.RetiredAtUtc, row.Attempt.RetiredBy, row.Attempt.RetirementReason,
            row.Owner == null || row.Owner.AcceptanceGuardAtUtc == null ? null : row.Owner.MetadataJson,
            row.Owner == null || row.Owner.AcceptanceGuardAtUtc == null ? null : row.Owner.LastReceivedAtUtc,
            row.Owner != null && row.Owner.Active,
            row.Owner == null ? null : row.Owner.PresenceExpiresAtUtc,
            row.Owner == null ? null : row.Owner.AuthenticationExpiresAtUtc,
            row.Owner == null ? null : row.Owner.AcceptanceGuardAtUtc,
            row.UpdateState == null ? null : row.UpdateState.SuspendedAtUtc,
            row.UpdateState == null ? null : row.UpdateState.SuspensionReason,
            row.UpdateState == null ? 0 : row.UpdateState.PolicyRevision,
            row.UpdateState == null ? null : row.UpdateState.ResumedAtUtc,
            row.UpdateState == null ? null : row.UpdateState.ResumedBy));
    }

    private static ClientUpdateHistoryItemDto MapHistoryItem(ClientUpdateHistoryRow row)
    {
        var presentation = AgentDirectoryPresentation.Create(
            row.TenantId,
            row.AgentId,
            row.AgentName,
            row.AgentIsEnabled,
            row.AgentDeviceInfoJson,
            row.TenantName ?? $"Tenant {row.TenantId}");
        var observedVersion = ClientVersionEvidence.ParseVersion(row.OwnerMetadataJson);
        var now = DateTimeOffset.UtcNow;
        return new ClientUpdateHistoryItemDto(
            row.AttemptId,
            row.ReleaseId,
            row.RuntimeId,
            row.TargetVersion,
            row.Status,
            row.FailureCode,
            row.Message,
            row.CreatedAtUtc,
            row.UpdatedAtUtc,
            row.TenantId,
            row.TenantName,
            row.AgentId,
            presentation.DisplayName,
            presentation.HostName,
            row.LocalPackagePurged,
            row.FromVersion, observedVersion, row.ObservedAtUtc,
            row.OwnerActive && row.AcceptanceGuardAtUtc.HasValue && row.PresenceExpiresAtUtc > now && row.AuthenticationExpiresAtUtc > now,
            row.ConfirmedAtUtc, row.ConfirmationId,
            row.ReconciliationState, row.ReportedState, row.ReportedFailureCode, row.ReportedMessage, row.ReportedAtUtc,
            row.SuspendedAtUtc, row.SuspensionReason, row.PolicyRevision, row.ResumedAtUtc, row.ResumedBy,
            row.RetiredAtUtc, row.RetiredBy, row.RetirementReason);
    }

    private static AgentClientUpdateStateDto MapState(ClientUpdateStateRow row)
    {
        var presentation = AgentDirectoryPresentation.Create(
            row.TenantId,
            row.AgentId,
            row.AgentName,
            row.AgentIsEnabled,
            row.AgentDeviceInfoJson,
            row.TenantName ?? $"Tenant {row.TenantId}");
        return new AgentClientUpdateStateDto(
            row.AgentId, row.TenantId, row.SuspendedAtUtc, row.SuspensionReason, row.SuppressedReleaseId,
            row.PolicyRevision, row.ResumedAtUtc, row.ResumedBy, row.TenantName, row.AgentName,
            presentation.DisplayName, presentation.HostName);
    }

    private static bool TryResolvePage(
        int? page,
        int? pageSize,
        out int resolvedPage,
        out int resolvedPageSize,
        out Dictionary<string, string[]>? error)
    {
        resolvedPage = page ?? 0;
        resolvedPageSize = pageSize ?? 10;
        error = null;
        if (resolvedPage < 0)
        {
            error = new Dictionary<string, string[]> { ["page"] = ["Page must be zero or greater."] };
            return false;
        }
        if (!ClientUpdateHistoryPageSizes.Contains(resolvedPageSize))
        {
            error = new Dictionary<string, string[]> { ["pageSize"] = ["PageSize must be one of 10, 20, 50, or 100."] };
            return false;
        }
        if (resolvedPage > int.MaxValue / resolvedPageSize)
        {
            error = new Dictionary<string, string[]> { ["page"] = ["Page is too large."] };
            return false;
        }
        return true;
    }

    private static string ToLikePattern(string value) =>
        $"%{value.Trim().Replace("%", "\\%", StringComparison.Ordinal).Replace("_", "\\_", StringComparison.Ordinal)}%";

    private static readonly int[] ClientUpdateHistoryPageSizes = [10, 20, 50, 100];

    private sealed record ClientUpdateHistoryRow(
        Guid AttemptId,
        int ReleaseId,
        string RuntimeId,
        string TargetVersion,
        string Status,
        string? FailureCode,
        string? Message,
        DateTimeOffset CreatedAtUtc,
        DateTimeOffset UpdatedAtUtc,
        int TenantId,
        Guid AgentId,
        string? TenantName,
        string? AgentName,
        string? AgentDeviceInfoJson,
        bool AgentIsEnabled,
        bool LocalPackagePurged,
        string FromVersion,
        DateTimeOffset? ConfirmedAtUtc,
        Guid? ConfirmationId,
        string? ReconciliationState,
        string? ReportedState,
        string? ReportedFailureCode,
        string? ReportedMessage,
        DateTimeOffset? ReportedAtUtc,
        DateTimeOffset? RetiredAtUtc, string? RetiredBy, string? RetirementReason,
        string? OwnerMetadataJson,
        DateTimeOffset? ObservedAtUtc,
        bool OwnerActive,
        DateTimeOffset? PresenceExpiresAtUtc,
        DateTimeOffset? AuthenticationExpiresAtUtc,
        DateTimeOffset? AcceptanceGuardAtUtc,
        DateTimeOffset? SuspendedAtUtc,
        string? SuspensionReason,
        long PolicyRevision,
        DateTimeOffset? ResumedAtUtc,
        string? ResumedBy);

    private sealed record ClientUpdateStateRow(
        Guid AgentId,
        int TenantId,
        DateTimeOffset? SuspendedAtUtc,
        string? SuspensionReason,
        Guid? SuppressedReleaseId,
        long PolicyRevision,
        DateTimeOffset? ResumedAtUtc,
        string? ResumedBy,
        string? TenantName,
        string? AgentName,
        string? AgentDeviceInfoJson,
        bool AgentIsEnabled);
}

public sealed record ClientUpdateClaimRequest(string RuntimeId, string CurrentVersion, string Channel, string AdmissionNonce);
public sealed record ClientUpdateResultRequest(string State, string? FailureCode, string? Message, string? AdmissionNonce = null);
public sealed record ClientUpdateReleaseReconcileRequest(string RuntimeId, string Version);
public sealed record ClientUpdateReleaseDto(int Id, int? TenantId, ClientEnvironment? Environment, string RuntimeId,
    string Version, string ArtifactUrl, string Sha256, bool Enabled, DateTimeOffset PublishedAt, string PublishedBy,
    Guid ReleaseId, long Revision, long SizeBytes, string Channel);
public sealed record ClientUpdateAttemptDto(int Id, string ClientIdentity, int ReleaseId, string RuntimeId,
    string Version, string Status, string? Message, DateTimeOffset StartedAt, DateTimeOffset UpdatedAt,
    Guid AttemptId, int TenantId, Guid AgentId, string? FailureCode, string? TenantName, string? AgentName);
public sealed record ClientUpdateHistoryItemDto(Guid AttemptId, int ReleaseId, string RuntimeId, string TargetVersion,
    string Status, string? FailureCode, string? Message, DateTimeOffset CreatedAtUtc, DateTimeOffset UpdatedAtUtc,
    int TenantId, string? TenantName, Guid AgentId, string ClientDisplayName, string? ClientHostName, bool LocalPackagePurged = false,
    string? FromVersion = null, string? ObservedRunningVersion = null, DateTimeOffset? ObservedAtUtc = null, bool PresenceActive = false,
    DateTimeOffset? ConfirmedAtUtc = null, Guid? ConfirmationId = null,
    string? ReconciliationState = null, string? ReportedState = null, string? ReportedFailureCode = null,
    string? ReportedMessage = null, DateTimeOffset? ReportedAtUtc = null,
    DateTimeOffset? SuspendedAtUtc = null, string? SuspensionReason = null, long PolicyRevision = 0,
    DateTimeOffset? ResumedAtUtc = null, string? ResumedBy = null,
    DateTimeOffset? RetiredAtUtc = null, string? RetiredBy = null, string? RetirementReason = null);
public sealed record ClientRolloutDto(int TenantId, string? TenantName, int Accepted, int Updating, int Attention, DateTimeOffset LastChange);
public sealed record ClientUpdateHistoryPageDto(IReadOnlyList<ClientUpdateHistoryItemDto> Items, int Total, int Page, int PageSize)
{
    public ClientRolloutDto[]? Rollout { get; init; }
}
public sealed record ClientUpdateReleasePageDto(IReadOnlyList<ClientUpdateReleaseDto> Items, int Total, int Page, int PageSize);
public sealed record ClientUpdateAttemptDiagnosticDto(Guid AttemptId, int ReleaseId, int TenantId, Guid AgentId,
    string FromVersion, string TargetVersion, string RuntimeId, string State, string? FailureCode, string? Message,
    DateTimeOffset CreatedAtUtc, DateTimeOffset UpdatedAtUtc, Guid? GatewayConnectionId,
    long? GatewayConnectionEpoch, DateTimeOffset? ReadmittedAtUtc, DateTimeOffset? ConfirmedAtUtc,
    Guid? ConfirmationId);
public sealed record AgentClientUpdateStateDto(Guid AgentId, int TenantId, DateTimeOffset? SuspendedAtUtc,
    string? SuspensionReason, Guid? SuppressedReleaseId, long PolicyRevision, DateTimeOffset? ResumedAtUtc,
    string? ResumedBy, string? TenantName, string? AgentName, string? ClientDisplayName = null,
    string? ClientHostName = null);
public sealed record AgentClientUpdateStatePageDto(IReadOnlyList<AgentClientUpdateStateDto> Items, int Total, int Page, int PageSize);
