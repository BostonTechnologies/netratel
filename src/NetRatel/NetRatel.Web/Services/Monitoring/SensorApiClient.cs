using System.Globalization;
using System.Net.Http.Json;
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

    public Task<SensorAvailabilityPoint[]> AvailabilityAsync(int tenant, Guid id, DateTimeOffset from, DateTimeOffset to, CancellationToken ct) =>
        GetAsync<SensorAvailabilityPoint[]>(Range(Item(tenant, id) + "/availability", from, to), ct);

    public Task<SensorDefinition> SaveAsync(int tenant, SensorDefinition? before, SensorSettings settings, CancellationToken ct) =>
        before is null ? SendAsync<SensorDefinition>(Root(tenant), HttpMethod.Post, settings, ct) :
            SendAsync<SensorDefinition>(Item(tenant, before.SensorId), HttpMethod.Put, new SensorWrite(before.Revision, settings), ct);

    public Task<SensorProbeResult> TestAsync(int tenant, SensorSettings settings, CancellationToken ct) =>
        SendAsync<SensorProbeResult>(Root(tenant) + "/test", HttpMethod.Post, settings, ct);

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
            var message = response.StatusCode switch
            {
                System.Net.HttpStatusCode.Forbidden => "Sensor access or target approval was denied.",
                System.Net.HttpStatusCode.Conflict => "The sensor changed. Refresh before retrying.",
                System.Net.HttpStatusCode.TooManyRequests => "The sensor operation is at capacity. Try again shortly.",
                System.Net.HttpStatusCode.NotFound => "The sensor is unavailable in this tenant.",
                System.Net.HttpStatusCode.UnprocessableEntity => "The selected credential is unavailable.",
                System.Net.HttpStatusCode.BadRequest => "Check the sensor configuration and try again.",
                _ => "The sensor service is unavailable."
            };
            throw new HttpRequestException(message, null, response.StatusCode);
        }
        return await response.Content.ReadFromJsonAsync<T>(cancellationToken: ct).ConfigureAwait(false)
            ?? throw new HttpRequestException("The sensor service returned an empty result.");
    }

    private static string Root(int tenant) => $"/api/v2/tenants/{tenant}/sensors";
    private static string Item(int tenant, Guid id) => Root(tenant) + "/" + id.ToString("D");
    private static string Range(string path, DateTimeOffset from, DateTimeOffset to) => QueryHelpers.AddQueryString(path,
        new Dictionary<string, string?> { ["fromUtc"] = from.ToString("O"), ["toExclusiveUtc"] = to.ToString("O") });
}
