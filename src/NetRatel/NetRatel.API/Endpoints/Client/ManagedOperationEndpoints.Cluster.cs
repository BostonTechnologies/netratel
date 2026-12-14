using System.Text.Json;
using NetRatel.API.Services.ClusterOperations;
using NetRatel.Application.Operations;
using NetRatel.Shared.Contracts;
using NetRatel.Shared.Operations;

namespace NetRatel.API.Endpoints.Client;

public static partial class ManagedOperationEndpoints
{
    private static async Task<IResult> ReadClusterAsync(ManagedOperationDescriptor operation, JsonElement request,
        HttpContext http, ManagedOperationAdmission admission, ManagedOperationAdmissionResult admitted, CancellationToken ct)
    {
        var monitor = http.RequestServices.GetRequiredService<ClusterMonitor>();
        var query = operation.DataType is null ? null :
            (IClusterQuery?)request.GetProperty("data").Deserialize(operation.DataType, ManagedOperationCatalog.JsonOptions);
        if (query is ClusterWindowQuery window)
        {
            if (!monitor.TrySubscribe()) return Results.Problem(statusCode: 429, title: "cluster_window_capacity");
            try { await monitor.WaitForChangeAsync(window, ct); }
            finally { monitor.Unsubscribe(); }
            // Resolve current authorization again after waiting, before reading a privileged frame.
            admitted = await admission.EvaluateAsync(operation, request, http, ct);
            if (admitted.FailureCode is { } failure) return Denied(failure);
        }

        try { await admission.RecordAcceptedAsync(admitted, ct); }
        catch (McpOperatorAdmissionRejectedException rejection) { return Denied(rejection.FailureCode); }

        var now = http.RequestServices.GetRequiredService<TimeProvider>().GetUtcNow();
        var minutes = query is ClusterMetricQuery metric ? (now - metric.FromUtc).TotalMinutes switch
            { <= 15 => 15, <= 60 => 60, _ => 1440 } : 0;
        var snapshot = monitor.Read(minutes, minutes != 0);
        if (snapshot is null) return Results.Problem(statusCode: 503, title: "cluster_observation_unavailable");
        return Results.Ok(ClusterProjection.Read(snapshot, operation.Operation, query, now, minutes));
    }
}
