using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Net.Http.Json;
using System.Threading;
using System.Threading.Tasks;

using NetRatel.Shared.Contracts.Scripts;

namespace NetRatel.Web.Services.ScriptLibrary;

public class ScriptLibraryClient
{
    private readonly IHttpClientFactory _http;

    public ScriptLibraryClient(IHttpClientFactory http) => _http = http;

    private HttpClient Api => _http.CreateClient("OrchestratorApi");

    public Task<List<ScriptDto>> ListAsync(CancellationToken ct) => ListAsync(ScriptDefinitionScope.Shared, null, ct);

    public async Task<List<ScriptDto>> ListAsync(ScriptDefinitionScope? scope, int? tenantId, CancellationToken ct)
    {
        var query = scope switch
        {
            ScriptDefinitionScope.Shared => "scope=shared",
            ScriptDefinitionScope.Tenant => $"scope=tenant&tenantId={tenantId}",
            _ => "scope=all"
        };
        using var resp = await Api.GetAsync("/api/v1/script-library?" + query, ct);
        await EnsureJsonAsync(resp);
        return (await resp.Content.ReadFromJsonAsync<List<ScriptDto>>(cancellationToken: ct)) ?? new();
    }

    public async Task<ScriptLibraryAccess> GetScopesAsync(CancellationToken ct) =>
        await Api.GetFromJsonAsync<ScriptLibraryAccess>("/api/v1/script-library/scopes", ct)
        ?? throw new InvalidOperationException("Script library scopes are unavailable.");

    public async Task<ScriptDto> CopyToTenantAsync(ulong id, CopySharedScriptRequest request, CancellationToken ct)
    {
        using var response = await Api.PostAsJsonAsync($"/api/v1/script-library/{id}/copy-to-tenant", request, ct);
        await EnsureSuccessJsonOrNoContentAsync(response);
        return await response.Content.ReadFromJsonAsync<ScriptDto>(cancellationToken: ct)
            ?? throw new InvalidOperationException("The copy was saved without script details. Refresh the tenant library.");
    }

    public async Task<ScriptDto?> GetAsync(ulong id, CancellationToken ct)
    {
        using var resp = await Api.GetAsync($"/api/v1/script-library/{id}", ct);
        await EnsureJsonAsync(resp);
        return await resp.Content.ReadFromJsonAsync<ScriptDto>(cancellationToken: ct);
    }

    public async Task<ulong> CreateAsync(CreateScriptRequest req, CancellationToken ct)
    {
        using var resp = await Api.PostAsJsonAsync("/api/v1/script-library", req, ct);
        await EnsureSuccessJsonOrNoContentAsync(resp);
        var result = await resp.Content.ReadFromJsonAsync<System.Text.Json.JsonElement>(cancellationToken: ct);
        return result.GetProperty("id").GetUInt64();
    }

    public async Task<long> UpdateAsync(ulong id, UpdateScriptRequest req, CancellationToken ct)
    {
        using var resp = await Api.PutAsJsonAsync($"/api/v1/script-library/{id}", req, ct);
        await EnsureSuccessJsonOrNoContentAsync(resp);
        var result = await resp.Content.ReadFromJsonAsync<System.Text.Json.JsonElement>(cancellationToken: ct);
        return result.GetProperty("sourceRevision").GetInt64();
    }

    public async Task DeleteAsync(ulong id, long expectedSourceRevision, CancellationToken ct)
    {
        using var resp = await Api.DeleteAsync($"/api/v1/script-library/{id}?expectedSourceRevision={expectedSourceRevision}", ct);
        await EnsureSuccessJsonOrNoContentAsync(resp);
    }

    private static async Task EnsureJsonAsync(HttpResponseMessage resp)
    {
        if (!resp.IsSuccessStatusCode)
            throw new InvalidOperationException($"API error {(int)resp.StatusCode} {resp.ReasonPhrase}");

        var ct = resp.Content.Headers.ContentType?.MediaType;
        if (ct is not null && !ct.Contains("json", StringComparison.OrdinalIgnoreCase))
        {
            var peek = await resp.Content.ReadAsStringAsync();
            throw new InvalidOperationException($"Unexpected content-type '{ct}'. First chars: '{peek.AsSpan(0, Math.Min(80, peek.Length))}'");
        }
    }

    private static async Task EnsureSuccessJsonOrNoContentAsync(HttpResponseMessage resp)
    {
        if (!resp.IsSuccessStatusCode)
        {
            var body = await resp.Content.ReadAsStringAsync();
            try
            {
                using var error = System.Text.Json.JsonDocument.Parse(body);
                if (error.RootElement.TryGetProperty("remediation", out var remediation) && remediation.ValueKind == System.Text.Json.JsonValueKind.String)
                    throw new InvalidOperationException(remediation.GetString());
            }
            catch (System.Text.Json.JsonException) { }
            throw new InvalidOperationException($"API error {(int)resp.StatusCode}: {body}");
        }
    }
}
