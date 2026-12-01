using System.Globalization;
using System.Net.Http.Json;
using Microsoft.AspNetCore.WebUtilities;
using NetRatel.Shared.Contracts.Requests;
using NetRatel.Web.Models.Requests;

namespace NetRatel.Web.Services.Requests;

public class RequestApiService
{
    private readonly IHttpClientFactory _clientFactory;

    public RequestApiService(IHttpClientFactory clientFactory)
    {
        _clientFactory = clientFactory;
    }

    private HttpClient CreateClient() => _clientFactory.CreateClient("OrchestratorApi");

    public async Task<IReadOnlyList<RequestDto>> GetRequestsAsync(CancellationToken cancellationToken = default)
    {
        var client = CreateClient();
        var result = await client.GetFromJsonAsync<List<RequestDto>>("/api/v1/requests", cancellationToken);
        return result ?? new List<RequestDto>();
    }

    public async Task<RequestHistoryPage> GetHistoryAsync(int page, int pageSize, string search, RequestHistoryStatus status,
        int? tenantId, CancellationToken cancellationToken = default)
    {
        using var client = CreateClient();
        var path = QueryHelpers.AddQueryString("/api/v1/requests/history", new Dictionary<string, string?>
        {
            ["page"] = page.ToString(CultureInfo.InvariantCulture),
            ["pageSize"] = pageSize.ToString(CultureInfo.InvariantCulture),
            ["search"] = string.IsNullOrWhiteSpace(search) ? null : search,
            ["status"] = status.ToString(),
            ["tenantId"] = tenantId?.ToString(CultureInfo.InvariantCulture)
        });
        return await client.GetFromJsonAsync<RequestHistoryPage>(path, cancellationToken)
            ?? throw new InvalidOperationException("Request history is unavailable.");
    }

    public async Task<RequestDto> GetRequestAsync(int id, CancellationToken cancellationToken = default)
    {
        using var client = CreateClient();
        return await client.GetFromJsonAsync<RequestDto>($"/api/v1/requests/{id}", cancellationToken)
            ?? throw new InvalidOperationException("Request details are unavailable.");
    }

    public async Task UpdateRequestAsync(int id, UpdateRequestDto request, CancellationToken cancellationToken = default)
    {
        var client = CreateClient();
        var response = await client.PutAsJsonAsync($"/api/v1/requests/{id}", request, cancellationToken);
        response.EnsureSuccessStatusCode();
    }
}
