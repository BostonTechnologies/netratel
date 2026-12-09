using System.Security.Claims;
using System.Security.Cryptography;
using System.Text.Json;
using NetRatel.API.Services;
using NetRatel.Application.Operations;
using NetRatel.Shared.Contracts;
using NetRatel.Shared.Operations;

namespace NetRatel.API.Endpoints.Client;

public static partial class ManagedOperationEndpoints
{
    private const string ClientReleaseTool = "netratel_client_releases";

    private static async Task<IResult> ClientReleaseOperationAsync(ManagedOperationDescriptor descriptor, JsonElement request,
        bool confirmed, HttpContext http, ManagedOperationAdmission admission, ManagedOperationAdmissionResult admitted, CancellationToken ct)
    {
        var services = http.RequestServices;
        var decision = admitted.Decision!;
        var data = request.TryGetProperty("data", out var value)
            ? value.Deserialize(descriptor.DataType!, ManagedOperationCatalog.JsonOptions) : null;
        if (!descriptor.Mutation)
        {
            try { return Results.Ok(await ReadClientReleaseAsync(descriptor.Operation, data, services, ct)); }
            catch (Exception error) when (IsReleaseError(error)) { return ClientReleaseFailure(error); }
        }

        var hash = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(data, descriptor.DataType!,
            ManagedOperationCatalog.JsonOptions)));
        var confirmations = services.GetRequiredService<IMcpOperatorConfirmationService>();
        if (!confirmed)
        {
            try
            {
                var review = await ReviewClientReleaseMutationAsync(data!, services, ct);
                var plan = await confirmations.CreatePlanAsync(new McpOperatorConfirmationPlanRequest(decision, hash), ct);
                return Results.Ok(new { RequiresConfirm = true, plan.PlanToken, plan.IdempotencyKey, plan.ExpiresAtUtc, Review = review });
            }
            catch (Exception error) when (IsReleaseError(error)) { return ClientReleaseFailure(error); }
        }

        if (!request.TryGetProperty("planToken", out var planToken) || !request.TryGetProperty("idempotencyKey", out var key))
            return Results.Conflict(new { code = "confirmation_plan_invalid" });
        var actor = admitted.User!.FindFirstValue(ClaimTypes.NameIdentifier);
        if (string.IsNullOrWhiteSpace(actor)) return Results.Forbid();
        var accepted = await confirmations.ConfirmAsync(new(planToken.GetString()!, key.GetString()!, hash, decision), ct);
        if (!accepted.IsNewDispatch || accepted.IdempotencyId is not { } idempotencyId)
            return accepted.Outcome == McpOperatorIdempotencyOutcome.Succeeded
                ? Results.Ok(new { Replayed = true, accepted.ResultReference })
                : Results.Conflict(new { code = accepted.FailureCode ?? "client_release_reconcile", accepted.Outcome, accepted.ResultReference });

        object result;
        string reference;
        try
        {
            var current = await admission.EvaluateAsync(descriptor, request, http, ct);
            if (current.Decision is not { } refreshed || refreshed.SelectedPolicyVersion != decision.SelectedPolicyVersion ||
                !refreshed.MatchingPolicyIds.SequenceEqual(decision.MatchingPolicyIds))
                throw new McpOperatorAdmissionRejectedException("confirmation_plan_stale");
            await admission.RecordAcceptedAsync(current, ct);
            (result, reference) = await ApplyClientReleaseMutationAsync(descriptor.Operation, data!, actor, services, ct);
        }
        catch (McpOperatorAdmissionRejectedException error)
        {
            await confirmations.CompleteAsync(idempotencyId, McpOperatorIdempotencyOutcome.Failed, error.FailureCode, ct);
            return Denied(error.FailureCode);
        }
        catch (Exception error) when (IsReleaseError(error))
        {
            await confirmations.CompleteAsync(idempotencyId, McpOperatorIdempotencyOutcome.Failed, "client_release_rejected", ct);
            return ClientReleaseFailure(error);
        }

        await confirmations.CompleteAsync(idempotencyId, McpOperatorIdempotencyOutcome.Succeeded, reference, ct);
        return Results.Ok(result);
    }

    private static async Task<object> ReadClientReleaseAsync(string operation, object? data, IServiceProvider services, CancellationToken ct)
    {
        var management = services.GetRequiredService<ClientReleaseManagementService>();
        var deletion = services.GetRequiredService<ClientReleaseDeletionService>();
        var imports = services.GetRequiredService<ClientReleaseImportService>();
        var retention = services.GetRequiredService<ClientReleaseRetentionService>();
        switch (operation)
        {
            case "list":
                var list = (ClientReleasePageQuery)data!;
                ClientReleaseRetentionService.ValidateQuery(list);
                return await services.GetRequiredService<ClientReleaseWorkspaceService>()
                    .ReadAsync(list.Page, list.PageSize, list.Search, list.Channel, list.RuntimeId, "local", false, ct);
            case "get":
                var version = ((ClientReleaseVersionQuery)data!).Version;
                return new { Version = version, Runtimes = await management.RuntimesAsync(version, ct),
                    Inventory = await deletion.PreviewAsync(version, ct) };
            case "upstream_releases":
                var query = (ClientReleaseUpstreamQuery)data!;
                if (query.Page is < 0 or > 29 || query.Channel is not ("all" or "stable" or "prerelease"))
                    throw new ArgumentException("Use a valid upstream page and channel.");
                return await services.GetRequiredService<IGitHubClientReleaseCatalog>().ListAsync(query.Channel, query.Page, query.Refresh, ct);
            case "inventory":
            case "retention_preview":
                return await retention.PreviewAsync((ClientReleasePageQuery)data!, ct);
            case "storage_summary":
                return (await retention.PreviewAsync(new(), ct)).Storage;
            case "import_status":
                return await imports.GetAsync(((ClientReleaseImportQuery)data!).ImportId, ct)
                    ?? throw new KeyNotFoundException("The selected client release import was not found.");
            case "verify":
                return await management.VerifyAsync(((ClientReleaseImportQuery)data!).ImportId, ct);
            case "download":
                var package = await management.ArtifactAsync((ClientReleaseArtifactQuery)data!, ct);
                return new { Artifact = package, DownloadPath =
                    $"/api/v1/client-updates/local-releases/{Uri.EscapeDataString(package.Version)}/{Uri.EscapeDataString(package.Rid)}/archive" };
            case "dependencies":
            case "preview_delete":
                return await deletion.PreviewAsync(((ClientReleaseVersionQuery)data!).Version, ct);
            case "deletion_status":
                return await deletion.ListAsync(ct);
            default:
                throw new InvalidOperationException("Unmapped client release read.");
        }
    }

    private static async Task<object> ReviewClientReleaseMutationAsync(object data, IServiceProvider services, CancellationToken ct)
    {
        switch (data)
        {
            case ClientReleaseImportIntent import:
                ClientReleaseManagementService.RequireVersion(import.Version);
                var upstream = await services.GetRequiredService<IGitHubClientReleaseCatalog>().FindAsync(import.ReleaseId, ct)
                    ?? throw new KeyNotFoundException("The selected trusted upstream release was not found.");
                if (upstream.Version != import.Version)
                    throw new InvalidOperationException("The upstream release does not match the reviewed version.");
                return upstream;
            case ClientReleaseApproveIntent approve:
                var status = await services.GetRequiredService<ClientReleaseImportService>().GetAsync(approve.ImportId, ct)
                    ?? throw new KeyNotFoundException("The selected release import was not found.");
                if (status.UpdatedAtUtc != approve.ExpectedUpdatedAtUtc ||
                    status.State != NetRatel.Infrastructure.Persistence.ClientReleaseImportState.Imported)
                    throw new InvalidOperationException("The reviewed import revision is stale or the import is incomplete.");
                return status;
            case ClientReleaseRuntimeIntent runtime:
                var release = await services.GetRequiredService<ClientReleaseManagementService>().RuntimeAsync(runtime.ReleaseId, ct);
                if (release.Revision != runtime.ExpectedRevision)
                    throw new InvalidOperationException("The runtime revision changed. Review its current state.");
                return release;
            case ClientReleaseDeleteIntent delete:
                var plan = await services.GetRequiredService<ClientReleaseDeletionService>().PreviewAsync(delete.Version, ct);
                if (!ClientReleaseRetentionService.IsInventoryToken(delete.InventoryToken) || plan.InventoryToken != delete.InventoryToken)
                    throw new InvalidOperationException("Refresh the preview to review the current inventory.");
                return plan;
            case ClientReleaseRetentionIntent retain:
                var retention = services.GetRequiredService<ClientReleaseRetentionService>();
                retention.RequireApplyEnabled();
                var plans = await services.GetRequiredService<ClientReleaseDeletionService>()
                    .PreviewBatchAsync(retain.InventoryTokens.Keys.ToArray(), ct);
                if (plans.Any(plan => plan.InventoryToken != retain.InventoryTokens[plan.Version]))
                    throw new InvalidOperationException("Refresh the retention preview to review the current inventory.");
                return plans;
            default:
                throw new ArgumentException("The requested release mutation is unsupported.");
        }
    }

    private static async Task<(object Result, string Reference)> ApplyClientReleaseMutationAsync(string operation, object data,
        string actor, IServiceProvider services, CancellationToken ct)
    {
        var imports = services.GetRequiredService<ClientReleaseImportService>();
        switch (data)
        {
            case ClientReleaseImportIntent import:
                var queued = await imports.QueueAsync(import.ReleaseId, actor, ct, import.Version)
                    ?? throw new KeyNotFoundException("The selected trusted upstream release was not found.");
                return (queued, $"import:{queued.Id:D}");
            case ClientReleaseApproveIntent approve:
                if (!await imports.PublishAsync(approve.ImportId, actor, approve.ConfirmPrerelease, ct,
                    expectedUpdatedAtUtc: approve.ExpectedUpdatedAtUtc))
                    throw new KeyNotFoundException("The selected release import was not found.");
                var published = await imports.GetAsync(approve.ImportId, ct)
                    ?? throw new KeyNotFoundException("The published release import was not found.");
                return (published, $"import:{published.Id:D}");
            case ClientReleaseRuntimeIntent runtime:
                var updated = await services.GetRequiredService<ClientReleaseManagementService>()
                    .SetEnabledAsync(runtime.ReleaseId, operation == "enable", actor, ct, runtime.ExpectedRevision);
                return (updated, $"runtime:{updated.ReleaseId:D}:{updated.Revision}");
            case ClientReleaseDeleteIntent delete:
                if (!ClientReleaseRetentionService.IsInventoryToken(delete.InventoryToken))
                    throw new ArgumentException("Supply the inventory token from the reviewed version.");
                var receipt = await services.GetRequiredService<ClientReleaseDeletionService>()
                    .DeleteAsync(delete.Version, actor, ct, expectedInventoryToken: delete.InventoryToken);
                return (receipt, $"deletion:{receipt.Id:D}");
            case ClientReleaseRetentionIntent retain:
                var result = await services.GetRequiredService<ClientReleaseRetentionService>().ApplyAsync(retain, actor, ct);
                return (result, "retention:inspect-deletion-status");
            default:
                throw new ArgumentException("The requested release mutation is unsupported.");
        }
    }

    private static bool IsReleaseError(Exception error) =>
        error is ArgumentException or InvalidOperationException or KeyNotFoundException or IOException
            or ClientArtifactConflictException or HttpRequestException or JsonException;

    private static IResult ClientReleaseFailure(Exception error) => error switch
    {
        ArgumentException => Results.BadRequest(new { code = "client_release_request_invalid", message = error.Message }),
        KeyNotFoundException or FileNotFoundException => Results.NotFound(new { code = "client_release_not_found" }),
        HttpRequestException => Results.Problem(title: "The trusted release source is unavailable.", statusCode: 502),
        InvalidOperationException => Results.Conflict(new { code = "client_release_blocked", message = error.Message }),
        _ => Results.Conflict(new { code = "client_release_integrity_failed",
            message = "Verify the catalog, archive integrity or storage access before retrying." })
    };
}
