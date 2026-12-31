using System.Globalization;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using NetRatel.API.Security.Authorization;
using NetRatel.API.Services.Jobs;
using NetRatel.Application.Jobs;
using NetRatel.Application.Operations;
using NetRatel.Application.Scripts;
using NetRatel.Application.Secrets;
using NetRatel.Infrastructure.Identity.Authorization;
using NetRatel.Infrastructure.Persistence;
using NetRatel.Infrastructure.Services;
using NetRatel.Shared.Contracts.Jobs;
using NetRatel.Shared.Contracts.Scripts;
using NetRatel.Shared.Operations;

namespace NetRatel.API.Endpoints.Client;

public static partial class ManagedOperationEndpoints
{
    private static async Task<IResult> ConfirmDefinitionMutationAsync(ManagedOperationDescriptor operation, JsonElement request,
        bool confirmed, HttpContext http, ManagedOperationAdmission admission, ManagedOperationAdmissionResult admitted, CancellationToken ct)
    {
        var services = http.RequestServices;
        var confirmations = services.GetRequiredService<IMcpOperatorConfirmationService>();
        var decision = admitted.Decision!;
        var tenantId = operation.ControlPlane ? (int?)null : request.GetProperty("tenantId").GetInt32();
        var data = request.GetProperty("data").Deserialize(operation.DataType!, ManagedOperationCatalog.JsonOptions)!;
        var hash = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(data, data.GetType(), ManagedOperationCatalog.JsonOptions)));
        McpOperatorConfirmationRequest? intent = null;
        if (confirmed)
        {
            if (!request.TryGetProperty("planToken", out var planToken) || !request.TryGetProperty("idempotencyKey", out var key))
                return DefinitionFailure("confirmation_plan_invalid", decision, StatusCodes.Status409Conflict);
            intent = new McpOperatorConfirmationRequest(planToken.GetString()!, key.GetString()!, hash, decision);
            var replay = await confirmations.ConfirmAsync(intent with { ReplayOnly = true }, ct);
            if (replay.IsReplay || replay.FailureCode is not null) return DefinitionReplay(replay, decision);
        }

        PreparedDefinitionMutation prepared;
        try
        {
            prepared = await PrepareDefinitionMutationAsync(data, tenantId, services, admitted.User!, decision, ct);
            if (prepared.Failure is { } error) return error;
        }
        catch (ArgumentException)
        {
            return DefinitionFailure("definition_invalid", decision, StatusCodes.Status400BadRequest);
        }
        catch (JobTargetValidationException error)
        {
            return DefinitionFailure(error.Code, decision, error.StatusCode);
        }
        if (intent is null)
        {
            var plan = await confirmations.CreatePlanAsync(new McpOperatorConfirmationPlanRequest(decision, hash), ct);
            return Results.Ok(new { RequiresConfirm = true, plan.PlanToken, plan.IdempotencyKey, plan.ExpiresAtUtc, TenantId = tenantId,
                Operation = operation.Operation, prepared.Id, prepared.Revision, prepared.ContentHash, decision.Request.CorrelationId });
        }

        var accepted = await confirmations.ConfirmAsync(intent, ct);
        if (!accepted.IsNewDispatch || accepted.IdempotencyId is not { } idempotencyId) return DefinitionReplay(accepted, decision);
        var db = services.GetRequiredService<OrchestratorDbContext>();
        string failure;
        try
        {
            await using var transaction = db.Database.IsRelational() ? await db.Database.BeginTransactionAsync(ct) : null;
            var current = await admission.EvaluateAsync(operation, request, http, ct);
            if (current.FailureCode is not null || current.Decision is not { } refreshed ||
                refreshed.SelectedPolicyVersion != decision.SelectedPolicyVersion || !refreshed.MatchingPolicyIds.SequenceEqual(decision.MatchingPolicyIds))
                throw new McpOperatorAdmissionRejectedException("confirmation_plan_stale");
            await admission.RecordAcceptedAsync(current, ct);
            if (await prepared.Apply!(ct) is { } receipt)
            {
                await confirmations.CompleteAsync(idempotencyId, McpOperatorIdempotencyOutcome.Succeeded,
                    $"definition:{receipt.Id}:{receipt.Revision}", ct);
                if (transaction is not null) await transaction.CommitAsync(ct);
                return Results.Ok(receipt);
            }
            failure = "definition_not_found";
        }
        catch (McpOperatorAdmissionRejectedException error) { failure = error.FailureCode; }
        catch (Exception error) when (error is ScriptSourceConcurrencyException or DbUpdateConcurrencyException)
        { failure = "definition_revision_conflict"; }
        catch (ScriptSourceInUseException) { failure = "script_source_in_use"; }
        catch (JobDefinitionInUseException) { failure = "job_has_active_runs"; }
        catch (JobTargetValidationException error) { failure = error.Code; }
        catch (SecretProviderException) { failure = "parameter_secret_unavailable"; }
        catch (ScriptLibraryCollisionException) { failure = "script_library_path_conflict"; }
        catch (Exception error) when (error is ArgumentException or JsonException) { failure = "definition_invalid"; }

        await using var failureScope = services.CreateAsyncScope();
        await failureScope.ServiceProvider.GetRequiredService<IMcpOperatorConfirmationService>()
            .CompleteAsync(idempotencyId, McpOperatorIdempotencyOutcome.Failed, failure, CancellationToken.None);
        return DefinitionFailure(failure, decision, failure switch
        {
            "definition_invalid" => StatusCodes.Status400BadRequest,
            "definition_not_found" => StatusCodes.Status404NotFound,
            "permission_denied" => StatusCodes.Status403Forbidden,
            _ => StatusCodes.Status409Conflict
        });
    }

    private static async Task<PreparedDefinitionMutation> PrepareDefinitionMutationAsync(object data, int? tenantId, IServiceProvider services, ClaimsPrincipal user,
        McpOperatorDecision decision, CancellationToken ct)
    {
        if (data is CreateInertJobDefinitionRequest jobCreate && tenantId is { } jobTenant)
        {
            var jobs = services.GetRequiredService<IJobDefinitionService>();
            if (!ValidDefinitionName(jobCreate.Name) || jobCreate.Description?.Length > 512 ||
                !JobDescription.IsValidMarkdown(jobCreate.DetailedDescriptionMarkdown)) return InvalidDefinition();
            var folder = ScriptLibraryPlacement.NormalizeFolder(jobCreate.FolderPath);
            return new(async token => JobReceipt(await jobs.CreateAsync(new CreateJobDefinitionCommand(jobCreate.Name, folder,
                jobCreate.Description, jobTenant, string.Empty) { DetailedDescriptionMarkdown = jobCreate.DetailedDescriptionMarkdown }, token)));
        }

        if (data is UpdateJobDefinitionDescriptionRequest description)
            data = new ChangeJobDefinitionMetadataRequest(description.JobId, description.ExpectedRevision, Description: description.Description);
        if (data is EditJobDefinitionRequest jobEdit && tenantId is { } tenant)
        {
            if (!TryDefinitionId(jobEdit.JobId, out var jobId) || !ReadRevision(jobEdit.ExpectedRevision, out var expected)) return InvalidDefinition();
            var db = services.GetRequiredService<OrchestratorDbContext>();
            var jobs = services.GetRequiredService<IJobDefinitionService>();
            if (!await JobEndpoints.CanonicalJobs(db).AnyAsync(job => job.Id == (long)jobId && job.TenantId == tenant, ct)) return MissingDefinition();
            var existing = await jobs.GetAsync(jobId, ct);
            if (existing?.TenantId != tenant) return MissingDefinition();
            if (existing.DefinitionRevision != expected) return StaleDefinition();

            Func<CancellationToken, Task<JobDefinitionInfo?>> apply;
            switch (jobEdit)
            {
                case ChangeJobDefinitionMetadataRequest metadata:
                    if (metadata is { Name: null, FolderPath: null, Description: null, DetailedDescriptionMarkdown: null } ||
                        metadata.Name is { } name && !ValidDefinitionName(name) ||
                        metadata.Description?.Length > 512 || !JobDescription.IsValidMarkdown(metadata.DetailedDescriptionMarkdown)) return InvalidDefinition();
                    var newPlacement = metadata.FolderPath is null ? null : ScriptLibraryPlacement.NormalizeFolder(metadata.FolderPath);
                    apply = token => jobs.UpdateCanonicalMetadataAsync(jobId, tenant, expected, metadata.Name, newPlacement,
                        metadata.Description, metadata.DetailedDescriptionMarkdown, token);
                    break;
                case SetJobDefinitionTargetRequest target:
                    if (existing.ScheduleState?.Activation == JobScheduleActivation.Active)
                        return new(null, Failure: DefinitionFailure("schedule_reauthorization_required", decision, StatusCodes.Status409Conflict));
                    var currentPolicy = existing.ExecutionPolicy ?? new JobExecutionPolicy();
                    var updatedPolicy = currentPolicy with { ThreadCount = target.ThreadCount ?? currentPolicy.ThreadCount,
                        NodeFailurePolicy = target.NodeFailurePolicy ?? currentPolicy.NodeFailurePolicy };
                    updatedPolicy.Validate();
                    await JobTargetDefinitionGuard.RequireAsync(db, tenant, target.Target, ct, lockDefinition: false);
                    apply = token => jobs.UpdateAsync(new UpdateJobDefinitionCommand(jobId, null, null, null, null, null)
                    { Target = target.Target, ExecutionPolicy = updatedPolicy }, token);
                    break;
                case DuplicateJobDefinitionRequest duplicate:
                    if (!ValidDefinitionName(duplicate.Name)) return InvalidDefinition();
                    var destinationFolder = ScriptLibraryPlacement.NormalizeFolder(duplicate.FolderPath ?? existing.FolderPath);
                    var copy = await jobs.GetDetailsAsync(jobId, ct);
                    if (copy?.Job.TenantId != tenant) return MissingDefinition();
                    apply = token => DuplicateInertAsync(jobs, copy, tenant, duplicate.Name, destinationFolder, token);
                    break;
                case RetireJobDefinitionRequest:
                    apply = token => jobs.DeleteAsync(jobId, token);
                    break;
                case LinkJobLibraryScriptRequest link:
                    if (!TryDefinitionId(link.ScriptId, out var linkedScriptId) || !ReadRevision(link.ExpectedSourceRevision, out var sourceRevision) ||
                        link.Ordinal is <= 0 or int.MaxValue) return InvalidDefinition();
                    var library = services.GetRequiredService<IScriptService>();
                    var source = await library.GetLibraryScriptAsync(linkedScriptId, ScriptLibraryQuery.ForTenant(tenant), ct);
                    if (source is null) return MissingDefinition();
                    if (source.SourceRevision != sourceRevision) return StaleDefinition();
                    apply = async token =>
                    {
                        var step = await jobs.AddStepAsync(new AddJobStepCommand(jobId, link.Ordinal, JobStepKind.LibraryScript,
                            null, null, linkedScriptId, null, link.Enabled) { ExpectedSourceRevision = sourceRevision }, token);
                        return step is null ? null : await jobs.GetAsync(jobId, token);
                    };
                    break;
                case ChangeJobDefinitionStepRequest stepEdit:
                    if (!TryDefinitionId(stepEdit.StepId, out var stepId) || stepEdit.Ordinal is <= 0 or int.MaxValue ||
                        stepEdit is { Enabled: null, Ordinal: null }) return InvalidDefinition();
                    if (!await db.JobSteps.AnyAsync(row => row.JobId == (long)jobId && row.Id == (long)stepId, ct)) return MissingDefinition();
                    apply = async token =>
                    {
                        if (stepEdit.Enabled is { } enabled && await jobs.UpdateStepAsync(new(stepId, null, null, null, null, null, enabled), token) is null)
                            return null;
                        if (stepEdit.Ordinal is { } ordinal && await jobs.ReorderStepAsync(stepId, ordinal, token) is null) return null;
                        return await jobs.GetAsync(jobId, token);
                    };
                    break;
                case RemoveJobDefinitionStepRequest removeStep:
                    if (!TryDefinitionId(removeStep.StepId, out var removedStep)) return InvalidDefinition();
                    if (!await db.JobSteps.AnyAsync(row => row.JobId == (long)jobId && row.Id == (long)removedStep, ct)) return MissingDefinition();
                    apply = async token => await jobs.DeleteStepAsync(removedStep, token) ? await jobs.GetAsync(jobId, token) : null;
                    break;
                case AddJobDefinitionParameterRequest add:
                    var addition = add.Parameter;
                    if (ParameterError(addition.Name, addition.Type, addition.Default, addition.OptionsJson) is { } addError)
                        return InvalidParameter(addError);
                    if (addition.DefaultSecretReference is not null && (addition.Type != "secret" || addition.Default is not null))
                        return InvalidParameter("job_parameter_reference_invalid");
                    var protectsDefault = addition.DefaultSecretReference is not null || addition.Type == "secret" && addition.Default is not null;
                    if (protectsDefault && !await HasParameterSecretAuthorityAsync(services, user, tenant, ct)) return new(null, Failure: Results.Forbid());
                    apply = async token =>
                    {
                        if (protectsDefault && !await HasParameterSecretAuthorityAsync(services, user, tenant, token))
                            throw new McpOperatorAdmissionRejectedException("permission_denied");
                        var saved = await jobs.AddParamAsync(new AddJobParameterCommand(jobId, addition.Name, addition.Type, addition.Required,
                            addition.Default, addition.Description, addition.OptionsJson)
                        { DefaultSecretReference = addition.DefaultSecretReference, ExpectedSecretTenantId = tenant }, token);
                        return saved is null ? null : await jobs.GetAsync(jobId, token);
                    };
                    break;
                case ChangeJobDefinitionParameterRequest changeParameter:
                    if (!TryDefinitionId(changeParameter.ParameterId, out var parameterId)) return InvalidDefinition();
                    var currentParameter = (await jobs.ListParamsAsync(jobId, ct)).SingleOrDefault(row => row.Id == parameterId);
                    if (currentParameter is null) return MissingDefinition();
                    var parameterEdit = changeParameter.Parameter;
                    var nextType = parameterEdit.Type ?? currentParameter.Type;
                    if (ParameterError(parameterEdit.Name ?? currentParameter.Name, nextType, parameterEdit.Default ?? currentParameter.DefaultValue,
                        parameterEdit.OptionsJson ?? currentParameter.OptionsJson) is { } editError) return InvalidParameter(editError);
                    if (parameterEdit.ClearProtectedDefault && parameterEdit.Default is not null)
                        return InvalidParameter("job_parameter_default_invalid");
                    if (parameterEdit.DefaultSecretReference is not null && (nextType != "secret" || parameterEdit.ClearProtectedDefault || parameterEdit.Default is not null))
                        return InvalidParameter("job_parameter_reference_invalid");
                    var requiresSecret = parameterEdit.DefaultSecretReference is not null || nextType == "secret" && parameterEdit.Default is not null;
                    if (requiresSecret && !await HasParameterSecretAuthorityAsync(services, user, tenant, ct)) return new(null, Failure: Results.Forbid());
                    apply = async token =>
                    {
                        if (requiresSecret && !await HasParameterSecretAuthorityAsync(services, user, tenant, token))
                            throw new McpOperatorAdmissionRejectedException("permission_denied");
                        var saved = await jobs.UpdateParamAsync(new UpdateJobParameterCommand(parameterId, parameterEdit.Name, parameterEdit.Type,
                            parameterEdit.Required, parameterEdit.Default, parameterEdit.Description, parameterEdit.OptionsJson)
                        { ClearProtectedDefault = parameterEdit.ClearProtectedDefault, DefaultSecretReference = parameterEdit.DefaultSecretReference, ExpectedSecretTenantId = tenant }, token);
                        return saved is null ? null : await jobs.GetAsync(jobId, token);
                    };
                    break;
                case RemoveJobDefinitionParameterRequest removeParameter:
                    if (!TryDefinitionId(removeParameter.ParameterId, out var removedParameter)) return InvalidDefinition();
                    if (!await db.JobParameters.AnyAsync(row => row.JobId == (long)jobId && row.Id == (long)removedParameter, ct)) return MissingDefinition();
                    apply = async token => await jobs.DeleteParamAsync(removedParameter, token) ? await jobs.GetAsync(jobId, token) : null;
                    break;
                default: return InvalidDefinition();
            }
            return new(async token =>
            {
                if (!await JobDefinitionMutationFence.LockActiveAsync(db, (long)jobId, token) ||
                    !await JobEndpoints.CanonicalJobs(db).AnyAsync(job => job.Id == (long)jobId && job.TenantId == tenant, token)) return null;
                var current = await jobs.GetAsync(jobId, token);
                if (current is null) return null;
                if (current.DefinitionRevision != expected) throw new DbUpdateConcurrencyException();
                return JobReceipt(await apply(token));
            }, jobEdit.JobId, jobEdit.ExpectedRevision);
        }

        var scripts = services.GetRequiredService<IScriptService>();
        var access = services.GetRequiredService<IEffectiveAccessService>();
        var write = await ScriptLibraryAuthorization.WriteAsync(user, access, ct);
        if (!write.Contains(tenantId)) return MissingDefinition();
        var scope = tenantId is { } id ? new ScriptLibraryQuery(false, [id]) : ScriptLibraryQuery.Shared;
        if (data is CreateLibrarySourceRequest create)
        {
            var valid = ScriptEndpoints.ValidateSource(new(create.Content, create.ScriptType, create.ContentHash), decision.Request.CorrelationId);
            if (valid is not IValueHttpResult { Value: ScriptSourceValidation source }) return new(null, Failure: valid);
            var name = ScriptLibraryPlacement.NormalizeName(create.Name);
            var folder = ScriptLibraryPlacement.NormalizeFolder(create.FolderPath);
            return new(async token => ScriptReceipt(await scripts.CreateAsync(new CreateScriptCommand(name, folder, create.Description,
                create.Content, source.ScriptType, null) { TenantId = tenantId }, token)), ContentHash: source.ContentHash);
        }

        var (identifier, revision) = data switch
        {
            UpdateLibrarySourceRequest update => (update.ScriptId, update.ExpectedSourceRevision),
            DeleteLibrarySourceRequest delete => (delete.ScriptId, delete.ExpectedSourceRevision),
            CopyLibrarySourceRequest copy => (copy.ScriptId, copy.ExpectedSourceRevision),
            _ => (string.Empty, string.Empty)
        };
        if (!TryDefinitionId(identifier, out var scriptId) || !ReadRevision(revision, out var observed)) return InvalidDefinition();
        var script = await scripts.GetLibraryScriptAsync(scriptId, data is CopyLibrarySourceRequest ? ScriptLibraryQuery.Shared : scope, ct);
        if (script is null) return MissingDefinition();
        if (script.SourceRevision != observed) return StaleDefinition();
        if (data is DeleteLibrarySourceRequest)
            return new(async token => ScriptReceipt(await scripts.DeleteAsync(scriptId, observed, token)), identifier, revision);
        if (data is CopyLibrarySourceRequest copyRequest && tenantId is { } destination)
        {
            var name = ScriptLibraryPlacement.NormalizeName(copyRequest.Name ?? script.Name);
            var folder = ScriptLibraryPlacement.NormalizeFolder(copyRequest.FolderPath ?? script.FolderPath);
            return new(async token => ScriptReceipt(await scripts.CopySharedAsync(scriptId, destination, observed, name, folder, token)), identifier, revision);
        }
        if (data is not UpdateLibrarySourceRequest change) return InvalidDefinition();
        string? contentHash = null;
        string? scriptType = null;
        if (change.Content is not null || change.ScriptType is not null || change.ContentHash is not null)
        {
            var valid = ScriptEndpoints.ValidateSource(new(change.Content ?? script.Content, change.ScriptType ?? script.ScriptType,
                change.ContentHash), decision.Request.CorrelationId);
            if (valid is not IValueHttpResult { Value: ScriptSourceValidation source }) return new(null, Failure: valid);
            contentHash = source.ContentHash;
            scriptType = change.ScriptType is null ? null : source.ScriptType;
        }
        var newName = change.Name is null ? null : ScriptLibraryPlacement.NormalizeName(change.Name);
        var newFolder = change.FolderPath is null ? null : ScriptLibraryPlacement.NormalizeFolder(change.FolderPath);
        return new(async token => ScriptReceipt(await scripts.UpdateAsync(new UpdateScriptCommand(scriptId, newName, newFolder,
                change.Description, change.Content, scriptType, null, observed), token)), identifier, revision, contentHash);

        PreparedDefinitionMutation InvalidParameter(string code) => new(null, Failure: Results.Problem(
            statusCode: StatusCodes.Status400BadRequest, title: "Job parameter validation failed.",
            extensions: new Dictionary<string, object?>
            {
                ["code"] = "job_invalid",
                ["correlationId"] = decision.Request.CorrelationId,
                ["validation"] = McpDefinitionValidationIssue.FromCode(code)
            }));
        PreparedDefinitionMutation InvalidDefinition() => new(null, Failure: DefinitionFailure("definition_invalid", decision, StatusCodes.Status400BadRequest));
        PreparedDefinitionMutation MissingDefinition() => new(null, Failure: DefinitionFailure("definition_not_found", decision, StatusCodes.Status404NotFound));
        PreparedDefinitionMutation StaleDefinition() => new(null, Failure: DefinitionFailure("definition_revision_conflict", decision, StatusCodes.Status409Conflict));
    }

    private static bool ReadRevision(string text, out long revision) =>
        long.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out revision) && revision > 0;

    private static bool ValidDefinitionName(string name) =>
        name.Length is > 0 and <= 120 && !string.IsNullOrWhiteSpace(name) && !name.Any(char.IsControl);

    private static async Task<JobDefinitionInfo?> DuplicateInertAsync(IJobDefinitionService jobs, JobDefinitionDetails source,
        int tenant, string name, string folder, CancellationToken ct)
    {
        var options = JobExecutionRuntimePolicy.MergeOptionsJson(null, JobExecutionRuntimePolicy.FromJob(source.Job));
        options = JobExecutionContextPolicy.MergeOptionsJson(options, JobExecutionContextPolicy.FromJob(source.Job));
        var copy = await jobs.CreateAsync(new(name, folder, source.Job.Description, tenant, string.Empty, options)
        { DetailedDescriptionMarkdown = source.Job.DetailedDescriptionMarkdown }, ct);
        foreach (var parameter in source.Params)
            if (await jobs.AddParamAsync(new(copy.Id, parameter.Name, parameter.Type, parameter.Required,
                parameter.Type.Equals("secret", StringComparison.OrdinalIgnoreCase) ? null : parameter.DefaultValue,
                parameter.Description, parameter.OptionsJson), ct) is null) return null;
        foreach (var step in source.Steps)
            if (await jobs.AddStepAsync(new(copy.Id, step.Ordinal, step.Type, step.Runner, step.Command,
                step.ScriptId, step.PayloadJson, step.Enabled), ct) is null) return null;
        return await jobs.GetAsync(copy.Id, ct);
    }

    private static string? ParameterError(string name, string type, string? value, string? options)
    {
        if (string.IsNullOrWhiteSpace(name) || name.Length > 96 || name.Any(char.IsControl)) return "job_parameter_name_invalid";
        if (type is not ("string" or "int" or "bool" or "json" or "select" or "secret")) return "job_parameter_type_invalid";
        if (type == "select" && JobParameterValue.SelectOptions(options).Count == 0) return "job_parameter_options_invalid";
        return JobParameterValue.Validate(type, value, required: false, options) is null ? null : "job_parameter_default_invalid";
    }

    private static Task<bool> HasParameterSecretAuthorityAsync(IServiceProvider services, ClaimsPrincipal user, int tenant, CancellationToken ct) =>
        services.GetRequiredService<IEffectiveAccessService>().AuthorizeAsync(user, NetRatelPermissions.SecretUse, tenant, ct);

    private static DefinitionMutationReceipt? ScriptReceipt(ScriptInfo? source) => source is null ? null :
        new(source.Id.ToString(CultureInfo.InvariantCulture), source.SourceRevision.ToString(CultureInfo.InvariantCulture), false);

    private static DefinitionMutationReceipt? JobReceipt(JobDefinitionInfo? job) => job is null ? null :
        new(job.Id.ToString(CultureInfo.InvariantCulture), job.DefinitionRevision.ToString(CultureInfo.InvariantCulture), false);

    private static IResult DefinitionReplay(McpOperatorConfirmationAdmission result, McpOperatorDecision decision)
    {
        if (result.Outcome == McpOperatorIdempotencyOutcome.Succeeded && result.ResultReference?.Split(':') is ["definition", var id, var revision])
            return Results.Ok(new DefinitionMutationReceipt(id, revision, true));
        var code = result.FailureCode ?? (result.Outcome == McpOperatorIdempotencyOutcome.Pending ? "idempotency_pending" : "idempotency_replay_unavailable");
        return DefinitionFailure(code, decision, StatusCodes.Status409Conflict);
    }

    private static IResult DefinitionFailure(string code, McpOperatorDecision decision, int status) =>
        Results.Problem(statusCode: status, title: "The definition request did not complete.", extensions: new Dictionary<string, object?>
        { ["code"] = code, ["correlationId"] = decision.Request.CorrelationId });

    private sealed record PreparedDefinitionMutation(Func<CancellationToken, Task<DefinitionMutationReceipt?>>? Apply,
        string? Id = null, string? Revision = null, string? ContentHash = null, IResult? Failure = null);

    private sealed record DefinitionMutationReceipt(string Id, string Revision, bool Replayed);
}
