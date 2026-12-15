using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;
using NetRatel.Shared.SystemPairing;

namespace NetRatel.Web.Services.Pairing;

public interface IPairingApiClient
{
    Task<PairingActivity> ActivityAsync(CancellationToken ct) => Task.FromResult(new PairingActivity([], []));
    Task<PairingConnectionDto> ResumeAsync(Guid id, CancellationToken ct) => throw new NotSupportedException();
    Task<PairingConnectionDto[]> ListAsync(CancellationToken ct = default);
    Task<PairingCodeResponse> GenerateCodeAsync(CancellationToken ct = default);
    Task<PairingConnectionDto> ConnectAsync(PairingConnectRequest request, CancellationToken ct = default);
    Task<PairingDirectories> DirectoryAsync(string pairId, CancellationToken ct = default);
    Task<PairingConnectionDto> SaveAsync(PairingMapping mapping, CancellationToken ct = default);
    Task<PairingTestResult> TestAsync(PairingConnectionDto connection, CancellationToken ct = default);
    Task DeleteAsync(PairingConnectionDto connection, CancellationToken ct = default);
    Task<PairedJobRunAsReview> GetJobRunAsAsync(Guid mappingId, ulong jobId, CancellationToken ct = default)
        => throw new NotSupportedException();
    Task<PairedJobRunAsReview> ApproveJobRunAsAsync(Guid mappingId, ulong jobId, string digest, CancellationToken ct = default)
        => throw new NotSupportedException();
    Task RevokeJobRunAsAsync(Guid mappingId, ulong jobId, Guid approvalId, CancellationToken ct = default)
        => throw new NotSupportedException();
}

/// <summary>Human authenticated administration. Secrets stay in the backend and writes are never replayed by HTTP middleware.</summary>
public sealed class PairingApiClient(IHttpClientFactory clients) : IPairingApiClient
{
    private const string Root = PairingProtocol.AdminRoute;
    private const int ResponseLimit = 131072;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public Task<PairingActivity> ActivityAsync(CancellationToken ct) =>
        SendAsync<PairingActivity>(HttpMethod.Get, Root + "/activity", null, ct);
    public async Task<PairingConnectionDto> ResumeAsync(Guid id, CancellationToken ct) =>
        NormalizeConnection(await SendAsync<PairingConnectionDto>(HttpMethod.Post, Root + $"/operations/{id:D}/resume", null, ct));
    public async Task<PairingConnectionDto[]> ListAsync(CancellationToken ct = default) =>
        (await SendAsync<PairingConnectionDto[]>(HttpMethod.Get, Root, null, ct)).Select(NormalizeConnection).ToArray();
    public Task<PairingCodeResponse> GenerateCodeAsync(CancellationToken ct = default) =>
        SendAsync<PairingCodeResponse>(HttpMethod.Post, Root + "/code", new { }, ct);
    public async Task<PairingConnectionDto> ConnectAsync(PairingConnectRequest request, CancellationToken ct = default) =>
        NormalizeConnection(await SendAsync<PairingConnectionDto>(HttpMethod.Post, Root + "/pair", request, ct));
    public Task<PairingDirectories> DirectoryAsync(string pairId, CancellationToken ct = default) =>
        SendAsync<PairingDirectories>(HttpMethod.Get, PairPath(pairId) + "/directory", null, ct);
    public async Task<PairingConnectionDto> SaveAsync(PairingMapping mapping, CancellationToken ct = default) =>
        NormalizeConnection(await SendAsync<PairingConnectionDto>(HttpMethod.Put, PairPath(mapping.PairId) + $"/mappings/{mapping.Id:D}", mapping, ct));
    public async Task<PairingTestResult> TestAsync(PairingConnectionDto connection, CancellationToken ct = default) =>
        NormalizeTest(await SendAsync<PairingTestResult>(HttpMethod.Post, MappingPath(connection), new { }, ct, "/test"));

    public Task<PairedJobRunAsReview> GetJobRunAsAsync(Guid mappingId, ulong jobId, CancellationToken ct = default) =>
        SendAsync<PairedJobRunAsReview>(HttpMethod.Get, JobRunAsPath(mappingId, jobId), null, ct);

    public Task<PairedJobRunAsReview> ApproveJobRunAsAsync(Guid mappingId, ulong jobId, string digest, CancellationToken ct = default) =>
        SendAsync<PairedJobRunAsReview>(HttpMethod.Put, JobRunAsPath(mappingId, jobId), new ApprovePairedJobRunAsRequest(digest), ct);

    public async Task RevokeJobRunAsAsync(Guid mappingId, ulong jobId, Guid approvalId, CancellationToken ct = default)
    {
        using var api = clients.CreateClient("PairingApi");
        using var budget = Budget(ct);
        using var response = await api.DeleteAsync(JobRunAsPath(mappingId, jobId) + $"/{approvalId:D}", budget.Token);
        await CheckAsync(response, budget.Token);
    }

    private static string JobRunAsPath(Guid mappingId, ulong jobId) => $"{Root}/mappings/{mappingId:D}/jobs/{jobId}/run-as";

    private static PairingConnectionDto NormalizeConnection(PairingConnectionDto connection) =>
        connection.LastTest is { } result ? connection with { LastTest = NormalizeTest(result) } : connection;

    private static PairingTestResult NormalizeTest(PairingTestResult result)
    {
        if (result.Success)
            return result with { Message = "Authenticated access and the saved tenant mapping/capabilities are current.", Diagnostic = null };
        if (PairingReadinessDiagnostics.IsValid(result.Diagnostic))
            return result with { Message = $"{PairingReadinessDiagnostics.Describe(result.Diagnostic!)} Reference: {result.Diagnostic!.Reference}." };
        return result with
        {
            Message = "Authenticated access or the saved mapping/capabilities could not be verified. Review the selected resources and current permissions, then retry Test connection.",
            Diagnostic = null
        };
    }

    public async Task DeleteAsync(PairingConnectionDto connection, CancellationToken ct = default)
    {
        using var api = clients.CreateClient("PairingApi");
        using var budget = Budget(ct);
        using var request = new HttpRequestMessage(HttpMethod.Delete,
            connection.Mapping is null ? PairPath(connection.PairId) : MappingPath(connection));
        using var response = await api.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, budget.Token);
        if (response.StatusCode != HttpStatusCode.NotFound) await CheckAsync(response, budget.Token);
    }

    private async Task<T> SendAsync<T>(HttpMethod method, string path, object? body, CancellationToken ct, string suffix = "")
    {
        using var api = clients.CreateClient("PairingApi");
        using var budget = Budget(ct);
        using var request = new HttpRequestMessage(method, path + suffix);
        if (body is not null) request.Content = JsonContent.Create(body, body.GetType(), options: Json);
        using var response = await api.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, budget.Token);
        await CheckAsync(response, budget.Token);
        return await ReadAsync<T>(response, budget.Token);
    }

    private static string PairPath(string pairId) => Root + "/" + Uri.EscapeDataString(pairId);
    private static string MappingPath(PairingConnectionDto connection) => connection.Mapping is { } mapping
        ? PairPath(connection.PairId) + $"/mappings/{mapping.Id:D}"
        : throw new PairingApiException("mapping-required", "Save the tenant mapping before testing this connection.");
    private static CancellationTokenSource Budget(CancellationToken ct)
    {
        var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        budget.CancelAfter(TimeSpan.FromSeconds(45));
        return budget;
    }

    private static async Task CheckAsync(HttpResponseMessage response, CancellationToken ct)
    {
        if (response.IsSuccessStatusCode) return;
        string? code = null, reference = null, guidance = null;
        PairingReadinessDiagnostic? diagnostic = null;
        try
        {
            using var problem = await ReadAsync<JsonDocument>(response, ct);
            if (problem.RootElement.ValueKind == JsonValueKind.Object)
            {
                string? Field(string name) => problem.RootElement.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
                code = Field("code");
                if (problem.RootElement.TryGetProperty("hop", out var hop) && hop.ValueKind == JsonValueKind.Object)
                    guidance = HopGuidance(hop.Deserialize<PairingHop>(Json));
                reference = Field("correlationId") ?? Field("traceId");
                if (code is null && problem.RootElement.TryGetProperty("extensions", out var extensions) && extensions.ValueKind == JsonValueKind.Object &&
                    extensions.TryGetProperty("code", out var extensionCode) && extensionCode.ValueKind == JsonValueKind.String)
                    code = extensionCode.GetString();
                if (problem.RootElement.TryGetProperty("diagnostic", out var evidence) && evidence.ValueKind == JsonValueKind.Object)
                {
                    var candidate = evidence.Deserialize<PairingReadinessDiagnostic>(Json);
                    if (PairingReadinessDiagnostics.IsValid(candidate)) diagnostic = candidate;
                }
            }
        }
        catch (Exception e) when (e is JsonException or InvalidDataException)
        {
            // Use the bounded local code/status mapping if optional diagnostics cannot be parsed.
            guidance = null;
            diagnostic = null;
        }
        // A readiness diagnostic never turns a bare or unknown local 401 into a peer failure.
        var useDiagnostic = diagnostic is not null && (response.StatusCode != HttpStatusCode.Unauthorized ||
            PairingReadinessDiagnostics.IsAllowedReason(code?.Replace('_', '-')));
        throw new PairingApiException(code ?? $"http-{(int)response.StatusCode}",
            useDiagnostic ? PairingReadinessDiagnostics.Describe(diagnostic!) : guidance ?? FailureText(code, response.StatusCode),
            useDiagnostic ? diagnostic!.Reference : reference);
    }

    private static string? HopGuidance(PairingHop? hop)
    {
        var text = hop?.Stage switch
        {
            "discovery-entered" => "Discovery at the entered address failed. No exchange was sent on this try. Check the address and retry.",
            "discovery-api" => "Discovery at the advertised API failed. No exchange was sent on this try. Check API reachability and retry.",
            "discovery-web" => "Discovery at the signed Web address failed. Check Web reachability before retrying.",
            "exchange" when hop.Reason == "code-rejected" => "The peer rejected this pairing code. Check existing connections and use a fresh code.",
            "exchange" when hop.PeerStage is "reverse-entered" or "reverse-api" or "reverse-web" &&
                Guid.TryParseExact(hop.PeerReference, "N", out var reference) =>
                $"Peer discovery failed ({hop.PeerStage}). Check the return path and resume this operation. Peer reference {reference:N}.",
            "exchange" when hop.Reason == "peer-rejected" => "The peer rejected the exchange. Check permissions and peer configuration before retrying.",
            "exchange" => "The exchange outcome is unknown. Close this dialog and resume the same operation under Pairing activity.",
            "local-finalization" => "The peer accepted pairing. Check local storage and resume the same operation under Pairing activity.",
            _ => null
        };
        return text is not null && hop?.Reason is "dns" or "connect" or "tls" or "response-headers" or "response-body" or "proof-validation"
            ? $"{text} ({hop.Reason})" : text;
    }

    // Both products use finite error codes. Only recognized aliases override the
    // HTTP fallback; an unknown or bare 401 still requires interactive sign-in.
    private static string FailureText(string? code, HttpStatusCode status) => code?.Replace('_', '-') switch
    {
        "run-as-approval-denied" => "A tenant administrator with integration, jobs, Run as and secret-use permissions must approve saved accounts.",
        "run-as-review-changed" => "The approval scope changed. Review the current job and accounts again.",
        "required-shell-unavailable" => "An execution engine required by this job is unavailable on a target. Review the job steps and targets.",
        "invalid-code" or "pairing-code-invalid" or "pairing-code-rejected" or "pairing-code-used" or "code-expired" => "The pairing code is invalid, expired, replaced or already used. Generate a new code on the other system.",
        "invalid-address" or "address-invalid" or "invalid-origin" => "Enter a valid HTTP or HTTPS system address, including its port when needed.",
        "destination-blocked" or "unsafe-address" or "target-blocked" or "address-blocked" or "blocked-address" => "The address resolves to a blocked destination. Use the intended NetRatel or RatelDesk system address.",
        "metadata-mismatch" or "identity-mismatch" or "invalid-peer" or "peer-identity-mismatch" or "peer-origin-mismatch" or "peer-alias-unverified" or "peer-proof-invalid" or "peer-identity-unproven" or "caller-proof-invalid" or "caller-identity-mismatch" or "caller-identity-unproven" or "wrong-business-origin" or "wrong-business-route" => "The system identity could not be verified. Check the address and its Web/API configuration.",
        "peer-incompatible" or "incompatible-peer" or "same-installation" or "wrong-product" => "Enter the other product's compatible installation address. NetRatel must pair with RatelDesk.",
        "peer-identity-changed" => "The other system's signing identity changed. Restore its original protected signing keys before pairing again.",
        "public-address-unavailable" => "Configure this installation's public Web and API addresses before pairing.",
        "producer-unavailable" or "producer-identity-drift" or "invalid-producer" => "Restore the installation's preserved Flow producer identity before pairing.",
        "invalid-receiver" or "receiver-identity-unavailable" => "Restore the other system's preserved incident receiver identity before pairing.",
        "installation-identity-invalid" or "installation-identity-drift" => "Restore this installation's immutable installation identity before pairing.",
        "connection-storage-unavailable" => "The saved connection or protected credentials could not be read. Check shared storage and Data Protection keys.",
        "operation-required" or "exchange-invalid" or "pairing-retry-unavailable" or "invalid-pairing-request" or "pairing-operation-changed" or "operation-changed" => "This pairing operation can no longer be retried. Generate a fresh code on the other system and start Create Connection again.",
        "exchange-response-invalid" or "peer-response-invalid" or "peer-response-too-large" or "invalid-exchange" or "invalid-response" or "invalid-directory" or "mapping-mismatch" or "invalid-business-credential" or "unexpected-credential" => "The other system returned an invalid response. Check both systems run compatible pairing releases and retry this operation.",
        "pair-incomplete" or "pairing-incomplete" or "connection-incomplete" or "connection-required" => "Pairing has not completed. Retry Pair & connect with the same address and code before choosing the mapping.",
        "pairing-authentication-required" or "pairing-revoked" or "invalid-pairing-auth" or "pairing-generation-changed" => "System pairing access has been revoked. Generate a fresh code and pair the systems again.",
        "administrator-required" or "integration-management-required" or "human-administrator-required" => "Sign in with a current administrator account permitted to manage integrations.",
        "administrator-unavailable" or "owner-unavailable" or "setup-authority-removed" => "The administrator who authorized this pairing is no longer authorized. Pair again with a current authorized administrator.",
        "automation-catalog-unavailable" => "Run automation needs current job definitions with active agents owned by the selected NetRatel tenant. Add the required jobs or leave Run automation disabled.",
        "tls-failed" => "The remote certificate could not be verified. Correct the certificate or use its valid DNS name.",
        "mapping-required" or "connection-selection-required" => "Save the tenant mapping before testing this connection.",
        "invalid-mapping" or "mapping-invalid" or "invalid-configuration" or "unexpected-customer" => "Choose an authorized NetRatel tenant and RatelDesk organization, a customer for incidents, a name and at least one capability.",
        "customer-required" or "invalid-customer" or "customer-not-authorized" => "Choose an authorized RatelDesk customer belonging to the selected organization.",
        "mapping-conflict" or "revision-conflict" or "mapping-changed" or "mapping-revision-changed" or "save-operation-changed" or "wrong-mapping" or "wrong-pair" => "This connection changed. Reopen its current configuration before saving your changes.",
        "mapping-deleted" or "pair-deleted" or "pairing-deleted" or "pair-not-found" or "connection-not-found" or "pair-unavailable" or "pairing-unavailable" or "connection-deleted" or "connection-revoked" or "mapping-unavailable" => "This connection was removed. Refresh the list before proceeding.",
        "authority-changed" or "access-denied" or "not-authorized" or "mapping-not-authorized" or "organization-not-authorized" or "tenant-not-authorized" or "business-access-unavailable" => "Your current access no longer permits this operation. Review the selected tenant, organization and customer with an administrator.",
        "invalid-saved-state" => "The saved connection is invalid. Delete this connection and pair again with a fresh code.",
        "business-validation-failed" => "Saved connection access could not be verified. Review the selected resources and permissions, then retry Save.",
        "receiver-readiness-unverified" => "Receiver readiness could not be verified. Check the server reference, then retry this same connection.",
        "peer-unavailable" or "peer-unreachable" or "connection-unavailable" => "The other system could not be reached. Check its address, availability and certificate, then retry this operation.",
        "peer-timeout" or "peer-response-lost" or "peer-response-interrupted" => "The other system's response did not complete. Retry this same operation to recover its recorded result.",
        _ => status switch
        {
            HttpStatusCode.BadRequest => "The request was rejected. Review the address, code or selected configuration and try again.",
            HttpStatusCode.Unauthorized => "Your sign-in is no longer valid. Sign in again to continue.",
            HttpStatusCode.Forbidden => "Your current access does not permit this operation. Ask an administrator to review the selected resources.",
            HttpStatusCode.TooManyRequests => "Too many pairing requests. Wait a moment and try again.",
            HttpStatusCode.NotFound => "This connection or selected resource is no longer available. Refresh its current configuration.",
            HttpStatusCode.Conflict => "This connection changed while the request was running. Reopen its current configuration and retry.",
            HttpStatusCode.BadGateway or HttpStatusCode.ServiceUnavailable or HttpStatusCode.GatewayTimeout => "The other system could not complete the request. Check its availability and retry this operation.",
            _ => $"The operation failed (HTTP {(int)status}). Your connection and draft remain available."
        }
    };

    private static async Task<T> ReadAsync<T>(HttpResponseMessage response, CancellationToken ct)
    {
        if (response.Content.Headers.ContentLength > ResponseLimit) throw new InvalidDataException("Pairing response exceeded its size limit.");
        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        var bytes = new byte[ResponseLimit + 1];
        var length = 0;
        while (length < bytes.Length)
        {
            var count = await stream.ReadAsync(bytes.AsMemory(length), ct);
            if (count == 0) break;
            length += count;
        }
        if (length > ResponseLimit) throw new InvalidDataException("Pairing response exceeded its size limit.");
        return JsonSerializer.Deserialize<T>(bytes.AsSpan(0, length), Json) ?? throw new JsonException("Pairing returned an empty response.");
    }
}

public sealed class PairingApiException(string code, string message, string? reference = null) : Exception(message)
{
    public string Code { get; } = Regex.IsMatch(code, "^[A-Za-z0-9_-]{1,80}$") ? code : "request-failed";
    public string Reference { get; } = reference is not null && Regex.IsMatch(reference, "^[A-Za-z0-9_.:-]{1,100}$")
        ? reference : Guid.NewGuid().ToString("N");
}
