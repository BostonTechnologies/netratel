using System.Net;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.AspNetCore.Components;
using NetRatel.Shared.Contracts.ComputerUse;
using NetRatel.Shared.Contracts.RemoteSupport;

namespace NetRatel.Web.Services.RemoteSupport;

public sealed class RemoteSupportV3ApiService(IHttpClientFactory factory, NavigationManager navigation)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private readonly HttpClient _http = factory.CreateClient("OrchestratorApi");
    private readonly HttpClient _stream = factory.CreateClient("OrchestratorApiStreaming");

    public async Task<ComputerUseOperatorStatus> GetAutomationAsync(int tenant, Guid agent, CancellationToken ct)
    {
        using var response = await _http.GetAsync(AutomationPath(tenant, agent), ct);
        return await ReadAsync<ComputerUseOperatorStatus>(response, ct);
    }

    public async Task<bool> StopAutomationAsync(int tenant, Guid agent, Guid session, bool terminate, CancellationToken ct)
    {
        var path = $"{AutomationPath(tenant, agent)}/{session:D}/{(terminate ? "terminate" : "pause")}";
        using var response = await _http.PostAsJsonAsync(path, new { idempotencyKey = Guid.NewGuid().ToString("N") }, ct);
        var reply = await ReadAsync<AutomationReply>(response, ct);
        return reply.Result?.SessionId == session && reply.Result.Status == ComputerUseStatuses.Completed;
    }

    private sealed record AutomationReply(ComputerUseResult? Result);
    private static string AutomationPath(int tenant, Guid agent) =>
        $"/api/v2/agents/{tenant}/{agent:D}/computer-use/session";

    public async Task<RemoteSupportV3InventoryResponse> GetInventoryAsync(int tenant, Guid agent, CancellationToken ct)
    {
        using var request = ViewerRequest(HttpMethod.Get, $"{RemoteSupportV3Protocol.AgentPath(tenant, agent)}/inventory");
        using var response = await _http.SendAsync(request, ct);
        return await ReadAsync<RemoteSupportV3InventoryResponse>(response, ct);
    }

    public async Task<RemoteSupportV3SessionView> OpenAsync(int tenant, Guid agent,
        RemoteSupportV3OpenRequest request, CancellationToken ct)
    {
        using var response = await _http.PostAsJsonAsync($"{RemoteSupportV3Protocol.AgentPath(tenant, agent)}/sessions", request, ct);
        return await ReadAsync<RemoteSupportV3SessionView>(response, ct);
    }

    public async Task<RemoteSupportV3DesktopEnrollmentState> GetManagedEnrollmentAsync(int tenant, Guid agent, CancellationToken ct)
    {
        using var response = await _http.GetAsync(ManagedEnrollmentPath(tenant, agent), ct);
        return await ReadAsync<RemoteSupportV3DesktopEnrollmentState>(response, ct);
    }

    public async Task SaveManagedEnrollmentAsync(int tenant, Guid agent, RemoteSupportV3EnrollDesktopRequest request,
        CancellationToken ct)
    {
        using var response = await _http.PutAsJsonAsync(ManagedEnrollmentPath(tenant, agent), request, ct);
        await RequireSuccessAsync(response, ct);
    }

    public async Task RevokeManagedEnrollmentAsync(int tenant, Guid agent, Guid enrollment, CancellationToken ct)
    {
        using var response = await _http.DeleteAsync($"{ManagedEnrollmentPath(tenant, agent)}?expectedEnrollmentId={enrollment:D}", ct);
        await RequireSuccessAsync(response, ct);
    }

    private static string ManagedEnrollmentPath(int tenant, Guid agent) =>
        $"{RemoteSupportV3Protocol.AgentPath(tenant, agent)}/managed-desktop-enrollment";

    public async Task<RemoteSupportV3SessionView> GetSessionAsync(int tenant, Guid agent, Guid session, CancellationToken ct)
    {
        using var response = await _http.GetAsync(SessionPath(tenant, agent, session), ct);
        return await ReadAsync<RemoteSupportV3SessionView>(response, ct);
    }

    public const int HistoryPageSize = 25;

    public async Task<RemoteSupportV3HistoryEntry[]> GetHistoryAsync(int tenant, Guid agent, string? search,
        RemoteSupportV3HistoryEntry? before, CancellationToken ct)
    {
        var path = $"{RemoteSupportV3Protocol.AgentPath(tenant, agent)}/history?take={HistoryPageSize + 1}";
        if (!string.IsNullOrWhiteSpace(search)) path += $"&search={Uri.EscapeDataString(search.Trim())}";
        if (before is not null)
            path += $"&before={before.StartedAtUtc.UtcDateTime:O}&beforeId={before.Id:D}";
        using var response = await _http.GetAsync(path, ct);
        return await ReadAsync<RemoteSupportV3HistoryEntry[]>(response, ct);
    }

    public Task<RemoteSupportV3ViewerTicket> IssueTicketAsync(int tenant, Guid agent, Guid session, Guid instance, CancellationToken ct) =>
        IssueSessionTicketAsync(tenant, agent, session, instance, "viewer-ticket", ct);

    public Task<RemoteSupportV3ViewerTicket> IssueVoiceTicketAsync(int tenant, Guid agent, Guid session, Guid instance, CancellationToken ct) =>
        IssueSessionTicketAsync(tenant, agent, session, instance, "control-ticket?voice=1", ct);

    public Task<RemoteSupportV3ViewerTicket> IssueControlTicketAsync(int tenant, Guid agent, Guid session, Guid instance, CancellationToken ct) =>
        IssueSessionTicketAsync(tenant, agent, session, instance, "control-ticket", ct);

    private async Task<RemoteSupportV3ViewerTicket> IssueSessionTicketAsync(int tenant, Guid agent, Guid session, Guid instance,
        string endpoint, CancellationToken ct)
    {
        using var request = ViewerRequest(HttpMethod.Post, $"{SessionPath(tenant, agent, session)}/{endpoint}");
        request.Headers.Add("X-NetRatel-Viewer-Instance", instance.ToString("D"));
        using var response = await _http.SendAsync(request, ct);
        return await ReadAsync<RemoteSupportV3ViewerTicket>(response, ct);
    }

    public async IAsyncEnumerable<RemoteSupportV3SessionView> WatchAsync(int tenant, Guid agent, Guid session,
        [EnumeratorCancellation] CancellationToken ct)
    {
        using var response = await _stream.GetAsync($"{SessionPath(tenant, agent, session)}/events", HttpCompletionOption.ResponseHeadersRead, ct);
        await RequireSuccessAsync(response, ct);
        using var reader = new StreamReader(await response.Content.ReadAsStreamAsync(ct));
        while (await reader.ReadLineAsync(ct) is { } line)
        {
            if (line.StartsWith("data: ", StringComparison.Ordinal) &&
                JsonSerializer.Deserialize<RemoteSupportV3SessionView>(line.AsSpan(6), Json) is { } status)
                yield return status;
        }
    }

    public async Task StopAsync(int tenant, Guid agent, Guid session, CancellationToken ct)
    {
        using var response = await _http.PostAsync($"{SessionPath(tenant, agent, session)}/stop", null, ct);
        if (response.StatusCode != HttpStatusCode.NotFound) await RequireSuccessAsync(response, ct);
    }

    public static string SessionPath(int tenant, Guid agent, Guid session) =>
        $"{RemoteSupportV3Protocol.AgentPath(tenant, agent)}/sessions/{session:D}";

    private HttpRequestMessage ViewerRequest(HttpMethod method, string path)
    {
        var request = new HttpRequestMessage(method, path);
        request.Headers.Add("Origin", new Uri(navigation.BaseUri).GetLeftPart(UriPartial.Authority));
        return request;
    }

    private static async Task<T> ReadAsync<T>(HttpResponseMessage response, CancellationToken ct) where T : class
    {
        await RequireSuccessAsync(response, ct);
        return await response.Content.ReadFromJsonAsync<T>(cancellationToken: ct)
            ?? throw new RemoteSupportV3ApiException("invalid_response");
    }

    private static async Task RequireSuccessAsync(HttpResponseMessage response, CancellationToken ct)
    {
        if (response.IsSuccessStatusCode) return;
        if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            throw new RemoteSupportV3ApiException("operator_unauthorized");
        if (response.Content.Headers.ContentType?.MediaType is "application/problem+json" or "application/json")
        {
            var problem = await response.Content.ReadFromJsonAsync<JsonElement>(cancellationToken: ct);
            if (problem.TryGetProperty("code", out var code) && code.ValueKind == JsonValueKind.String)
                throw new RemoteSupportV3ApiException(code.GetString() ?? "connection_error");
        }

        throw new RemoteSupportV3ApiException(response.StatusCode == HttpStatusCode.NotFound
            ? "session_unavailable" : "connection_error");
    }
}

public sealed record RemoteSupportV3ViewerRecovery(int TenantId, Guid AgentId, Guid SessionId, Guid ViewerInstance, string HostLabel, string TenantLabel);

internal sealed class RemoteSupportV3ApiException(string code) : Exception("The Remote Support V3 request failed.")
{
    public string Code { get; } = code;
}
