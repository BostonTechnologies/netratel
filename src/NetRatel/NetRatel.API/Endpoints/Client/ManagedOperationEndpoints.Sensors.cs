using System.Text.Json;
using NetRatel.API.Endpoints.Monitoring;
using NetRatel.API.Services.Sensors;
using NetRatel.Shared.Contracts.Sensors;

namespace NetRatel.API.Endpoints.Client;

public static partial class ManagedOperationEndpoints
{
    private static Task<IResult> SensorOperationAsync(string operation, int tenant, JsonElement request, HttpContext http,
        ManagedOperationAdmissionResult? admitted, CancellationToken ct)
    {
        var sensors = http.RequestServices.GetRequiredService<SensorApiService>();
        var actor = http.User;
        var id = request.TryGetProperty("sensorId", out var sensor) ? sensor.GetGuid() : Guid.Empty;
        return operation switch
        {
            "permissions" => SensorEndpoints.ExecuteAsync(() => sensors.PermissionsAsync(tenant, actor, ct)),
            "list" => SensorEndpoints.ExecuteAsync(() => sensors.ListAsync(tenant, Data<SensorListQuery>(request), actor, ct)),
            "get" => SensorEndpoints.ExecuteAsync(() => sensors.GetAsync(tenant, id, actor, ct)),
            "summary" => SensorEndpoints.ExecuteAsync(() => sensors.SummaryAsync(tenant, actor, ct)),
            "clients" => SensorEndpoints.ExecuteAsync(() => sensors.ClientsAsync(tenant,
                request.TryGetProperty("search", out var search) ? search.GetString() : null, 25, actor, ct)),
            "published_flows" => SensorEndpoints.ExecuteAsync(() => sensors.PublishedFlowsAsync(tenant, actor, ct)),
            "alerts" => SensorEndpoints.ExecuteAsync(() => sensors.ActiveAlertsAsync(tenant, id, actor, ct)),
            "history" => SensorEndpoints.ExecuteAsync(async () =>
            {
                var range = Data<SensorRangeQuery>(request);
                return await sensors.HistoryAsync(tenant, id, range.FromUtc, range.ToExclusiveUtc, range.BeforeOrdinal, range.Limit, actor, ct);
            }),
            "availability" => SensorEndpoints.ExecuteAsync(async () =>
            {
                var range = Data<SensorRangeQuery>(request);
                return await sensors.AvailabilityAsync(tenant, id, range.FromUtc, range.ToExclusiveUtc, range.Points, actor, ct);
            }),
            "review_target" => SensorEndpoints.ExecuteAsync(() =>
            {
                var review = Data<SensorTargetReviewRequest>(request);
                return sensors.ReviewTargetAsync(tenant, review.Settings, review.PrivateNetworks, actor, ct);
            }),
            "create" => SensorEndpoints.ExecuteAsync(() => Capture(() => sensors.CreateAsync(tenant, Data<SensorSettings>(request), actor, ct))),
            "update" => SensorEndpoints.ExecuteAsync(() => Capture(() => sensors.UpdateAsync(tenant, id, Data<SensorWrite>(request), actor, ct))),
            "execution_authority" => SensorEndpoints.ExecuteAsync(() => sensors.InspectAuthorityAsync(tenant, id, actor, ct)),
            "rebind_authority" => SensorEndpoints.ExecuteAsync(() => Capture(() =>
                sensors.RebindAuthorityAsync(tenant, id, Data<SensorRebindRequest>(request), actor, ct))),
            "test" => SensorEndpoints.ExecuteAsync(() => Capture(() => sensors.TestAsync(tenant, Data<SensorSettings>(request), actor, ct))),
            "run" => SensorEndpoints.ExecuteAsync(() => sensors.RunAsync(tenant, id, Data<SensorRevision>(request).ExpectedRevision, actor, ct)),
            "pause" => SensorEndpoints.ExecuteAsync(() => sensors.SetEnabledAsync(tenant, id,
                Data<SensorRevision>(request).ExpectedRevision, false, actor, ct)),
            "resume" => SensorEndpoints.ExecuteAsync(() => sensors.SetEnabledAsync(tenant, id,
                Data<SensorRevision>(request).ExpectedRevision, true, actor, ct)),
            "clone" => SensorEndpoints.ExecuteAsync(() => Capture(() =>
                sensors.CloneAsync(tenant, id, Data<SensorRevision>(request).ExpectedRevision, actor, ct))),
            "delete" => SensorEndpoints.ExecuteAsync(() => sensors.DeleteAsync(tenant, id, Data<SensorRevision>(request).ExpectedRevision, actor, ct)),
            "target_policies" => SensorEndpoints.ExecuteAsync(() => sensors.ListPoliciesAsync(tenant,
                request.TryGetProperty("skip", out var offset) ? offset.GetInt32() : 0, 25, actor, ct)),
            "save_target_policy" => SensorEndpoints.ExecuteAsync(() => sensors.SavePolicyAsync(tenant, Id(request, "policyId"),
                Data<SensorTargetPolicyWrite>(request), actor, ct)),
            "delete_target_policy" => SensorEndpoints.ExecuteAsync(() => sensors.DeletePolicyAsync(tenant, Id(request, "policyId"),
                Data<SensorRevision>(request).ExpectedRevision, actor, ct)),
            _ => throw new InvalidOperationException("Unmapped sensor operation.")
        };

        Task<T> Capture<T>(Func<Task<T>> mutation)
        {
            http.RequestServices.GetRequiredService<SensorMcpPolicy>().Capture(http, admitted?.Decision, admitted?.ServicePrincipal);
            return mutation();
        }
    }
}
