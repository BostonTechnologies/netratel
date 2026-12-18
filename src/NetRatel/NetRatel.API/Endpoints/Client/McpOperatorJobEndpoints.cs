using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Mvc;
using NetRatel.API.Gateway;
using NetRatel.API.Middleware;
using NetRatel.API.Services.Jobs;
using NetRatel.Application.Jobs;
using NetRatel.Application.Operations;
using NetRatel.Application.Presence;
using NetRatel.Shared.Contracts.Jobs;
using NetRatel.Shared.Operations;

namespace NetRatel.API.Endpoints.Client;

/// <summary>
/// Production V2 operator adapter for explicitly-owned job definitions and
/// runs. It does not invoke the legacy ExternalService job routes: library-script
/// steps, revision checks, policy re-evaluation, preview/confirm, and run
/// ownership are all enforced here before the established job authority runs.
/// </summary>
public static partial class McpOperatorJobEndpoints
{
    private const string JobsTool = "netratel_jobs";
    private const string RunsTool = "netratel_job_runs";
    private static readonly HashSet<string> JobMutations = new(StringComparer.Ordinal)
    {
        "create", "update", "delete", "param_add", "param_update", "param_delete", "step_add", "step_update", "step_reorder", "step_delete"
    };

    public static IEndpointRouteBuilder MapMcpOperatorJobEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/v2/mcp/operator/agents/{tenantId:int}/{agentId:guid}/jobs")
            .WithTags("MCP Operator Jobs")
            .RequireAuthorization("M2MOnly");

        group.MapGet("", ListAsync);
        group.MapGet("/{jobId:long}", GetAsync);
        group.MapGet("/{jobId:long}/details", DetailsAsync);
        group.MapGet("/{jobId:long}/params", ParamsAsync);
        group.MapGet("/{jobId:long}/steps", StepsAsync);
        group.MapPost("/validate", ValidateAsync);
        group.MapPost("/preview/{action}", PreviewMutationAsync);
        group.MapPost("/confirm/{action}", ConfirmMutationAsync);

        group.MapGet("/runs", ListRunsAsync);
        group.MapGet("/runs/query", ListRunsAsync);
        group.MapGet("/runs/{runId:long}", GetRunAsync);
        group.MapGet("/runs/{runId:long}/steps", RunStepsAsync);
        group.MapGet("/runs/{runId:long}/logs", RunLogsAsync);
        group.MapGet("/runs/{runId:long}/nodes", RunNodesAsync);
        group.MapGet("/runs/{runId:long}/nodes/{nodeAgentId:guid}/steps", NodeStepsAsync);
        group.MapGet("/runs/{runId:long}/nodes/{nodeAgentId:guid}/steps/{stepRunId:long}/logs", NodeLogsAsync);
        group.MapPost("/{jobId:long}/runs/preview", PreviewStartAsync);
        group.MapPost("/{jobId:long}/runs/confirm", ConfirmStartAsync);
        group.MapPost("/runs/{runId:long}/cancel/preview", PreviewCancelAsync);
        group.MapPost("/runs/{runId:long}/cancel/confirm", ConfirmCancelAsync);
        group.MapPost("/runs/{runId:long}/delete/preview", PreviewDeleteRunAsync);
        group.MapPost("/runs/{runId:long}/delete/confirm", ConfirmDeleteRunAsync);
        return app;
    }

    private static async Task<IResult> ListAsync(int tenantId, Guid agentId, HttpContext http, IHostEnvironment environment,
        [FromServices] IClientPresenceRouter presence, IMcpOperatorRouteAdmission admission,
        McpOperatorLocalAgentOptions localAgents, IAgentCommandAuthorityDispatcher dispatcher, IMcpOperatorJobStore jobs, CancellationToken cancellationToken)
    {
        var result = await TryContextAsync(JobsTool, "list", tenantId, agentId, http, environment, presence, admission, localAgents, dispatcher, false, cancellationToken).ConfigureAwait(false);
        if (result.Failure is { } failure) return failure;
        var context = result.Context!;
        try
        {
            await admission.RecordAcceptedAsync(context.Request, cancellationToken).ConfigureAwait(false);
            return Results.Ok((await jobs.ListOwnedAsync(tenantId, agentId, context.Request.Principal, context.Request.McpResource!, context.Request.McpInstance!, cancellationToken).ConfigureAwait(false)).Select(ToSummary));
        }
        catch (McpOperatorAdmissionRejectedException rejection) { return Failure(rejection.FailureCode, context); }
    }

    private static async Task<IResult> GetAsync(int tenantId, Guid agentId, long jobId, HttpContext http, IHostEnvironment environment,
        [FromServices] IClientPresenceRouter presence, IMcpOperatorRouteAdmission admission,
        McpOperatorLocalAgentOptions localAgents, IAgentCommandAuthorityDispatcher dispatcher, IMcpOperatorJobStore jobs, CancellationToken cancellationToken)
    {
        var result = await TryContextAsync(JobsTool, "get", tenantId, agentId, http, environment, presence, admission, localAgents, dispatcher, false, cancellationToken).ConfigureAwait(false);
        if (result.Failure is { } failure) return failure;
        var context = result.Context!;
        try
        {
            await admission.RecordAcceptedAsync(context.Request, cancellationToken).ConfigureAwait(false);
            var job = await GetOwnedJobAsync(jobId, jobs, context, cancellationToken).ConfigureAwait(false);
            if (job is null) return Failure("job_not_found", context);
            SetEtag(http, job.Version);
            return Results.Ok(ToSummary(job));
        }
        catch (McpOperatorAdmissionRejectedException rejection) { return Failure(rejection.FailureCode, context); }
    }

    private static async Task<IResult> DetailsAsync(int tenantId, Guid agentId, long jobId, HttpContext http, IHostEnvironment environment,
        [FromServices] IClientPresenceRouter presence, IMcpOperatorRouteAdmission admission,
        McpOperatorLocalAgentOptions localAgents, IAgentCommandAuthorityDispatcher dispatcher, IMcpOperatorJobStore jobs, CancellationToken cancellationToken)
    {
        var result = await TryContextAsync(JobsTool, "details", tenantId, agentId, http, environment, presence, admission, localAgents, dispatcher, false, cancellationToken).ConfigureAwait(false);
        if (result.Failure is { } failure) return failure;
        var context = result.Context!;
        try
        {
            await admission.RecordAcceptedAsync(context.Request, cancellationToken).ConfigureAwait(false);
            var job = await GetOwnedJobAsync(jobId, jobs, context, cancellationToken).ConfigureAwait(false);
            if (job is null) return Failure("job_not_found", context);
            SetEtag(http, job.Version);
            var parameters = await jobs.ListParametersAsync(jobId, tenantId, agentId, context.Request.Principal, context.Request.McpResource!, context.Request.McpInstance!, cancellationToken).ConfigureAwait(false);
            var steps = await jobs.ListStepsAsync(jobId, tenantId, agentId, context.Request.Principal, context.Request.McpResource!, context.Request.McpInstance!, cancellationToken).ConfigureAwait(false);
            return Results.Ok(new McpOperatorJobDetails(ToSummary(job), parameters.Select(ToParameterView).ToArray(), steps.Select(ToStepView).ToArray()));
        }
        catch (McpOperatorAdmissionRejectedException rejection) { return Failure(rejection.FailureCode, context); }
    }

    private static async Task<IResult> ParamsAsync(int tenantId, Guid agentId, long jobId, HttpContext http, IHostEnvironment environment,
        [FromServices] IClientPresenceRouter presence, IMcpOperatorRouteAdmission admission,
        McpOperatorLocalAgentOptions localAgents, IAgentCommandAuthorityDispatcher dispatcher, IMcpOperatorJobStore jobs, CancellationToken cancellationToken)
    {
        var result = await TryContextAsync(JobsTool, "params", tenantId, agentId, http, environment, presence, admission, localAgents, dispatcher, false, cancellationToken).ConfigureAwait(false);
        if (result.Failure is { } failure) return failure;
        var context = result.Context!;
        try
        {
            await admission.RecordAcceptedAsync(context.Request, cancellationToken).ConfigureAwait(false);
            if (await GetOwnedJobAsync(jobId, jobs, context, cancellationToken).ConfigureAwait(false) is not { } job) return Failure("job_not_found", context);
            SetEtag(http, job.Version);
            return Results.Ok((await jobs.ListParametersAsync(jobId, tenantId, agentId, context.Request.Principal, context.Request.McpResource!, context.Request.McpInstance!, cancellationToken).ConfigureAwait(false)).Select(ToParameterView));
        }
        catch (McpOperatorAdmissionRejectedException rejection) { return Failure(rejection.FailureCode, context); }
    }

    private static async Task<IResult> StepsAsync(int tenantId, Guid agentId, long jobId, HttpContext http, IHostEnvironment environment,
        [FromServices] IClientPresenceRouter presence, IMcpOperatorRouteAdmission admission,
        McpOperatorLocalAgentOptions localAgents, IAgentCommandAuthorityDispatcher dispatcher, IMcpOperatorJobStore jobs, CancellationToken cancellationToken)
    {
        var result = await TryContextAsync(JobsTool, "steps", tenantId, agentId, http, environment, presence, admission, localAgents, dispatcher, false, cancellationToken).ConfigureAwait(false);
        if (result.Failure is { } failure) return failure;
        var context = result.Context!;
        try
        {
            await admission.RecordAcceptedAsync(context.Request, cancellationToken).ConfigureAwait(false);
            if (await GetOwnedJobAsync(jobId, jobs, context, cancellationToken).ConfigureAwait(false) is not { } job) return Failure("job_not_found", context);
            SetEtag(http, job.Version);
            return Results.Ok((await jobs.ListStepsAsync(jobId, tenantId, agentId, context.Request.Principal, context.Request.McpResource!, context.Request.McpInstance!, cancellationToken).ConfigureAwait(false)).Select(ToStepView));
        }
        catch (McpOperatorAdmissionRejectedException rejection) { return Failure(rejection.FailureCode, context); }
    }

    private static async Task<IResult> ValidateAsync(int tenantId, Guid agentId, McpOperatorJobDraft draft, HttpContext http, IHostEnvironment environment,
        [FromServices] IClientPresenceRouter presence, IMcpOperatorRouteAdmission admission,
        McpOperatorLocalAgentOptions localAgents, IAgentCommandAuthorityDispatcher dispatcher, IMcpOperatorJobStore jobs, CancellationToken cancellationToken)
    {
        var result = await TryContextAsync(JobsTool, "create", tenantId, agentId, http, environment, presence, admission, localAgents, dispatcher, false, cancellationToken, delegatedOperation: "create").ConfigureAwait(false);
        if (result.Failure is { } failure) return failure;
        var context = result.Context!;
        if (http.TryGetMcpOperatorDelegation(out var delegation) && delegation?.ReplayBinding is not null) return Failure("delegated_identity_invalid", context);
        try
        {
            await jobs.ValidateDraftAsync(context.Decision, draft, cancellationToken).ConfigureAwait(false);
            await admission.RecordAcceptedAsync(context.Request, cancellationToken).ConfigureAwait(false);
            return Results.Ok(new McpOperatorJobValidation(draft.Name.Trim(), (draft.FolderPath ?? "/").Trim(), context.Decision.MatchingPolicyIds.Single(), Decimal(context.Decision.SelectedPolicyVersion!.Value), context.Decision.Request.TargetSetDigest!, context.CorrelationId));
        }
        catch (JobTargetValidationException error) { return Failure(error.Code, context); }
        catch (ArgumentException error) { return Failure("job_invalid", context, (error as McpDefinitionValidationException)?.Issue); }
        catch (McpOperatorAdmissionRejectedException rejection) { return Failure(rejection.FailureCode, context); }
    }

    private static async Task<IResult> PreviewMutationAsync(int tenantId, Guid agentId, string action, McpOperatorJobMutationRequest request, HttpContext http, IHostEnvironment environment,
        [FromServices] IClientPresenceRouter presence, IMcpOperatorRouteAdmission admission, IMcpOperatorConfirmationService confirmations,
        McpOperatorLocalAgentOptions localAgents, IAgentCommandAuthorityDispatcher dispatcher, IMcpOperatorJobStore jobs, CancellationToken cancellationToken)
    {
        if (!JobMutations.Contains(action)) return Results.NotFound();
        var result = await TryContextAsync(JobsTool, action, tenantId, agentId, http, environment, presence, admission, localAgents, dispatcher, false, cancellationToken).ConfigureAwait(false);
        if (result.Failure is { } failure) return failure;
        var context = result.Context!;
        if (http.TryGetMcpOperatorDelegation(out var delegation) && delegation?.ReplayBinding is not null) return Failure("delegated_identity_invalid", context);
        var validation = await ValidateMutationAsync(action, request, jobs, context, cancellationToken).ConfigureAwait(false);
        if (validation.FailureCode is { } code) return Failure(code, context, validation.Issue);
        try
        {
            var plan = await confirmations.CreatePlanAsync(new McpOperatorConfirmationPlanRequest(context.Decision, MutationHash(action, request)), cancellationToken).ConfigureAwait(false);
            return Results.Ok(new McpOperatorJobPreview(plan.PlanToken, plan.IdempotencyKey, plan.ExpiresAtUtc, plan.ConfirmationClass, action, Decimal(request.JobId), Decimal(request.ExpectedVersion), context.Decision.Request.TargetSetDigest!, context.CorrelationId));
        }
        catch (ArgumentException) { return Failure("confirmation_plan_invalid", context); }
    }

    private static async Task<IResult> ConfirmMutationAsync(int tenantId, Guid agentId, string action, McpOperatorJobMutationRequest request, HttpContext http, IHostEnvironment environment,
        [FromServices] IClientPresenceRouter presence, IMcpOperatorRouteAdmission admission, IMcpOperatorConfirmationService confirmations,
        McpOperatorLocalAgentOptions localAgents, IAgentCommandAuthorityDispatcher dispatcher, IMcpOperatorJobStore jobs, CancellationToken cancellationToken)
    {
        if (!JobMutations.Contains(action)) return Results.NotFound();
        var result = await TryContextAsync(JobsTool, action, tenantId, agentId, http, environment, presence, admission, localAgents, dispatcher, false, cancellationToken).ConfigureAwait(false);
        if (result.Failure is { } failure) return failure;
        var context = result.Context!;
        if (!HasPlan(request.PlanToken, request.IdempotencyKey)) return Failure("confirmation_plan_invalid", context);
        if (!MatchesMutationDelegation(http, action, request)) return Failure("delegated_identity_invalid", context);
        var confirmationRequest = new McpOperatorConfirmationRequest(request.PlanToken!, request.IdempotencyKey!, MutationHash(action, request), context.Decision);
        // Successful mutations advance the version or hide the definition. Only
        // an authenticated existing admission may bypass those mutable checks;
        // fresh stale/invalid attempts must not consume their confirmation plan.
        var replayRequest = confirmationRequest with { ReplayOnly = true };
        var replay = await confirmations.ConfirmAsync(replayRequest, cancellationToken).ConfigureAwait(false);
        if (replay.FailureCode is { } replayCode) return Failure(replayCode, context);
        if (replay.IsReplay) return await ReplayMutationAsync(action, request, replay, jobs, context, cancellationToken).ConfigureAwait(false);
        var validation = await ValidateMutationAsync(action, request, jobs, context, cancellationToken).ConfigureAwait(false);
        if (validation.FailureCode is { } code)
        {
            // A concurrent confirmation can finish between the replay lookup
            // and validation. Reconcile it without admitting a new dispatch.
            replay = await confirmations.ConfirmAsync(replayRequest, cancellationToken).ConfigureAwait(false);
            if (replay.FailureCode is { } concurrentCode) return Failure(concurrentCode, context);
            return replay.IsReplay
                ? await ReplayMutationAsync(action, request, replay, jobs, context, cancellationToken).ConfigureAwait(false)
                : Failure(code, context, validation.Issue);
        }
        var confirmation = await confirmations.ConfirmAsync(confirmationRequest, cancellationToken).ConfigureAwait(false);
        if (confirmation.FailureCode is { } confirmationCode) return Failure(confirmationCode, context);
        if (confirmation.IsReplay) return await ReplayMutationAsync(action, request, confirmation, jobs, context, cancellationToken).ConfigureAwait(false);
        if (!confirmation.IsNewDispatch || confirmation.IdempotencyId is not { } idempotencyId) return Failure("confirmation_plan_invalid", context);

        try
        {
            var audit = await admission.RecordAcceptedAsync(context.Request, cancellationToken).ConfigureAwait(false);
            var mutation = await ApplyMutationAsync(action, request, jobs, context.Decision, audit, cancellationToken).ConfigureAwait(false);
            if (mutation is null) { await confirmations.CompleteAsync(idempotencyId, McpOperatorIdempotencyOutcome.Failed, "job_not_found", CancellationToken.None).ConfigureAwait(false); return Failure("job_not_found", context); }
            var resultReference = string.Create(CultureInfo.InvariantCulture, $"job-mutation:{mutation.Value.Job.JobId}:{mutation.Value.Job.Version}:{mutation.Value.ItemId}");
            await confirmations.CompleteAsync(idempotencyId, McpOperatorIdempotencyOutcome.Succeeded, resultReference, cancellationToken).ConfigureAwait(false);
            return Results.Ok(new McpOperatorJobMutationResult(Decimal(mutation.Value.Job.JobId), Decimal(mutation.Value.Job.Version), Decimal(mutation.Value.ItemId), action == "delete", false, context.CorrelationId));
        }
        catch (McpOperatorJobConcurrencyException)
        {
            await confirmations.CompleteAsync(idempotencyId, McpOperatorIdempotencyOutcome.Failed, "job_etag_mismatch", CancellationToken.None).ConfigureAwait(false);
            return Failure("job_etag_mismatch", context);
        }
        catch (ArgumentException error)
        {
            await confirmations.CompleteAsync(idempotencyId, McpOperatorIdempotencyOutcome.Failed, "job_invalid", CancellationToken.None).ConfigureAwait(false);
            return Failure("job_invalid", context, (error as McpDefinitionValidationException)?.Issue);
        }
        catch (McpOperatorAdmissionRejectedException rejection)
        {
            await confirmations.CompleteAsync(idempotencyId, McpOperatorIdempotencyOutcome.Failed, rejection.FailureCode, CancellationToken.None).ConfigureAwait(false);
            return Failure(rejection.FailureCode, context);
        }
        catch (JobTargetValidationException error)
        {
            await confirmations.CompleteAsync(idempotencyId, McpOperatorIdempotencyOutcome.Failed, error.Code, CancellationToken.None).ConfigureAwait(false);
            return Failure(error.Code, context);
        }
        catch (InvalidOperationException)
        {
            await confirmations.CompleteAsync(idempotencyId, McpOperatorIdempotencyOutcome.Failed, "job_active_run_conflict", CancellationToken.None).ConfigureAwait(false);
            return Failure("job_active_run_conflict", context);
        }
    }

    internal static async Task<IResult> ListRunsAsync(int tenantId, Guid agentId, long? jobId, HttpContext http, IHostEnvironment environment,
        [FromServices] IClientPresenceRouter presence, IMcpOperatorRouteAdmission admission,
        McpOperatorLocalAgentOptions localAgents, IAgentCommandAuthorityDispatcher dispatcher, IMcpOperatorJobStore jobs, CancellationToken cancellationToken)
    {
        var operation = http.Request.Path.Value?.EndsWith("/query", StringComparison.Ordinal) == true ? "query" : "list";
        var result = await TryContextAsync(RunsTool, operation, tenantId, agentId, http, environment, presence, admission, localAgents, dispatcher, false, cancellationToken).ConfigureAwait(false);
        if (result.Failure is { } failure) return failure;
        var context = result.Context!;
        try
        {
            await admission.RecordAcceptedAsync(context.Request, cancellationToken).ConfigureAwait(false);
            var owned = await jobs.ListRunsOwnedAsync(jobId, tenantId, agentId, context.Request.Principal,
                context.Request.McpResource!, context.Request.McpInstance!, cancellationToken).ConfigureAwait(false);
            var visible = new List<McpOperatorJobRunSummary>();
            foreach (var run in owned)
            {
                if (run.IsAggregate)
                {
                    try { await RequireParentTargetsAsync(run.RunId, context, admission,
                        http.RequestServices.GetRequiredService<NetRatel.Infrastructure.Persistence.OrchestratorDbContext>(), cancellationToken).ConfigureAwait(false); }
                    catch (McpOperatorAdmissionRejectedException) { continue; }
                }
                visible.Add(ToRunSummary(run));
            }
            if (jobId is > 0) await ListCanonicalRunsAsync(jobId.Value, context, http, admission, visible, cancellationToken).ConfigureAwait(false);
            return Results.Ok(visible);
        }
        catch (McpOperatorAdmissionRejectedException rejection) { return Failure(rejection.FailureCode, context); }
    }

    private static async Task<IResult> GetRunAsync(int tenantId, Guid agentId, ulong runId, HttpContext http, IHostEnvironment environment,
        [FromServices] IClientPresenceRouter presence, IMcpOperatorRouteAdmission admission,
        McpOperatorLocalAgentOptions localAgents, IAgentCommandAuthorityDispatcher dispatcher, IMcpOperatorJobStore jobs, CancellationToken cancellationToken)
    {
        var result = await TryContextAsync(RunsTool, "get", tenantId, agentId, http, environment, presence, admission, localAgents, dispatcher, false, cancellationToken).ConfigureAwait(false);
        if (result.Failure is { } failure) return failure;
        var context = result.Context!;
        try
        {
            await admission.RecordAcceptedAsync(context.Request, cancellationToken).ConfigureAwait(false);
            var run = await GetReadableRunAsync(runId, jobs, context, http, cancellationToken).ConfigureAwait(false);
            if (run?.IsAggregate == true) await RequireParentTargetsAsync(runId, context, admission,
                http.RequestServices.GetRequiredService<NetRatel.Infrastructure.Persistence.OrchestratorDbContext>(), cancellationToken).ConfigureAwait(false);
            if (run is null) return Failure("job_run_not_found", context);
            var summary = run;
            if (run.IsAggregate && !run.IsCanonical)
            {
                var canonical = await http.RequestServices.GetRequiredService<IJobRunService>().GetAsync(runId, cancellationToken).ConfigureAwait(false);
                if (canonical is not null) summary = summary with { ExecutionPolicy = canonical.ExecutionPolicy,
                    EffectiveConcurrency = canonical.EffectiveConcurrency, NodeCounts = canonical.NodeCounts };
            }
            return Results.Ok(summary);
        }
        catch (McpOperatorAdmissionRejectedException rejection) { return Failure(rejection.FailureCode, context); }
    }

    private static async Task<IResult> RunStepsAsync(int tenantId, Guid agentId, ulong runId, HttpContext http, IHostEnvironment environment,
        [FromServices] IClientPresenceRouter presence, IMcpOperatorRouteAdmission admission,
        McpOperatorLocalAgentOptions localAgents, IAgentCommandAuthorityDispatcher dispatcher, IMcpOperatorJobStore jobs, IJobRunService runs, CancellationToken cancellationToken)
    {
        var result = await TryContextAsync(RunsTool, "steps", tenantId, agentId, http, environment, presence, admission, localAgents, dispatcher, false, cancellationToken).ConfigureAwait(false);
        if (result.Failure is { } failure) return failure;
        var context = result.Context!;
        try
        {
            await admission.RecordAcceptedAsync(context.Request, cancellationToken).ConfigureAwait(false);
            var owned = await GetReadableRunAsync(runId, jobs, context, http, cancellationToken).ConfigureAwait(false);
            if (owned is null) return Failure("job_run_not_found", context);
            if (owned.IsAggregate) return Failure("node_identity_required", context);
            var details = await runs.GetDetailsAsync(runId, cancellationToken).ConfigureAwait(false);
            if (details is null) return Failure("job_run_not_found", context);
            return !owned.IsCanonical ? Results.Ok(details.Steps) : Results.Ok(details.Steps.Select(step =>
                JobRunEndpoints.MapStepRun(step, details.Activities.FirstOrDefault(activity => activity.RequestId == step.TaskRequestId)) with { ObservedIdentity = null }));
        }
        catch (McpOperatorAdmissionRejectedException rejection) { return Failure(rejection.FailureCode, context); }
    }

    private static async Task<IResult> RunLogsAsync(int tenantId, Guid agentId, ulong runId, HttpContext http, IHostEnvironment environment,
        [FromServices] IClientPresenceRouter presence, IMcpOperatorRouteAdmission admission,
        McpOperatorLocalAgentOptions localAgents, IAgentCommandAuthorityDispatcher dispatcher, IMcpOperatorJobStore jobs, IJobRunService runs, CancellationToken cancellationToken)
    {
        var result = await TryContextAsync(RunsTool, "logs", tenantId, agentId, http, environment, presence, admission, localAgents, dispatcher, false, cancellationToken).ConfigureAwait(false);
        if (result.Failure is { } failure) return failure;
        var context = result.Context!;
        try
        {
            await admission.RecordAcceptedAsync(context.Request, cancellationToken).ConfigureAwait(false);
            var owned = await GetReadableRunAsync(runId, jobs, context, http, cancellationToken).ConfigureAwait(false);
            if (owned is null) return Failure("job_run_not_found", context);
            if (owned.IsAggregate) return Failure("node_identity_required", context);
            var details = await runs.GetDetailsAsync(runId, cancellationToken).ConfigureAwait(false);
            if (details is null) return Failure("job_run_not_found", context);
            var logs = new List<McpOperatorJobLogLine>();
            foreach (var activity in details.Activities.Take(32))
            {
                var persisted = await runs.GetLogsByRequestIdAsync(activity.RequestId, cancellationToken).ConfigureAwait(false);
                logs.AddRange(ProjectActivityLogs(activity, persisted, 100 - logs.Count));
                if (logs.Count == 100) break;
            }
            return Results.Ok(logs);
        }
        catch (McpOperatorAdmissionRejectedException rejection) { return Failure(rejection.FailureCode, context); }
    }

    internal static async Task<IResult> PreviewStartAsync(int tenantId, Guid agentId, long jobId, McpOperatorJobRunRequest request, HttpContext http, IHostEnvironment environment,
        [FromServices] IClientPresenceRouter presence, IMcpOperatorRouteAdmission admission, IMcpOperatorConfirmationService confirmations,
        McpOperatorLocalAgentOptions localAgents, IAgentCommandAuthorityDispatcher dispatcher, IMcpOperatorJobStore jobs, CancellationToken cancellationToken)
    {
        var result = await TryContextAsync(RunsTool, "start", tenantId, agentId, http, environment, presence, admission, localAgents, dispatcher, false, cancellationToken).ConfigureAwait(false);
        if (result.Failure is { } failure) return failure;
        var context = result.Context!;
        var startValidation = await CanStartAsync(jobId, request, jobs, context, http, cancellationToken).ConfigureAwait(false);
        if (startValidation.FailureCode is { } startFailure) return Failure(startFailure, context);
        try
        {
            var plan = await confirmations.CreatePlanAsync(new McpOperatorConfirmationPlanRequest(context.Decision, RunHash(startValidation.Snapshot!, request))
            { JobRequestHash = JobRequestHash(jobId, request) }, cancellationToken).ConfigureAwait(false);
            return Results.Ok(new McpOperatorJobRunPreview(plan.PlanToken, plan.IdempotencyKey, plan.ExpiresAtUtc, plan.ConfirmationClass, Decimal(jobId), context.Decision.Request.TargetSetDigest!, startValidation.Snapshot!.TargetPlan?.ExecutionTargetCount ?? 1, context.CorrelationId)
            { TargetPlanDigest = startValidation.Snapshot.TargetPlan?.ComputeDigest(), ExecutionPolicy = startValidation.Snapshot.TargetPlan?.ExecutionPolicy is { } policy ? policy with { RunAs = null } : null,
                ResolvedTargets = startValidation.Snapshot.TargetPlan?.Nodes.Select(node => node with { ExecutionAccount = null }).ToArray(), DefinitionDigest = startValidation.Snapshot.TargetPlan?.DefinitionDigest,
                WorkerPoolCount = startValidation.Snapshot.TargetPlan?.NeedsHaWorkerSelection == true ? startValidation.Snapshot.TargetPlan.Nodes.Count : null,
                GroupName = startValidation.Snapshot.TargetPlan?.GroupName,
                GroupRevision = startValidation.Snapshot.TargetPlan?.GroupRevision?.ToString(CultureInfo.InvariantCulture) });
        }
        catch (ArgumentException) { return Failure("confirmation_plan_invalid", context); }
    }

    internal static async Task<IResult> ConfirmStartAsync(int tenantId, Guid agentId, long jobId, McpOperatorJobRunRequest request, HttpContext http, IHostEnvironment environment,
        [FromServices] IClientPresenceRouter presence, IMcpOperatorRouteAdmission admission, IMcpOperatorConfirmationService confirmations,
        McpOperatorLocalAgentOptions localAgents, IAgentCommandAuthorityDispatcher dispatcher, IMcpOperatorJobStore jobs, IAkkaJobAuthorityService authority, CancellationToken cancellationToken)
    {
        var result = await TryContextAsync(RunsTool, "start", tenantId, agentId, http, environment, presence, admission, localAgents, dispatcher, false, cancellationToken).ConfigureAwait(false);
        if (result.Failure is { } failure) return failure;
        var context = result.Context!;
        if (!HasPlan(request.PlanToken, request.IdempotencyKey)) return Failure("confirmation_plan_invalid", context);
        if (!MatchesStartDelegation(http, jobId, request)) return Failure("delegated_identity_invalid", context);
        var retained = await confirmations.TryJobReplayAsync(request.PlanToken!, request.IdempotencyKey!, JobRequestHash(jobId, request),
            context.Decision, cancellationToken).ConfigureAwait(false);
        if (retained?.FailureCode is { } retainedFailure) return Failure(retainedFailure, context);
        if (retained is { IsReplay: true })
        {
            var replayed = await ReplayAggregateStartAsync(jobId, retained, jobs, context, http, confirmations, admission, cancellationToken).ConfigureAwait(false);
            if (replayed is not null) return replayed;
        }
        var startValidation = await CanStartAsync(jobId, request, jobs, context, http, cancellationToken).ConfigureAwait(false);
        if (startValidation.FailureCode is { } startFailure) return Failure(startFailure, context);
        var confirmation = await confirmations.ConfirmAsync(new McpOperatorConfirmationRequest(request.PlanToken!, request.IdempotencyKey!, RunHash(startValidation.Snapshot!, request), context.Decision)
        { JobTargetQuotas = McpAggregateExecutionAuthority.Quotas(startValidation.Snapshot!),
            JobTargetPlanDigest = startValidation.Snapshot!.TargetPlan?.ComputeDigest(),
            JobSubmission = startValidation.Snapshot.TargetPlan is null ? null : Submission(startValidation.Snapshot, request) }, cancellationToken).ConfigureAwait(false);
        if (confirmation.FailureCode is { } code) return Failure(code, context);
        if (confirmation.IsReplay && (startValidation.Snapshot!.TargetPlan is null || confirmation.Outcome != McpOperatorIdempotencyOutcome.Pending))
            return await ReplayRunStartAsync(confirmation, jobs, context, cancellationToken).ConfigureAwait(false);
        if ((!confirmation.IsNewDispatch && !confirmation.IsReplay) || confirmation.IdempotencyId is not { } idempotencyId) return Failure("confirmation_plan_invalid", context);
        try
        {
            var audit = await admission.RecordAcceptedAsync(context.Request, cancellationToken).ConfigureAwait(false);
            if (startValidation.Snapshot!.TargetPlan is { } admittedPlan)
            {
                var verifier = http.RequestServices.GetRequiredService<IMcpAggregateExecutionAuthority>();
                foreach (var target in admittedPlan.Nodes)
                    await verifier.RequireAllowedAsync(startValidation.Snapshot, target.AgentId, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                var currentValidation = await CanStartAsync(jobId, request, jobs, context, http, cancellationToken).ConfigureAwait(false);
                if (currentValidation.FailureCode is { } currentFailure)
                    throw new McpOperatorAdmissionRejectedException(currentFailure);
                if (currentValidation.Snapshot!.ComputeDigest() != startValidation.Snapshot.ComputeDigest())
                    throw new McpOperatorAdmissionRejectedException("confirmation_plan_stale");
            }
            var inputsJson = JsonSerializer.Serialize(request.Inputs ?? new Dictionary<string, string>());
            var submitted = startValidation.Snapshot! with { ReviewIdempotencyId = idempotencyId };
            var run = await authority.StartReviewedMcpAsync(submitted,
                new RunJobRequest($"mcp-reviewed:{context.Request.Principal.Subject}", inputsJson, null)
                { RuntimeTarget = request.RuntimeTarget, ExpectedTargetPlanDigest = submitted.TargetPlan?.ComputeDigest() }, cancellationToken).ConfigureAwait(false);
            var state = submitted.TargetPlan is null
                ? (await jobs.RecordStartedRunAsync(jobId, run.Id, idempotencyId, context.Decision, audit, DateTimeOffset.UtcNow, cancellationToken).ConfigureAwait(false)).State
                : await jobs.RecordAdmittedRunAsync(idempotencyId, run.Id, cancellationToken).ConfigureAwait(false);
            await confirmations.CompleteAsync(idempotencyId, McpOperatorIdempotencyOutcome.Succeeded, run.Id.ToString(), cancellationToken).ConfigureAwait(false);
            return Results.Accepted($"/api/v2/mcp/operator/agents/{tenantId}/{agentId:D}/jobs/runs/{run.Id}", new McpOperatorJobRunResult(run.Id.ToString(), state, confirmation.IsReplay, context.CorrelationId));
        }
        catch (AgentJobGatewaySessionUnavailableException)
        {
            if (startValidation.Snapshot!.TargetPlan is not null)
            {
                var recovered = await ReplayAggregateStartAsync(jobId, new(false, true, null, idempotencyId,
                    McpOperatorIdempotencyOutcome.Pending, null), jobs, context, http, confirmations, admission, cancellationToken).ConfigureAwait(false);
                if (recovered is not null) return recovered;
                return Failure("agent_job_session_unavailable", context);
            }
            await confirmations.CompleteAsync(idempotencyId, McpOperatorIdempotencyOutcome.Failed, "agent_job_session_unavailable", CancellationToken.None).ConfigureAwait(false);
            return Failure("agent_job_session_unavailable", context);
        }
        catch (ExecutionAdmissionDeniedException)
        {
            if (startValidation.Snapshot!.TargetPlan is not null)
                await confirmations.FailReviewedJobBeforeParentAsync(idempotencyId, "job_current_authority_denied", cancellationToken).ConfigureAwait(false);
            return Failure("job_current_authority_denied", context);
        }
        catch (McpOperatorAdmissionRejectedException rejection)
        {
            if (startValidation.Snapshot!.TargetPlan is not null)
            {
                var recovered = await ReplayAggregateStartAsync(jobId, new(false, true, null, idempotencyId,
                    McpOperatorIdempotencyOutcome.Pending, null), jobs, context, http, confirmations, admission, cancellationToken).ConfigureAwait(false);
                if (recovered is not null) return recovered;
                await confirmations.FailReviewedJobBeforeParentAsync(idempotencyId, "job_current_authority_denied", cancellationToken).ConfigureAwait(false);
                return Failure(rejection.FailureCode, context);
            }
            await confirmations.CompleteAsync(idempotencyId, McpOperatorIdempotencyOutcome.Failed, rejection.FailureCode, CancellationToken.None).ConfigureAwait(false);
            return Failure(rejection.FailureCode, context);
        }
        catch (InvalidOperationException)
        {
            if (startValidation.Snapshot!.TargetPlan is not null)
            {
                var recovered = await ReplayAggregateStartAsync(jobId, new(false, true, null, idempotencyId,
                    McpOperatorIdempotencyOutcome.Pending, null), jobs, context, http, confirmations, admission, cancellationToken).ConfigureAwait(false);
                if (recovered is not null) return recovered;
                return Failure("job_start_rejected", context);
            }
            await confirmations.CompleteAsync(idempotencyId, McpOperatorIdempotencyOutcome.Failed, "job_start_rejected", CancellationToken.None).ConfigureAwait(false);
            return Failure("job_start_rejected", context);
        }
    }

    internal static Task<IResult> PreviewCancelAsync(int tenantId, Guid agentId, ulong runId, McpOperatorJobRunActionRequest request, HttpContext http, IHostEnvironment environment,
        [FromServices] IClientPresenceRouter presence, IMcpOperatorRouteAdmission admission, IMcpOperatorConfirmationService confirmations,
        McpOperatorLocalAgentOptions localAgents, IAgentCommandAuthorityDispatcher dispatcher, IMcpOperatorJobStore jobs, CancellationToken cancellationToken)
        => PreviewRunActionAsync("cancel", tenantId, agentId, runId, request, http, environment, presence, admission, confirmations, localAgents, dispatcher, jobs, true, cancellationToken);

    internal static Task<IResult> ConfirmCancelAsync(int tenantId, Guid agentId, ulong runId, McpOperatorJobRunActionRequest request, HttpContext http, IHostEnvironment environment,
        [FromServices] IClientPresenceRouter presence, IMcpOperatorRouteAdmission admission, IMcpOperatorConfirmationService confirmations,
        McpOperatorLocalAgentOptions localAgents, IAgentCommandAuthorityDispatcher dispatcher, IMcpOperatorJobStore jobs, IAkkaJobAuthorityService authority, CancellationToken cancellationToken)
        => ConfirmRunActionAsync("cancel", tenantId, agentId, runId, request, http, environment, presence, admission, confirmations, localAgents, dispatcher, jobs, authority, cancellationToken);

    private static Task<IResult> PreviewDeleteRunAsync(int tenantId, Guid agentId, ulong runId, McpOperatorJobRunActionRequest request, HttpContext http, IHostEnvironment environment,
        [FromServices] IClientPresenceRouter presence, IMcpOperatorRouteAdmission admission, IMcpOperatorConfirmationService confirmations,
        McpOperatorLocalAgentOptions localAgents, IAgentCommandAuthorityDispatcher dispatcher, IMcpOperatorJobStore jobs, CancellationToken cancellationToken)
        => PreviewRunActionAsync("delete", tenantId, agentId, runId, request, http, environment, presence, admission, confirmations, localAgents, dispatcher, jobs, false, cancellationToken);

    private static Task<IResult> ConfirmDeleteRunAsync(int tenantId, Guid agentId, ulong runId, McpOperatorJobRunActionRequest request, HttpContext http, IHostEnvironment environment,
        [FromServices] IClientPresenceRouter presence, IMcpOperatorRouteAdmission admission, IMcpOperatorConfirmationService confirmations,
        McpOperatorLocalAgentOptions localAgents, IAgentCommandAuthorityDispatcher dispatcher, IMcpOperatorJobStore jobs, IAkkaJobAuthorityService authority, CancellationToken cancellationToken)
        => ConfirmRunActionAsync("delete", tenantId, agentId, runId, request, http, environment, presence, admission, confirmations, localAgents, dispatcher, jobs, authority, cancellationToken);

    private static async Task<IResult> PreviewRunActionAsync(string action, int tenantId, Guid agentId, ulong runId, McpOperatorJobRunActionRequest request, HttpContext http, IHostEnvironment environment,
        [FromServices] IClientPresenceRouter presence, IMcpOperatorRouteAdmission admission, IMcpOperatorConfirmationService confirmations,
        McpOperatorLocalAgentOptions localAgents, IAgentCommandAuthorityDispatcher dispatcher, IMcpOperatorJobStore jobs, bool requiresGateway, CancellationToken cancellationToken)
    {
        var result = await TryContextAsync(RunsTool, action, tenantId, agentId, http, environment, presence, admission, localAgents, dispatcher, false, cancellationToken).ConfigureAwait(false);
        if (result.Failure is { } failure) return failure;
        var context = result.Context!;
        if (http.TryGetMcpOperatorDelegation(out var delegation) && delegation?.ReplayBinding is not null) return Failure("delegated_identity_invalid", context);
        var run = await GetOwnedRunAsync(runId, jobs, context, cancellationToken).ConfigureAwait(false);
        if (action == "cancel" && run is null)
            return await CanonicalCancelAsync(runId, request, context, http, admission, confirmations, null, cancellationToken);
        if (requiresGateway && run is { IsAggregate: false })
        {
            var gatewayFailure = await LegacyGatewayFailureAsync(context, http, cancellationToken).ConfigureAwait(false);
            if (gatewayFailure is not null) return Failure(gatewayFailure, context);
        }
        if (run?.IsAggregate == true)
        {
            try { await RequireParentTargetsAsync(runId, context, admission,
                http.RequestServices.GetRequiredService<NetRatel.Infrastructure.Persistence.OrchestratorDbContext>(), cancellationToken).ConfigureAwait(false); }
            catch (McpOperatorAdmissionRejectedException error) { return Failure(error.FailureCode, context); }
        }
        if (action == "delete" && run is not null)
        {
            try { JobRunHistoryRetention.RequireDeletable(run.IsAggregate, false); }
            catch (JobAggregateHistoryRetainedException error) { return Failure(error.Code, context); }
        }
        if (run is null || run.TargetSetDigest != context.Decision.Request.TargetSetDigest || (action == "cancel" && IsTerminal(run.State)) || (action == "delete" && !IsTerminal(run.State))) return Failure("job_run_action_invalid", context);
        try
        {
            var plan = await confirmations.CreatePlanAsync(new McpOperatorConfirmationPlanRequest(context.Decision, RunActionHash(action, runId, request.Reason)), cancellationToken).ConfigureAwait(false);
            return Results.Ok(new McpOperatorJobRunPreview(plan.PlanToken, plan.IdempotencyKey, plan.ExpiresAtUtc, plan.ConfirmationClass, Decimal(run.JobId), context.Decision.Request.TargetSetDigest!, run.TargetCount, context.CorrelationId)
            { TargetPlanDigest = run.TargetPlanDigest, ExecutionPolicy = run.ExecutionPolicy });
        }
        catch (ArgumentException) { return Failure("confirmation_plan_invalid", context); }
    }

    private static async Task<IResult> ConfirmRunActionAsync(string action, int tenantId, Guid agentId, ulong runId, McpOperatorJobRunActionRequest request, HttpContext http, IHostEnvironment environment,
        [FromServices] IClientPresenceRouter presence, IMcpOperatorRouteAdmission admission, IMcpOperatorConfirmationService confirmations,
        McpOperatorLocalAgentOptions localAgents, IAgentCommandAuthorityDispatcher dispatcher, IMcpOperatorJobStore jobs, IAkkaJobAuthorityService authority, CancellationToken cancellationToken)
    {
        var result = await TryContextAsync(RunsTool, action, tenantId, agentId, http, environment, presence, admission, localAgents, dispatcher, false, cancellationToken).ConfigureAwait(false);
        if (result.Failure is { } failure) return failure;
        var context = result.Context!;
        if (!HasPlan(request.PlanToken, request.IdempotencyKey)) return Failure("confirmation_plan_invalid", context);
        if (!MatchesRunActionDelegation(http, action, runId, request)) return Failure("delegated_identity_invalid", context);
        if (action == "cancel" && await jobs.GetRunOwnedForReplayAsync(runId, tenantId, agentId, context.Request.Principal,
            context.Request.McpResource!, context.Request.McpInstance!, cancellationToken).ConfigureAwait(false) is { IsAggregate: false })
        {
            var gatewayFailure = await LegacyGatewayFailureAsync(context, http, cancellationToken).ConfigureAwait(false);
            if (gatewayFailure is not null) return Failure(gatewayFailure, context);
        }
        var replayOwned = await jobs.GetRunOwnedForReplayAsync(runId, tenantId, agentId, context.Request.Principal,
            context.Request.McpResource!, context.Request.McpInstance!, cancellationToken).ConfigureAwait(false);
        if (action == "cancel" && replayOwned is null)
            return await CanonicalCancelAsync(runId, request, context, http, admission, confirmations, authority, cancellationToken);
        if (replayOwned is { IsAggregate: true })
        {
            try { await RequireParentTargetsAsync(runId, context, admission,
                http.RequestServices.GetRequiredService<NetRatel.Infrastructure.Persistence.OrchestratorDbContext>(), cancellationToken).ConfigureAwait(false); }
            catch (McpOperatorAdmissionRejectedException error) { return Failure(error.FailureCode, context); }
        }
        var confirmationRequest = new McpOperatorConfirmationRequest(request.PlanToken!, request.IdempotencyKey!, RunActionHash(action, runId, request.Reason), context.Decision);
        var replayRequest = confirmationRequest with { ReplayOnly = true };
        var replay = await confirmations.ConfirmAsync(replayRequest, cancellationToken).ConfigureAwait(false);
        if (replay.FailureCode is { } replayCode) return Failure(replayCode, context);
        if (replay.IsReplay) return await ReplayRunActionAsync(runId, replay, jobs, context, cancellationToken).ConfigureAwait(false);
        var run = await GetOwnedRunAsync(runId, jobs, context, cancellationToken).ConfigureAwait(false);
        if (run?.IsAggregate == true)
        {
            try { await RequireParentTargetsAsync(runId, context, admission,
                http.RequestServices.GetRequiredService<NetRatel.Infrastructure.Persistence.OrchestratorDbContext>(), cancellationToken).ConfigureAwait(false); }
            catch (McpOperatorAdmissionRejectedException error) { return Failure(error.FailureCode, context); }
        }
        if (action == "delete" && run is not null)
        {
            try { JobRunHistoryRetention.RequireDeletable(run.IsAggregate, false); }
            catch (JobAggregateHistoryRetainedException error) { return Failure(error.Code, context); }
        }
        if (run is null || run.TargetSetDigest != context.Decision.Request.TargetSetDigest || (action == "cancel" && IsTerminal(run.State)) || (action == "delete" && !IsTerminal(run.State)))
        {
            // Cancellation can finish, or deletion can hide the run, while the
            // same confirmation is being retried. Fresh invalid plans stay unused.
            replay = await confirmations.ConfirmAsync(replayRequest, cancellationToken).ConfigureAwait(false);
            if (replay.FailureCode is { } concurrentCode) return Failure(concurrentCode, context);
            return replay.IsReplay
                ? await ReplayRunActionAsync(runId, replay, jobs, context, cancellationToken).ConfigureAwait(false)
                : Failure("job_run_action_invalid", context);
        }
        var confirmation = await confirmations.ConfirmAsync(confirmationRequest, cancellationToken).ConfigureAwait(false);
        if (confirmation.FailureCode is { } code) return Failure(code, context);
        if (confirmation.IsReplay) return await ReplayRunActionAsync(runId, confirmation, jobs, context, cancellationToken).ConfigureAwait(false);
        if (!confirmation.IsNewDispatch || confirmation.IdempotencyId is not { } idempotencyId) return Failure("confirmation_plan_invalid", context);
        try
        {
            var audit = await admission.RecordAcceptedAsync(context.Request, cancellationToken).ConfigureAwait(false);
            McpOperatorJobRunLease? updated;
            if (action == "cancel")
            {
                if (!await authority.CancelAsync(runId, BoundedReason(request.Reason), cancellationToken).ConfigureAwait(false))
                {
                    await confirmations.CompleteAsync(idempotencyId, McpOperatorIdempotencyOutcome.Failed, "job_cancel_rejected", CancellationToken.None).ConfigureAwait(false);
                    return Failure("job_cancel_rejected", context);
                }
                updated = await jobs.RecordCancellationRequestedAsync(runId, context.Decision, audit, DateTimeOffset.UtcNow, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                updated = await jobs.DeleteRunAsync(runId, context.Decision, audit, DateTimeOffset.UtcNow, cancellationToken).ConfigureAwait(false);
            }
            if (updated is null)
            {
                await confirmations.CompleteAsync(idempotencyId, McpOperatorIdempotencyOutcome.Failed, "job_run_action_invalid", CancellationToken.None).ConfigureAwait(false);
                return Failure("job_run_action_invalid", context);
            }
            var resultReference = string.Create(CultureInfo.InvariantCulture, $"job-run-action:{runId}:{updated.State}");
            await confirmations.CompleteAsync(idempotencyId, McpOperatorIdempotencyOutcome.Succeeded, resultReference, cancellationToken).ConfigureAwait(false);
            return Results.Ok(new McpOperatorJobRunResult(runId.ToString(), updated.State, false, context.CorrelationId));
        }
        catch (McpOperatorAdmissionRejectedException rejection)
        {
            await confirmations.CompleteAsync(idempotencyId, McpOperatorIdempotencyOutcome.Failed, rejection.FailureCode, CancellationToken.None).ConfigureAwait(false);
            return Failure(rejection.FailureCode, context);
        }
        catch (JobAggregateHistoryRetainedException retained)
        {
            await confirmations.CompleteAsync(idempotencyId, McpOperatorIdempotencyOutcome.Failed, retained.Code, CancellationToken.None).ConfigureAwait(false);
            return Failure(retained.Code, context);
        }
        catch (InvalidOperationException)
        {
            await confirmations.CompleteAsync(idempotencyId, McpOperatorIdempotencyOutcome.Failed, "job_run_action_invalid", CancellationToken.None).ConfigureAwait(false);
            return Failure("job_run_action_invalid", context);
        }
    }

    private static async Task<MutationValidation> ValidateMutationAsync(string action, McpOperatorJobMutationRequest request, IMcpOperatorJobStore jobs, McpOperatorJobContext context, CancellationToken cancellationToken)
    {
        if (action == "create")
        {
            if (request.Job is null || request.JobId is not null || request.ExpectedVersion is not null) return MutationValidation.Invalid;
            try { await jobs.ValidateDraftAsync(context.Decision, request.Job, cancellationToken).ConfigureAwait(false); return MutationValidation.Valid; }
            catch (JobTargetValidationException error) { return new(error.Code); }
            catch (ArgumentException error) { return new("job_invalid", (error as McpDefinitionValidationException)?.Issue); }
        }
        if (request.JobId is not > 0 || request.ExpectedVersion is not > 0) return MutationValidation.Invalid;
        var existing = await GetOwnedJobAsync(request.JobId.Value, jobs, context, cancellationToken).ConfigureAwait(false);
        if (existing is null) return MutationValidation.NotFound;
        if (existing.Version != request.ExpectedVersion.Value) return new("job_etag_mismatch");
        if (action == "update")
        {
            if (request.Job is null) return MutationValidation.Invalid;
            try { await jobs.ValidateDraftAsync(context.Decision, request.Job, cancellationToken).ConfigureAwait(false); return MutationValidation.Valid; }
            catch (JobTargetValidationException error) { return new(error.Code); }
            catch (ArgumentException error) { return new("job_invalid", (error as McpDefinitionValidationException)?.Issue); }
        }
        if (action == "delete") return request.Parameter is null && request.Step is null ? MutationValidation.Valid : MutationValidation.Invalid;
        if (action.StartsWith("param_", StringComparison.Ordinal))
        {
            if (action is "param_add" or "param_update")
            {
                if (request.Parameter is null || (action == "param_add" && request.ParameterId is not null) || (action == "param_update" && request.ParameterId is not > 0)) return MutationValidation.Invalid;
                try { await jobs.ValidateParameterAsync(request.Parameter, cancellationToken).ConfigureAwait(false); return MutationValidation.Valid; }
                catch (JobTargetValidationException error) { return new(error.Code); }
                catch (ArgumentException error) { return new("job_invalid", (error as McpDefinitionValidationException)?.Issue); }
            }
            return action switch
            {
                "param_delete" when request.ParameterId is > 0 => MutationValidation.Valid,
                _ => MutationValidation.Invalid
            };
        }
        if (action.StartsWith("step_", StringComparison.Ordinal))
        {
            if (action is "step_add" or "step_update")
            {
                if (request.Step is null || (action == "step_add" && request.StepId is not null) || (action == "step_update" && request.StepId is not > 0)) return MutationValidation.Invalid;
                try { await jobs.ValidateStepAsync(request.Step, context.Decision, cancellationToken).ConfigureAwait(false); return MutationValidation.Valid; }
                catch (JobTargetValidationException error) { return new(error.Code); }
                catch (ArgumentException error) { return new("job_invalid", (error as McpDefinitionValidationException)?.Issue); }
            }
            return action switch
            {
                "step_reorder" when request.StepId is > 0 && request.Ordinal is > 0 => MutationValidation.Valid,
                "step_delete" when request.StepId is > 0 => MutationValidation.Valid,
                _ => MutationValidation.Invalid
            };
        }
        return MutationValidation.Invalid;
    }

    private static async Task<(McpOperatorJobLease Job, long? ItemId)?> ApplyMutationAsync(string action, McpOperatorJobMutationRequest request, IMcpOperatorJobStore jobs, McpOperatorDecision decision, McpOperatorAcceptedAudit audit, CancellationToken cancellationToken)
    {
        var now = DateTimeOffset.UtcNow;
        return action switch
        {
            "create" => (await jobs.CreateAsync(new McpOperatorJobCreateRequest(decision, audit, request.Job!, now), cancellationToken).ConfigureAwait(false), null),
            "update" => ToMutation(await jobs.ReplaceAsync(new McpOperatorJobReplaceRequest(request.JobId!.Value, request.ExpectedVersion!.Value, decision, audit, request.Job!, now), cancellationToken).ConfigureAwait(false)),
            "delete" => ToMutation(await jobs.DeleteAsync(request.JobId!.Value, request.ExpectedVersion!.Value, decision, audit, now, cancellationToken).ConfigureAwait(false)),
            "param_add" => await jobs.AddParameterAsync(new McpOperatorJobParameterMutationRequest(request.JobId!.Value, null, request.ExpectedVersion!.Value, decision, audit, request.Parameter!, now), cancellationToken).ConfigureAwait(false),
            "param_update" => ToMutation(await jobs.ReplaceParameterAsync(new McpOperatorJobParameterMutationRequest(request.JobId!.Value, request.ParameterId, request.ExpectedVersion!.Value, decision, audit, request.Parameter!, now), cancellationToken).ConfigureAwait(false)),
            "param_delete" => ToMutation(await jobs.DeleteParameterAsync(request.JobId!.Value, request.ParameterId!.Value, request.ExpectedVersion!.Value, decision, audit, now, cancellationToken).ConfigureAwait(false)),
            "step_add" => await jobs.AddStepAsync(new McpOperatorJobStepMutationRequest(request.JobId!.Value, null, request.ExpectedVersion!.Value, decision, audit, request.Step!, now), cancellationToken).ConfigureAwait(false),
            "step_update" => ToMutation(await jobs.ReplaceStepAsync(new McpOperatorJobStepMutationRequest(request.JobId!.Value, request.StepId, request.ExpectedVersion!.Value, decision, audit, request.Step!, now), cancellationToken).ConfigureAwait(false)),
            "step_reorder" => ToMutation(await jobs.ReorderStepAsync(request.JobId!.Value, request.StepId!.Value, request.Ordinal!.Value, request.ExpectedVersion!.Value, decision, audit, now, cancellationToken).ConfigureAwait(false)),
            "step_delete" => ToMutation(await jobs.DeleteStepAsync(request.JobId!.Value, request.StepId!.Value, request.ExpectedVersion!.Value, decision, audit, now, cancellationToken).ConfigureAwait(false)),
            _ => null
        };
    }

    private static (McpOperatorJobLease Job, long? ItemId)? ToMutation(McpOperatorJobLease? job) => job is null ? null : (job, null);

    private static async Task<IResult> ReplayMutationAsync(string action, McpOperatorJobMutationRequest request, McpOperatorConfirmationAdmission confirmation, IMcpOperatorJobStore jobs, McpOperatorJobContext context, CancellationToken cancellationToken)
    {
        if (confirmation.Outcome == McpOperatorIdempotencyOutcome.Pending) return Failure("idempotency_pending", context);
        if (confirmation.Outcome == McpOperatorIdempotencyOutcome.Failed && confirmation.ResultReference == "job_current_authority_denied")
            return Failure("job_current_authority_denied", context);
        if (confirmation.Outcome != McpOperatorIdempotencyOutcome.Succeeded || ReadMutationReference(confirmation.ResultReference) is not { } recorded ||
            (action != "create" && request.JobId != recorded.JobId)) return Failure("idempotency_replay_unavailable", context);
        var job = await jobs.GetOwnedForReplayAsync(recorded.JobId, context.TenantId, context.AgentId,
            context.Request.Principal, context.Request.McpResource!, context.Request.McpInstance!, cancellationToken).ConfigureAwait(false);
        if (job is null || job.TargetSetDigest != context.Decision.Request.TargetSetDigest) return Failure("idempotency_replay_unavailable", context);
        // Older receipts retained only the job id. They still require current
        // ownership, and can report only the current owner/tombstone version;
        // their original version and created item id cannot be reconstructed.
        return Results.Ok(new McpOperatorJobMutationResult(Decimal(recorded.JobId), Decimal(recorded.Version ?? job.Version),
            Decimal(recorded.ItemId), action == "delete", true, context.CorrelationId));
    }

    private static MutationReference? ReadMutationReference(string? reference)
    {
        if (PositiveDecimal(reference, out var legacyJobId)) return new(legacyJobId, null, null);
        if (reference?.Split(':') is not ["job-mutation", var jobIdText, var versionText, var itemIdText] ||
            !PositiveDecimal(jobIdText, out var jobId) || !PositiveDecimal(versionText, out var version)) return null;
        if (itemIdText.Length == 0) return new(jobId, version, null);
        return PositiveDecimal(itemIdText, out var itemId) ? new(jobId, version, itemId) : null;
    }

    private static bool PositiveDecimal(string? value, out long parsed) =>
        long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out parsed) && parsed > 0;

    private static async Task<JobRunStartValidation> CanStartAsync(long jobId, McpOperatorJobRunRequest request, IMcpOperatorJobStore jobs, McpOperatorJobContext context, HttpContext http, CancellationToken cancellationToken)
    {
        // The signed start action requires current job.manage and script.edit
        // application grants at exchange and route ingress. Keep its Execute
        // assertion intact: validate only the server-owned job and its pinned
        // scripts, without impersonating the public scripts/get operation.
        McpOperatorJobExecutionSnapshot? snapshot;
        try
        {
            snapshot = await jobs.GetExecutionSnapshotAsync(jobId, context.Decision, cancellationToken).ConfigureAwait(false)
                ?? await CaptureCanonicalExecutionAsync(jobId, context.Decision, http.RequestServices, cancellationToken).ConfigureAwait(false);
        }
        catch (McpDefinitionValidationException error) { return new(error.Issue.Code); }
        catch (McpOperatorAdmissionRejectedException error) { return new(error.FailureCode); }
        if (snapshot is null) return JobRunStartValidation.Invalid;
        if (!InputsAreValid(snapshot.InputSchema, request.Inputs) || snapshot.IsCanonical &&
            snapshot.Definition.Params.Any(parameter => JobParameterValue.Validate(parameter.Type,
                request.Inputs?.GetValueOrDefault(parameter.Name) ?? JobParameterValue.DefaultForRun(parameter.Type, parameter.DefaultValue, parameter.Required),
                parameter.Required, parameter.OptionsJson) is not null)) return JobRunStartValidation.Invalid;
        if (!snapshot.IsCanonical && snapshot.Definition.Job.Target is null && snapshot.Definition.Job.ExecutionPolicy is null)
        {
            if (request.RuntimeTarget is not null) return new("job_fixed_target_override", null);
            var gatewayFailure = await LegacyGatewayFailureAsync(context, http, cancellationToken).ConfigureAwait(false);
            return gatewayFailure is null ? new(null, snapshot) : new(gatewayFailure, null);
        }
        try
        {
            var reviewed = await http.RequestServices.GetRequiredService<McpAggregateExecutionAuthority>()
                .ReviewAsync(snapshot, context.Request, request.Inputs, request.RuntimeTarget, http, cancellationToken).ConfigureAwait(false);
            return new(null, reviewed);
        }
        catch (JobTargetValidationException error) { return new(error.Code, null); }
        catch (McpOperatorAdmissionRejectedException error) { return new(error.FailureCode, null); }
    }

    private static async Task<IResult> ReplayRunStartAsync(McpOperatorConfirmationAdmission confirmation, IMcpOperatorJobStore jobs, McpOperatorJobContext context, CancellationToken cancellationToken)
    {
        if (confirmation.Outcome == McpOperatorIdempotencyOutcome.Pending) return Failure("idempotency_pending", context);
        if (confirmation.Outcome == McpOperatorIdempotencyOutcome.Failed && confirmation.ResultReference == "job_current_authority_denied")
            return Failure("job_current_authority_denied", context);
        if (confirmation.Outcome != McpOperatorIdempotencyOutcome.Succeeded || !ulong.TryParse(confirmation.ResultReference, out var runId)) return Failure("idempotency_replay_unavailable", context);
        var run = await GetOwnedRunAsync(runId, jobs, context, cancellationToken).ConfigureAwait(false);
        return run is null ? Failure("idempotency_replay_unavailable", context) : Results.Ok(new McpOperatorJobRunResult(runId.ToString(), run.State, true, context.CorrelationId));
    }

    private static async Task<IResult> ReplayRunActionAsync(ulong runId, McpOperatorConfirmationAdmission confirmation,
        IMcpOperatorJobStore jobs, McpOperatorJobContext context, CancellationToken cancellationToken)
    {
        var run = await jobs.GetRunOwnedForReplayAsync(runId, context.TenantId, context.AgentId, context.Request.Principal,
            context.Request.McpResource!, context.Request.McpInstance!, cancellationToken).ConfigureAwait(false);
        if (run is null || run.TargetSetDigest != context.Decision.Request.TargetSetDigest) return Failure("idempotency_replay_unavailable", context);
        if (confirmation.Outcome == McpOperatorIdempotencyOutcome.Pending) return Failure("idempotency_pending", context);
        if (confirmation.Outcome == McpOperatorIdempotencyOutcome.Failed && confirmation.ResultReference == "job_current_authority_denied")
            return Failure("job_current_authority_denied", context);
        if (confirmation.Outcome != McpOperatorIdempotencyOutcome.Succeeded || ReadRunActionReference(confirmation.ResultReference) is not { } recorded ||
            recorded.RunId != runId) return Failure("idempotency_replay_unavailable", context);
        // Integer-only legacy receipts can report only the current owned run
        // state. New receipts retain the original confirmation response state.
        return Results.Ok(new McpOperatorJobRunResult(runId.ToString(CultureInfo.InvariantCulture), recorded.State ?? run.State, true, context.CorrelationId));
    }

    private static RunActionReference? ReadRunActionReference(string? reference)
    {
        if (PositiveDecimal(reference, out var legacyRunId)) return new((ulong)legacyRunId, null);
        if (reference?.Split(':') is not ["job-run-action", var runIdText, var stateText] ||
            !PositiveDecimal(runIdText, out var runId) || !Enum.TryParse<JobRunState>(stateText, out var state) ||
            !Enum.IsDefined(state) || state.ToString() != stateText) return null;
        return new((ulong)runId, stateText);
    }

    private static async Task<McpOperatorJobLease?> GetOwnedJobAsync(long jobId, IMcpOperatorJobStore jobs, McpOperatorJobContext context, CancellationToken cancellationToken) =>
        await jobs.GetOwnedAsync(jobId, context.TenantId, context.AgentId, context.Request.Principal, context.Request.McpResource!, context.Request.McpInstance!, cancellationToken).ConfigureAwait(false);

    private static async Task<McpOperatorJobRunLease?> GetOwnedRunAsync(ulong runId, IMcpOperatorJobStore jobs, McpOperatorJobContext context, CancellationToken cancellationToken) =>
        await jobs.GetRunOwnedAsync(runId, context.TenantId, context.AgentId, context.Request.Principal, context.Request.McpResource!, context.Request.McpInstance!, cancellationToken).ConfigureAwait(false);

    private static async Task<McpOperatorJobContextResult> TryContextAsync(string tool, string operation, int tenantId, Guid agentId, HttpContext http, IHostEnvironment environment,
        [FromServices] IClientPresenceRouter presence, IMcpOperatorRouteAdmission admission,
        McpOperatorLocalAgentOptions localAgents,
        IAgentCommandAuthorityDispatcher dispatcher, bool requiresGateway, CancellationToken cancellationToken, string? delegatedOperation = null)
    {
        var fallback = MinimalContext(tool, operation, tenantId, agentId, http.TraceIdentifier);
        var delegated = http.TryGetMcpOperatorDelegation(out var assertion) && assertion is not null;
        if (!delegated && !McpOperatorLocalAgentDelegation.TryCreate(http, environment, localAgents, tool, delegatedOperation ?? operation, tenantId, agentId, out assertion))
            return new(null, Failure(environment.IsProduction() && localAgents.Enabled ? "local_operator_identity_not_allowed" : "delegated_identity_required", fallback));
        var effective = assertion!;
        var access = McpOperationAccessCatalog.Find(tool, operation);
        if (!McpOperatorRuntimeEnvironment.TryResolve(environment, out var operatorEnvironment, out var expectedInstance) ||
            access is null || !string.Equals(effective.Instance, expectedInstance, StringComparison.Ordinal) || !string.Equals(effective.Tool, tool, StringComparison.Ordinal) ||
            !string.Equals(effective.Operation, delegatedOperation ?? operation, StringComparison.Ordinal) || effective.TenantId != tenantId || effective.AgentId != agentId ||
            string.IsNullOrWhiteSpace(effective.Resource) || string.IsNullOrWhiteSpace(effective.CorrelationId))
        {
            return new(null, Failure("delegated_identity_invalid", fallback));
        }
        var target = new ClientKey(tenantId, agentId);
        var online = !requiresGateway || (await presence.GetSnapshotAsync(target, cancellationToken).ConfigureAwait(false)).Status == ClientPresenceStatus.Online;
        var available = !requiresGateway || dispatcher.IsAvailable(target);
        var route = new McpOperatorRouteAccessRequest(operatorEnvironment,
            new McpOperatorPrincipal(effective.Identity.Subject, effective.Identity.ClientId, effective.Identity.AuthorizedParty,
                effective.Identity.Groups.ToHashSet(StringComparer.Ordinal), effective.Identity.Roles.ToHashSet(StringComparer.Ordinal), effective.Identity.Scopes.ToHashSet(StringComparer.Ordinal)),
            effective.ServicePrincipal, effective.Resource!, effective.Instance!, tool, operation, tenantId, agentId,
            new HashSet<string>([McpOperationAccessScopeNames.Canonical(access.RequiredScope)], StringComparer.Ordinal), effective.CorrelationId!, effective.RequestId, online, available);
        var evaluated = await admission.EvaluateAsync(route, cancellationToken).ConfigureAwait(false);
        var context = new McpOperatorJobContext(route, evaluated.Decision, McpOperationAccessScopeNames.Canonical(access.RequiredScope), tool, operation, tenantId, agentId, effective.CorrelationId!);
        return evaluated.Decision.IsAllowed ? new(context, null) : new(context, Failure(evaluated.Decision.FailureCode ?? "target_policy_missing", context));
    }

    private static bool InputsAreValid(IReadOnlyList<McpOperatorJobParameter> schema, IReadOnlyDictionary<string, string>? inputs)
    {
        inputs ??= new Dictionary<string, string>(StringComparer.Ordinal);
        if (inputs.Count > schema.Count || inputs.Any(pair => string.IsNullOrWhiteSpace(pair.Key) || pair.Value is null || pair.Value.Length > 1024 || pair.Value.Any(char.IsControl))) return false;
        foreach (var parameter in schema)
        {
            if (parameter.Required && !inputs.ContainsKey(parameter.Name) && parameter.DefaultValue is null) return false;
            if (!inputs.TryGetValue(parameter.Name, out var value)) continue;
            if (parameter.Type == "integer" && !long.TryParse(value, out _)) return false;
            if (parameter.Type == "boolean" && !bool.TryParse(value, out _)) return false;
            if (parameter.Type == "choice" && (parameter.Options is null || !parameter.Options.Contains(value, StringComparer.Ordinal))) return false;
            if (parameter.Type == "secret_reference" && !IsIdentifier(value, 128)) return false;
        }
        return inputs.Keys.All(key => schema.Any(parameter => parameter.Name == key));
    }

    private static string MutationHash(string action, McpOperatorJobMutationRequest request) =>
        McpOperatorJobConfirmationPayload.MutationHash(action, JsonSerializer.SerializeToElement(request));
    private static string RunHash(McpOperatorJobExecutionSnapshot snapshot, McpOperatorJobRunRequest request) =>
        snapshot.TargetPlan is null && request.RuntimeTarget is null
            ? Hash(JsonSerializer.Serialize(new { jobId = snapshot.Definition.Job.Id, executionSnapshot = snapshot.ComputeDigest(), request.Inputs }))
            : Submission(snapshot, request).ComputePayloadHash();
    private static McpReviewedJobSubmission Submission(McpOperatorJobExecutionSnapshot snapshot, McpOperatorJobRunRequest request) =>
        new(snapshot, new RunJobRequest($"mcp-reviewed:{snapshot.Subject}", JsonSerializer.Serialize(request.Inputs ?? new Dictionary<string, string>()), null)
        { RuntimeTarget = request.RuntimeTarget, ExpectedTargetPlanDigest = snapshot.TargetPlan?.ComputeDigest() });
    private static string JobRequestHash(long jobId, McpOperatorJobRunRequest request) =>
        McpOperatorJobConfirmationPayload.RunStartRequestHash(jobId, request.Inputs, request.RuntimeTarget);
    private static bool MatchesStartDelegation(HttpContext http, long jobId, McpOperatorJobRunRequest request)
    {
        if (!http.TryGetMcpOperatorDelegation(out var delegation) || delegation is not { ObjectTargetResolutionEnabled: true }) return true;
        if (delegation.ObjectReference != jobId.ToString(CultureInfo.InvariantCulture)) return false;
        return delegation.ReplayBinding is not { } binding || McpOperatorJobConfirmationPayload.TryCreateBinding(RunsTool, "start",
            JsonSerializer.SerializeToElement(new { jobId, request.Inputs, request.RuntimeTarget, request.PlanToken, request.IdempotencyKey }), out var actual) && actual == binding;
    }
    private static string RunActionHash(string action, ulong runId, string? reason) =>
        McpOperatorJobConfirmationPayload.RunActionHash(action, runId, reason);

    private static bool MatchesMutationDelegation(HttpContext http, string action, McpOperatorJobMutationRequest request)
    {
        if (!http.TryGetMcpOperatorDelegation(out var delegation) || delegation is not { ObjectTargetResolutionEnabled: true }) return true;
        if (delegation.ObjectReference != request.JobId?.ToString(CultureInfo.InvariantCulture)) return false;
        return delegation.ReplayBinding is not { } binding ||
            McpOperatorJobConfirmationPayload.TryCreateBinding(JobsTool, action, JsonSerializer.SerializeToElement(request), out var actual) && actual == binding;
    }

    private static bool MatchesRunActionDelegation(HttpContext http, string action, ulong runId, McpOperatorJobRunActionRequest request)
    {
        if (!http.TryGetMcpOperatorDelegation(out var delegation) || delegation is not { ObjectTargetResolutionEnabled: true }) return true;
        if (delegation.ObjectReference != runId.ToString(CultureInfo.InvariantCulture)) return false;
        return delegation.ReplayBinding is not { } binding || binding ==
            McpOperatorJobConfirmationPayload.RunActionBinding(action, runId, request.Reason, request.PlanToken!, request.IdempotencyKey!);
    }
    private static string Hash(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
    private static bool HasPlan(string? plan, string? key) => IsOpaque(plan) && IsOpaque(key);
    private static bool IsOpaque(string? value) => value is { Length: >= 32 and <= 128 } && value.All(character => char.IsAsciiLetterOrDigit(character) || character is '-' or '_');
    private static bool IsIdentifier(string? value, int maximum) => value is { Length: > 0 } && value.Length <= maximum && (char.IsAsciiLetter(value[0]) || value[0] == '_') && value.All(character => char.IsAsciiLetterOrDigit(character) || character == '_');
    private static bool IsTerminal(string state) => state is nameof(JobRunState.Succeeded) or nameof(JobRunState.Failed) or nameof(JobRunState.Cancelled) or nameof(JobRunState.TimedOut) or nameof(JobRunState.Unknown);

    internal static IReadOnlyList<McpOperatorJobLogLine> ProjectActivityLogs(
        JobTaskActivityInfo activity, IReadOnlyList<JobTaskLogInfo> persisted, int limit)
    {
        limit = Math.Clamp(limit, 0, 100);
        if (persisted.Count > 0)
            return persisted.Take(limit).Select(log => new McpOperatorJobLogLine(
                log.RequestId, log.Stream, TruncateAndRedact(log.Message), log.Sequence, log.TimestampUtc)).ToArray();
        if (limit == 0 || string.IsNullOrWhiteSpace(activity.ResultJson)) return [];

        // The job gateway persists terminal output with the activity; it does not emit log rows.
        // Prefer streamed rows when present so a terminal snapshot never duplicates streamed output.
        var logs = new List<McpOperatorJobLogLine>();
        try
        {
            using var document = JsonDocument.Parse(activity.ResultJson);
            if (document.RootElement.ValueKind != JsonValueKind.Object) return [];
            foreach (var stream in new[] { "stdout", "stderr" })
            {
                if (!document.RootElement.TryGetProperty(stream, out var output)) continue;
                if (output.ValueKind == JsonValueKind.String) Add(output, stream);
                else if (output.ValueKind == JsonValueKind.Array)
                    foreach (var line in output.EnumerateArray())
                    {
                        Add(line, stream);
                        if (logs.Count == limit) break;
                    }
                if (logs.Count == limit) break;
            }
        }
        catch (JsonException)
        {
            return [];
        }
        return logs;

        void Add(JsonElement value, string stream)
        {
            if (value.ValueKind != JsonValueKind.String || logs.Count == limit) return;
            logs.Add(new McpOperatorJobLogLine(activity.RequestId, stream,
                TruncateAndRedact(value.GetString()!), logs.Count + 1,
                activity.CompletedAtUtc ?? activity.CreatedAtUtc));
        }
    }
    private static string BoundedReason(string? value) => string.IsNullOrWhiteSpace(value) ? "operator_requested" : value.Trim().Length > 128 || value.Any(char.IsControl) ? "operator_requested" : value.Trim();
    private static string TruncateAndRedact(string value)
    {
        var bounded = value.Length <= 4096 ? value : value[..4096];
        return System.Text.RegularExpressions.Regex.Replace(bounded, @"(?i)(bearer\s+|password\s*[=:]\s*|secret\s*[=:]\s*|token\s*[=:]\s*)[^\s;]+", "$1[REDACTED]");
    }
    private static void SetEtag(HttpContext http, long version) => http.Response.Headers.ETag = $"\"{version}\"";
    private static McpOperatorJobSummary ToSummary(McpOperatorJobLease job) => new(Decimal(job.JobId), job.TenantId, job.AgentId, job.Name, job.FolderPath, job.Description, job.PolicyId, Decimal(job.PolicyVersion), job.TargetSetDigest, job.CreatedAtUtc, job.UpdatedAtUtc, Decimal(job.Version)) { Target = job.Target, ExecutionPolicy = job.ExecutionPolicy };
    private static McpOperatorJobParameterView ToParameterView(McpOperatorJobParameter parameter) => new(Decimal(parameter.Id), parameter.Name, parameter.Type, parameter.Required, parameter.Description, parameter.DefaultValue, parameter.Options, parameter.SecretReference);
    private static McpOperatorJobStepView ToStepView(McpOperatorJobStep step) => new(Decimal(step.Id), step.Ordinal, Decimal(step.ScriptId), Decimal(step.ScriptVersion), step.ScriptContentHash, step.Enabled);
    private static McpOperatorJobRunSummary ToRunSummary(McpOperatorJobRunLease run) => new(Decimal(run.RunId), Decimal(run.JobId), run.State, run.CurrentStepOrdinal, run.CreatedAtUtc, run.StartedAtUtc, run.CompletedAtUtc, run.FailureCode, run.IsCancellationRequested, run.CorrelationId)
        { IsAggregate = run.IsAggregate, TargetCount = run.TargetCount, TargetPlanDigest = run.TargetPlanDigest,
            ExecutionPolicy = run.ExecutionPolicy };
    private static string Decimal(long value) => value.ToString(System.Globalization.CultureInfo.InvariantCulture);
    private static string Decimal(ulong value) => value.ToString(System.Globalization.CultureInfo.InvariantCulture);
    private static string? Decimal(long? value) => value?.ToString(System.Globalization.CultureInfo.InvariantCulture);
    private static McpOperatorJobContext MinimalContext(string tool, string operation, int tenantId, Guid agentId, string correlationId) => new(null!, null!, McpOperationAccessScopeNames.Canonical(McpOperationAccessCatalog.Find(tool, operation)!.RequiredScope), tool, operation, tenantId, agentId, correlationId);

    private static string Remediation(string code) => code switch
    {
        "node_identity_required" => "List the parent nodes, then use node_steps and node_logs with that nodeAgentId and its exact native stepRunId.",
        "node_log_cursor_invalid" or "node_log_page_invalid" => "Use the exact nextCursor returned by the previous output page, limit 1–1000, and maximumBytes 1–65536.",
        "aggregate_history_retained" or "aggregate_node_history_retained" => "Parent and native node history is retained to preserve target and execution receipt identity. Inspect the parent or cancel an active parent.",
        "job_target_quota_exhausted" => "Wait for admitted plans under the policy's shared target quota to settle, or review the policy capacity. No targets from this request were admitted.",
        "job_policy_target_count_required" or "job_policy_fan_out_required" => McpDefinitionValidationIssue.FromCode(code)!.Remediation,
        "job_source_unavailable" => "Verify this job links to current Shared sources or sources owned by its tenant, then preview again.",
        "job_reviewed_steps_unsupported" => "Use a job with enabled library-script steps and parameters within the reviewed execution limits.",
        "job_provider_input_denied" => "Use a job without protected input bindings for this MCP execution, or run it through an authorized workflow that handles protected inputs.",
        "job_fixed_target_override" => "Runtime target values require a saved RuntimeInput target source. Edit the job target source and preview the complete plan again.",
        "confirmation_plan_stale" => "Preview the complete current target plan again; its source, membership, definition or reviewed policy changed before admission.",
        _ => "Review explicit job ownership, the current ETag, exact library-script revision, current job.manage and script.edit grants, active target policy, and the job gateway for execution."
    };

    private static IResult Failure(string code, McpOperatorJobContext context, McpDefinitionValidationIssue? validation = null)
    {
        var status = code switch
        {
            "delegated_identity_required" or "delegated_identity_invalid" => StatusCodes.Status401Unauthorized,
            "job_not_found" or "job_run_not_found" or "job_node_not_found" or "job_step_run_not_found" => StatusCodes.Status404NotFound,
            "job_invalid" or "job_run_invalid" or "job_run_action_invalid" or "node_identity_required" or "job_fixed_target_override" or "job_node_page_invalid" or "target_tenant_required" or "target_group_unavailable" or "target_node_unavailable" or "node_log_cursor_invalid" or "node_log_page_invalid" or "job_node_output_unavailable" or "job_target_limit_exceeded" or "job_target_quota_invalid" => StatusCodes.Status400BadRequest,
            "aggregate_history_retained" or "aggregate_node_history_retained" or "job_target_quota_exhausted" or "job_etag_mismatch" or "job_active_run_conflict" or "job_start_rejected" or "job_cancel_rejected" or "confirmation_plan_invalid" or "confirmation_plan_stale" or "confirmation_plan_expired" or "idempotency_conflict" or "idempotency_pending" or "idempotency_replay_unavailable" => StatusCodes.Status409Conflict,
            "target_offline" or "capability_unavailable" or "agent_job_session_unavailable" => StatusCodes.Status503ServiceUnavailable,
            _ => StatusCodes.Status403Forbidden
        };
        var layer = code switch
        {
            "delegated_identity_required" or "delegated_identity_invalid" => "delegation",
            "oauth_scope_missing" => "oauth_scope",
            "tenant_not_authorized" => "tenant",
            "target_not_found" or "target_disabled" or "target_offline" => "target",
            "capability_unavailable" or "agent_job_session_unavailable" => "capability",
            "job_invalid" or "job_run_invalid" or "job_run_action_invalid" or "job_etag_mismatch" or "job_active_run_conflict" or "job_start_rejected" or "job_cancel_rejected" => "constraint",
            "confirmation_plan_invalid" or "confirmation_plan_stale" or "confirmation_plan_expired" => "confirmation",
            "idempotency_conflict" or "idempotency_pending" or "idempotency_replay_unavailable" => "idempotency",
            _ => "policy"
        };
        return Results.Problem(statusCode: status, title: "MCP operator job access was not admitted.", extensions: new Dictionary<string, object?>
        {
            ["success"] = false,
            ["summary"] = "MCP operator job access was not admitted.",
            ["failure"] = new { code, layer, retryable = code is "target_offline" or "capability_unavailable" or "agent_job_session_unavailable", requiredScopes = new[] { context.RequiredScope }, requiredOperation = $"{context.Tool}/{context.Operation}", target = code == "tenant_not_authorized" ? null : new { context.TenantId, context.AgentId }, remediation = validation?.Remediation ?? Remediation(code) },
            ["validation"] = validation,
            ["correlationId"] = context.CorrelationId
        });
    }

    private sealed record McpOperatorJobContext(McpOperatorRouteAccessRequest Request, McpOperatorDecision Decision, string RequiredScope, string Tool, string Operation, int TenantId, Guid AgentId, string CorrelationId);
    private sealed record McpOperatorJobContextResult(McpOperatorJobContext? Context, IResult? Failure);
    private readonly record struct MutationReference(long JobId, long? Version, long? ItemId);
    private readonly record struct RunActionReference(ulong RunId, string? State);

    private readonly record struct MutationValidation(string? FailureCode, McpDefinitionValidationIssue? Issue = null)
    {
        public static MutationValidation Valid { get; } = new(null);
        public static MutationValidation Invalid { get; } = new("job_invalid");
        public static MutationValidation NotFound { get; } = new("job_not_found");
    }
    private readonly record struct JobRunStartValidation(string? FailureCode, McpOperatorJobExecutionSnapshot? Snapshot = null)
    {
        public static JobRunStartValidation Invalid { get; } = new("job_run_invalid");
    }
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
[JsonNumberHandling(JsonNumberHandling.AllowReadingFromString)]
public sealed record McpOperatorJobMutationRequest(McpOperatorJobDraft? Job = null, long? JobId = null, long? ExpectedVersion = null, long? ParameterId = null, McpOperatorJobParameter? Parameter = null, long? StepId = null, McpOperatorJobStep? Step = null, int? Ordinal = null, string? PlanToken = null, string? IdempotencyKey = null);
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record McpOperatorJobRunRequest(IReadOnlyDictionary<string, string>? Inputs = null, string? PlanToken = null, string? IdempotencyKey = null)
{
    public JobRuntimeTargetInput? RuntimeTarget { get; init; }
}
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record McpOperatorJobRunActionRequest(string? Reason = null, string? PlanToken = null, string? IdempotencyKey = null);
public sealed record McpOperatorJobSummary(string JobId, int TenantId, Guid AgentId, string Name, string FolderPath, string? Description, Guid PolicyId, string PolicyVersion, string TargetSetDigest, DateTimeOffset CreatedAtUtc, DateTimeOffset UpdatedAtUtc, string Version)
{
    public JobTargetDefinition? Target { get; init; }
    public JobExecutionPolicy? ExecutionPolicy { get; init; }
}
public sealed record McpOperatorJobParameterView(string? ParameterId, string Name, string Type, bool Required, string? Description, string? DefaultValue, IReadOnlyList<string>? Options, string? SecretReference);
public sealed record McpOperatorJobStepView(string? StepId, int? Ordinal, string ScriptId, string ScriptVersion, string ScriptContentHash, bool Enabled);
public sealed record McpOperatorJobDetails(McpOperatorJobSummary Job, IReadOnlyList<McpOperatorJobParameterView> Parameters, IReadOnlyList<McpOperatorJobStepView> Steps);
public sealed record McpOperatorJobValidation(string Name, string FolderPath, Guid PolicyId, string PolicyVersion, string TargetSetDigest, string CorrelationId);
public sealed record McpOperatorJobPreview(string PlanToken, string IdempotencyKey, DateTimeOffset ExpiresAtUtc, McpOperatorConfirmationClass ConfirmationClass, string Action, string? JobId, string? ExpectedVersion, string TargetSetDigest, string CorrelationId);
public sealed record McpOperatorJobMutationResult(string JobId, string Version, string? ItemId, bool Deleted, bool Replayed, string CorrelationId);
public sealed record McpOperatorJobRunPreview(string PlanToken, string IdempotencyKey, DateTimeOffset ExpiresAtUtc, McpOperatorConfirmationClass ConfirmationClass, string JobId, string TargetSetDigest, int TargetCount, string CorrelationId)
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public int? WorkerPoolCount { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? GroupName { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<JobTargetNode>? ResolvedTargets { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? DefinitionDigest { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? GroupRevision { get; init; }
    public string? TargetPlanDigest { get; init; }
    public JobExecutionPolicy? ExecutionPolicy { get; init; }
}
public sealed record McpOperatorJobRunResult(string JobRunId, string State, bool Replayed, string CorrelationId);
public sealed record McpOperatorJobRunSummary(string JobRunId, string JobId, string State, int CurrentStepOrdinal, DateTimeOffset CreatedAtUtc, DateTimeOffset? StartedAtUtc, DateTimeOffset? CompletedAtUtc, string? FailureCode, bool CancellationRequested, string CorrelationId)
{
    internal bool IsCanonical { get; init; }
    public string? StartedBy { get; init; }
    public bool IsAggregate { get; init; }
    public int TargetCount { get; init; } = 1;
    public string? TargetPlanDigest { get; init; }
    public JobExecutionPolicy? ExecutionPolicy { get; init; }
    public int? EffectiveConcurrency { get; init; }
    public JobRunNodeCountsDto? NodeCounts { get; init; }
}
public sealed record McpOperatorJobLogLine(string RequestId, string Stream, string Message, long Sequence, DateTimeOffset TimestampUtc);
