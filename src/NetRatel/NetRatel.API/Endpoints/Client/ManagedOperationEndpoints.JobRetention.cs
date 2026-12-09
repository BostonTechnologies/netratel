using System.Text.Json;
using NetRatel.API.Endpoints.Jobs;
using NetRatel.Infrastructure.Services;
using NetRatel.Shared.Contracts.Jobs;

namespace NetRatel.API.Endpoints.Client;

public static partial class ManagedOperationEndpoints
{
    private static bool IsJobRetentionOperation(string operation) =>
        operation is "job_retention_settings" or "job_retention_status" or "job_retention_preview" or "save_job_retention_settings";

    private static async Task<IResult> JobRetentionAsync(string operation, int tenant, JsonElement request,
        HttpContext http, CancellationToken ct)
    {
        var store = http.RequestServices.GetRequiredService<JobRetentionStore>();
        return operation switch
        {
            "job_retention_settings" => Results.Ok(await store.ReadAsync(tenant, ct)),
            "job_retention_status" => Results.Ok(await store.StatusAsync(tenant, ct)),
            "job_retention_preview" => await JobRetentionEndpoints.PreviewAsync(tenant, Data<JobRetentionPreviewRequest>(request), store, ct),
            "save_job_retention_settings" => await JobRetentionEndpoints.SaveAsync(tenant, Data<SaveJobRetentionPolicy>(request), http.User, store, ct),
            _ => throw new InvalidOperationException("Unmapped job retention operation.")
        };
    }
}
