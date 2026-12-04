using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.WebUtilities;
using NetRatel.Shared.Contracts.Monitoring;
using NetRatel.Shared.Contracts.Sensors;

namespace NetRatel.Web.Services.Monitoring;

public sealed class SensorApiClient(IHttpClientFactory factory)
{
    private readonly HttpClient _http = factory.CreateClient(MonitoringApiService.ClientName);

    public Task<SensorTenant[]> TenantsAsync(CancellationToken ct = default) => GetAsync<SensorTenant[]>("/api/v2/sensors/tenants", ct);
    public Task<SensorPermissions> PermissionsAsync(int tenant, CancellationToken ct) => GetAsync<SensorPermissions>(Root(tenant) + "/permissions", ct);
    public Task<MonitoringPublishedFlowDto[]> PublishedFlowsAsync(int tenant, CancellationToken ct) =>
        GetAsync<MonitoringPublishedFlowDto[]>(Root(tenant) + "/published-flows", ct);
    public Task<SensorStateCount[]> SummaryAsync(int tenant, CancellationToken ct) => GetAsync<SensorStateCount[]>(Root(tenant) + "/summary", ct);
    public Task<SensorDefinition> GetAsync(int tenant, Guid id, CancellationToken ct) => GetAsync<SensorDefinition>(Item(tenant, id), ct);
    public Task<SensorAlertLink[]> AlertsAsync(int tenant, Guid id, CancellationToken ct) =>
        GetAsync<SensorAlertLink[]>(Item(tenant, id) + "/alerts", ct);
    public Task<SensorClientOption[]> ClientsAsync(int tenant, string? search, CancellationToken ct) =>
        GetAsync<SensorClientOption[]>(QueryHelpers.AddQueryString(Root(tenant) + "/clients", "search", search ?? ""), ct);

    public Task<SensorListPage> ListAsync(int tenant, SensorListQuery query, CancellationToken ct)
    {
        var values = new Dictionary<string, string?>
        {
            ["search"] = query.Search, ["tag"] = query.Tag, ["kind"] = query.Kind?.ToString(), ["state"] = query.State?.ToString(),
            ["source"] = query.Source?.ToString(), ["sort"] = query.Sort.ToString(),
            ["descending"] = query.Descending.ToString(CultureInfo.InvariantCulture),
            ["pageSize"] = query.PageSize.ToString(CultureInfo.InvariantCulture), ["offset"] = query.Offset.ToString(CultureInfo.InvariantCulture)
        };
        return GetAsync<SensorListPage>(QueryHelpers.AddQueryString(Root(tenant), values), ct);
    }

    public Task<SensorHistoryPage> HistoryAsync(int tenant, Guid id, DateTimeOffset from, DateTimeOffset to, long? before, CancellationToken ct)
    {
        var path = Range(Item(tenant, id) + "/history", from, to);
        return GetAsync<SensorHistoryPage>(before is null ? path : QueryHelpers.AddQueryString(path, "beforeOrdinal",
            before.Value.ToString(CultureInfo.InvariantCulture)), ct);
    }

    public Task<SensorAvailabilityPoint[]> AvailabilityAsync(int tenant, Guid id, DateTimeOffset from, DateTimeOffset to,
        CancellationToken ct, int? points = null)
    {
        var path = Range(Item(tenant, id) + "/availability", from, to);
        return GetAsync<SensorAvailabilityPoint[]>(points is { } count
            ? QueryHelpers.AddQueryString(path, "points", count.ToString(CultureInfo.InvariantCulture)) : path, ct);
    }

    public Task<SensorDefinition> SaveAsync(int tenant, SensorDefinition? before, SensorSettings settings, CancellationToken ct) =>
        before is null ? SendAsync<SensorDefinition>(Root(tenant), HttpMethod.Post, settings, ct) :
            SendAsync<SensorDefinition>(Item(tenant, before.SensorId), HttpMethod.Put, new SensorWrite(before.Revision, settings), ct);

    public Task<SensorProbeResult> TestAsync(int tenant, SensorSettings settings, CancellationToken ct) =>
        SendAsync<SensorProbeResult>(Root(tenant) + "/test", HttpMethod.Post, settings, ct);

    public Task<SensorTargetReview> ReviewTargetAsync(int tenant, SensorSettings settings, IReadOnlyList<string> privateNetworks,
        CancellationToken ct) =>
        SendAsync<SensorTargetReview>(QueryHelpers.AddQueryString(Root(tenant) + "/target-approval",
            privateNetworks.Select(network => KeyValuePair.Create<string, string?>("privateNetworks", network))),
            HttpMethod.Post, settings, ct);

    public Task<SensorTargetPolicyDefinition> ApproveTargetAsync(int tenant, SensorTargetApproval approval,
        SensorPolicyRevision? update, CancellationToken ct) =>
        SendAsync<SensorTargetPolicyDefinition>(Root(tenant) + $"/target-policies/{update?.PolicyId ?? Guid.NewGuid():D}", HttpMethod.Put,
            new SensorTargetPolicyWrite(update?.Revision ?? 0, approval), ct);

    public Task<T> ActionAsync<T>(int tenant, Guid id, long revision, string? action, CancellationToken ct) =>
        SendAsync<T>(Item(tenant, id) + (action is null ? "" : "/" + action), action is null ? HttpMethod.Delete : HttpMethod.Post,
            new SensorRevision(revision), ct);

    private async Task<T> GetAsync<T>(string uri, CancellationToken ct)
    {
        using var response = await _http.GetAsync(uri, ct).ConfigureAwait(false);
        return await ReadAsync<T>(response, ct).ConfigureAwait(false);
    }

    private async Task<T> SendAsync<T>(string uri, HttpMethod method, object body, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(method, uri)
        {
            Content = JsonContent.Create(body, body.GetType())
        };
        using var response = await _http.SendAsync(request, ct).ConfigureAwait(false);
        return await ReadAsync<T>(response, ct).ConfigureAwait(false);
    }

    private static async Task<T> ReadAsync<T>(HttpResponseMessage response, CancellationToken ct)
    {
        if (!response.IsSuccessStatusCode)
        {
            var code = await ReadProblemCodeAsync(response, ct).ConfigureAwait(false);
            var message = code switch
            {
                "sensor_target_policy_required" => "The selected location needs a current approval for this exact target. Check approval again.",
                "sensor_destination_prohibited" => "The deployment's network policy blocks this destination.",
                "sensor_instance_approval_permission_required" => "Approving this public instance check requires instance administrator access.",
                "sensor_private_network_approval_required" => "The target needs an explicit private network approval.",
                "sensor_dns_resolver_required" => "This query and execution location need an approved DNS resolver IP address.",
                "sensor_client_unavailable" => "The selected Client is unavailable in this tenant.",
                "sensor_client_capability_required" => "The selected Client does not support this sensor type.",
                "sensor_server_icmp_permission_required" => "Server lacks permission to send ICMP echo requests. Choose a capable Client or check Server ping permissions.",
                "sensor_server_icmp_unsupported" => "Server does not support ICMP echo on this platform or address family. Choose a capable Client.",
                "sensor_published_flow_unavailable" => "Choose a published flow version available in this tenant.",
                "sensor_policy_target_exists" => "A policy for this target changed while you were reviewing it. Check approval again.",
                "sensor_invalid_history_range" => $"Choose a history window of {SensorLimits.RawRetentionDays} days or less with the end after the start.",
                _ => response.StatusCode switch
                {
                    HttpStatusCode.Forbidden => "Your account does not have the required permission for this sensor action in this tenant.",
                    HttpStatusCode.Conflict => "The sensor changed. Refresh before trying again.",
                    HttpStatusCode.TooManyRequests => "The sensor operation is at capacity. Try again shortly.",
                    HttpStatusCode.NotFound => "The sensor is unavailable in this tenant.",
                    HttpStatusCode.UnprocessableEntity => "The selected credential is unavailable.",
                    HttpStatusCode.BadRequest => "Check the sensor configuration and try again.",
                    _ => "The sensor service is unavailable."
                }
            };
            throw new SensorApiException(code, message, response.StatusCode);
        }
        return await response.Content.ReadFromJsonAsync<T>(cancellationToken: ct).ConfigureAwait(false)
            ?? throw new HttpRequestException("The sensor service returned an empty result.");
    }

    private static async Task<string?> ReadProblemCodeAsync(HttpResponseMessage response, CancellationToken ct)
    {
        if (response.Content.Headers.ContentType?.MediaType != "application/problem+json") return null;
        try
        {
            var problem = await response.Content.ReadFromJsonAsync<SensorProblem>(cancellationToken: ct).ConfigureAwait(false);
            return problem?.Code ?? problem?.Title;
        }
        catch (JsonException) { return null; }
    }

    private sealed record SensorProblem(string? Code, string? Title);

    private static string Root(int tenant) => $"/api/v2/tenants/{tenant}/sensors";
    private static string Item(int tenant, Guid id) => Root(tenant) + "/" + id.ToString("D");
    private static string Range(string path, DateTimeOffset from, DateTimeOffset to) => QueryHelpers.AddQueryString(path,
        new Dictionary<string, string?> { ["fromUtc"] = from.ToString("O"), ["toExclusiveUtc"] = to.ToString("O") });
}

internal sealed class SensorApiException(string? code, string message, HttpStatusCode statusCode)
    : HttpRequestException(message, null, statusCode)
{
    public string? Code { get; } = code;
}
