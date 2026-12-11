using System.Text.Json;
using NetRatel.API.Middleware;
using NetRatel.API.Services.Jobs;
using NetRatel.Application.Jobs;
using NetRatel.Infrastructure.Persistence;
using NetRatel.Shared.Contracts.Jobs;
using NetRatel.Shared.Operations;

namespace NetRatel.API.Endpoints.Client;

public static partial class ManagedOperationEndpoints
{
    private static async Task<IResult> JobScheduleOperationAsync(ManagedOperationDescriptor descriptor,
        int tenant, JsonElement request, HttpContext http, OrchestratorDbContext db,
        ManagedOperationAdmissionResult? admitted, CancellationToken ct)
    {
        var services = http.RequestServices;
        try
        {
            switch (descriptor.Operation)
            {
                case "schedule_preview":
                    return await JobEndpoints.PreviewScheduleAsync(Data<JobScheduleDto>(request),
                        services.GetRequiredService<JobScheduleCron>(), services.GetRequiredService<JobScheduleClock>(), ct);
                case "schedule_get":
                case "schedule_occurrences":
                    var history = Data<JobScheduleHistoryRequest>(request);
                    if (history.JobId is 0 or > long.MaxValue) return Results.NotFound();
                    var job = await services.GetRequiredService<IJobDefinitionService>().GetAsync(history.JobId, ct);
                    if (job?.TenantId != tenant) return Results.NotFound();
                    return descriptor.Operation == "schedule_get"
                        ? Results.Ok(JobSchedulePolicy.FromJob(job)?.ToDto(job.ScheduleState))
                        : await JobEndpoints.ScheduleHistoryAsync(history.JobId, tenant, history.Limit, db, ct);
                case "schedule_update":
                    var update = Data<ManagedJobScheduleUpdateRequest>(request);
                    var fromMcp = update.Schedule.Enabled && http.TryGetMcpOperatorDelegation(out _)
                        ? JobScheduleMcpPolicy.Capture(http, admitted?.Decision, admitted?.ServicePrincipal) : null;
                    return await JobEndpoints.UpdateScheduleAsync(update.JobId, tenant, update.Schedule, false,
                        update.Reauthorize, update.ExpectedRevision, http, services.GetRequiredService<JobScheduleConfiguration>(), ct, fromMcp);
                case "schedule_activate":
                    var activate = Data<ManagedJobScheduleActivationRequest>(request);
                    var activationMcp = http.TryGetMcpOperatorDelegation(out _)
                        ? JobScheduleMcpPolicy.Capture(http, admitted?.Decision, admitted?.ServicePrincipal) : null;
                    return await JobEndpoints.UpdateScheduleAsync(activate.JobId, tenant, null, true,
                        activate.Reauthorize, activate.ExpectedRevision, http, services.GetRequiredService<JobScheduleConfiguration>(), ct, activationMcp);
                default:
                    throw new InvalidOperationException("Unmapped job schedule operation.");
            }
        }
        catch (JobScheduleMcpDenial error)
        {
            return Results.Json(new { code = error.Code, field = error.Field, remediation = error.Message,
                correlationId = http.TraceIdentifier }, statusCode: error.Status);
        }
        catch (JobScheduleValidationException error)
        {
            return Results.BadRequest(new { code = error.Code, field = error.Field, remediation = error.Message,
                correlationId = http.TraceIdentifier });
        }
        catch (JobScheduleRevisionException error)
        {
            return Results.Conflict(new { code = "schedule_revision_changed", field = "expectedRevision",
                remediation = error.Message, correlationId = http.TraceIdentifier });
        }
        catch (ExecutionAdmissionDeniedException)
        {
            return Results.Json(new { code = "schedule_application_permission_denied", field = "authority",
                remediation = "Verify the current configuring identity and tenant permissions.", correlationId = http.TraceIdentifier }, statusCode: 403);
        }
        catch (JobTargetValidationException error) { return Results.Json(new { code = error.Code, detail = error.Message }, statusCode: error.StatusCode); }
    }
}
