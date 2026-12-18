using System.Security.Cryptography;
using System.Text;
using Microsoft.EntityFrameworkCore;
using NetRatel.API.Services.Jobs;
using NetRatel.Application.Jobs;
using NetRatel.Application.Operations;
using NetRatel.Infrastructure.Persistence;
using NetRatel.Shared.Contracts.Jobs;

namespace NetRatel.API.Endpoints.Client;

public static partial class McpOperatorJobEndpoints
{
    // Canonical history is readable more broadly than a reviewed start may be cancelled.
    // The protected start and its committed admission key, never a synthetic legacy owner,
    // identify the caller, immutable plan and exact aggregate on both preview and replay.
    private static async Task<IResult> CanonicalCancelAsync(ulong id, McpOperatorJobRunActionRequest request,
        McpOperatorJobContext context, HttpContext http, IMcpOperatorRouteAdmission admission,
        IMcpOperatorConfirmationService confirmations, IAkkaJobAuthorityService? authority, CancellationToken ct)
    {
        IResult Invalid() => Failure("job_run_action_invalid", context);
        if (id is 0 or > long.MaxValue || !MatchesRunActionDelegation(http, "cancel", id, request) ||
            http.RequestServices?.GetService<McpAggregateExecutionAuthority>() is not { } access) return Invalid();
        var db = http.RequestServices.GetRequiredService<OrchestratorDbContext>();
        var parent = await CanonicalRuns(db, context).SingleOrDefaultAsync(row => row.Id == (long)id &&
            row.IsAggregate && row.ScheduledForUtc == null, ct);
        if (parent is null) return Invalid();
        var runs = http.RequestServices.GetRequiredService<IJobRunService>();
        var snapshot = await runs.GetMcpExecutionSnapshotAsync(id, ct);
        var route = context.Request;
        if (snapshot is not { IsCanonical: true, ReviewIdempotencyId: { } receipt, TargetPlan: { } plan,
                ReviewedAuthority: { } original } ||
            snapshot.Subject != route.Principal.Subject || snapshot.ClientId != route.Principal.ClientId ||
            snapshot.McpResource != route.McpResource || snapshot.McpInstance != route.McpInstance ||
            original.Route.TenantId != context.TenantId || original.Route.AgentId != context.AgentId ||
            plan.TenantId != context.TenantId || plan.JobId != (ulong)parent.JobId ||
            plan.ComputeDigest() != parent.TargetPlanDigest || snapshot.ComputeDefinitionDigest() != parent.DefinitionDigest)
            return Invalid();
        var key = McpAggregateAdmissionKey.For(context.TenantId, snapshot.Subject, receipt);
        var control = await db.JobAggregateControls.AsNoTracking().SingleOrDefaultAsync(row =>
            row.ParentRunId == parent.Id && row.SourceKind == "mcp" && row.AdmissionKey == key, ct);
        if (control is null) return Invalid();
        var members = await db.JobRunNodes.AsNoTracking().Where(row => row.ParentRunId == parent.Id &&
            row.TenantId == context.TenantId).Select(row => row.AgentId).ToArrayAsync(ct);
        if (members.Length == 0 || !members.Order().SequenceEqual(plan.Nodes.Select(node => node.AgentId).Order()))
            return Invalid();

        Guid? pending = null;
        try
        {
            await access.RequireCanonicalCancelAsync(route, original, http, ct);
            await RequireParentTargetsAsync(id, context, admission, db, ct);
            var action = RunActionHash("cancel", id, request.Reason);
            var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
                $"{action}:{receipt:N}:{parent.DefinitionDigest}:{parent.TargetPlanDigest}")));
            var active = !IsTerminal(((JobRunState)parent.Status).ToString()) && control.CancellationRequestedAtUtc is null;
            if (authority is null)
            {
                if (!active) return Invalid();
                var preview = await confirmations.CreatePlanAsync(new(context.Decision, hash), ct);
                return Results.Ok(new McpOperatorJobRunPreview(preview.PlanToken, preview.IdempotencyKey,
                    preview.ExpiresAtUtc, preview.ConfirmationClass, Decimal(parent.JobId),
                    context.Decision.Request.TargetSetDigest!, members.Length, context.CorrelationId)
                    { TargetPlanDigest = parent.TargetPlanDigest });
            }

            var confirmation = await confirmations.ConfirmAsync(new(request.PlanToken!, request.IdempotencyKey!,
                hash, context.Decision) { ReplayOnly = !active }, ct);
            if (confirmation.FailureCode is { } failure) return Failure(failure, context);
            if (confirmation.IsReplay)
            {
                if (confirmation.Outcome == McpOperatorIdempotencyOutcome.Pending) return Failure("idempotency_pending", context);
                if (confirmation.Outcome != McpOperatorIdempotencyOutcome.Succeeded ||
                    ReadRunActionReference(confirmation.ResultReference) is not { State: { } state } saved || saved.RunId != id)
                    return Failure("idempotency_replay_unavailable", context);
                return Results.Ok(new McpOperatorJobRunResult(Decimal(id), state, true, context.CorrelationId));
            }
            if (!active || !confirmation.IsNewDispatch || confirmation.IdempotencyId is not { } mutation) return Invalid();
            pending = mutation;
            await admission.RecordAcceptedAsync(route, ct);
            if (!await authority.CancelAsync(id, BoundedReason(request.Reason), ct))
            {
                await confirmations.CompleteAsync(mutation, McpOperatorIdempotencyOutcome.Failed, "job_cancel_rejected", CancellationToken.None);
                return Failure("job_cancel_rejected", context);
            }
            var observed = await runs.GetAsync(id, ct);
            if (observed is null) return Failure("idempotency_pending", context);
            var status = observed.Status.ToString();
            await confirmations.CompleteAsync(mutation, McpOperatorIdempotencyOutcome.Succeeded,
                $"job-run-action:{Decimal(id)}:{status}", ct);
            return Results.Ok(new McpOperatorJobRunResult(Decimal(id), status, false, context.CorrelationId));
        }
        catch (McpOperatorAdmissionRejectedException error)
        {
            if (pending is { } mutation)
                await confirmations.CompleteAsync(mutation, McpOperatorIdempotencyOutcome.Failed, error.FailureCode, CancellationToken.None);
            return Failure(error.FailureCode, context);
        }
    }
}
