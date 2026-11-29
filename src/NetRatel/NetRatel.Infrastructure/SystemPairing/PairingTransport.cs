using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using Microsoft.IdentityModel.Tokens;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;
using NetRatel.Infrastructure.SystemPairing.Network;
using NetRatel.Shared.SystemPairing;
using NetRatel.Application.Events;
namespace NetRatel.Infrastructure.SystemPairing;

public sealed class PairingTransport(HttpClient http, ICorrelationContext? correlation = null)
{
    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    public static string Origin(string value)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length > 2048) throw new PairingException(422, "address-invalid", "Enter the other installation address.");
        value = value.Trim().TrimEnd('/');
        if (!value.Contains("://", StringComparison.Ordinal)) value = "https://" + value;
        if (value.Length > 2048 || !Uri.TryCreate(value, UriKind.Absolute, out var uri) || uri.AbsolutePath != "/" || value.Any(char.IsControl))
            throw new PairingException(422, "address-invalid", "Enter a DNS name or IP address with an optional port and HTTP or HTTPS scheme.");
        try { PairingEndpointPolicy.Validate(uri, "Address", true); }
        catch (ArgumentException error) { throw new PairingException(422, "address-blocked", error.Message); }
        return uri.GetLeftPart(UriPartial.Authority);
    }
    public async Task<PairingMetadata> DiscoverAsync(string address, string expectedProduct, CancellationToken ct)
    {
        var origin = Origin(address);
        var nonce = Base64UrlEncoder.Encode(RandomNumberGenerator.GetBytes(32));
        var proof = await SendAsync<PairingMetadataProof>(origin, HttpMethod.Get, "/metadata", null, null, null, ct, nonce);
        VerifyProof(proof, nonce, null);
        var metadata = proof.Metadata;
        ValidateMetadata(metadata, expectedProduct);
        var api = Origin(metadata.ApiOrigin);
        var verified = await SendAsync<PairingMetadataProof>(api, HttpMethod.Get, "/metadata", null, null, null, ct, nonce);
        VerifyProof(verified, nonce, metadata.SigningPublicKey);
        if (JsonSerializer.Serialize(metadata, Json) != JsonSerializer.Serialize(verified.Metadata, Json))
            throw new PairingException(422, "peer-origin-mismatch", "The Web and API addresses identify different installations.");
        if (origin != api && origin != Origin(metadata.WebOrigin))
        {
            var canonical = await SendAsync<PairingMetadataProof>(Origin(metadata.WebOrigin), HttpMethod.Get, "/metadata", null, null, null, ct, nonce);
            VerifyProof(canonical, nonce, metadata.SigningPublicKey);
            if (JsonSerializer.Serialize(canonical.Metadata, Json) != JsonSerializer.Serialize(metadata, Json))
                throw new PairingException(422, "peer-alias-unverified", "The entered address is not a verified alias of this installation.");
        }
        return metadata;
    }
    public static void VerifyProof(PairingMetadataProof proof, string nonce, string? pinnedKey)
    {
        try
        {
            if (proof?.Metadata is null || proof.Nonce != nonce || proof.Metadata.SigningPublicKey is not { Length: > 0 and <= 8192 } || proof.Signature is not { Length: > 0 and <= 8192 } || pinnedKey is not null && proof.Metadata.SigningPublicKey != pinnedKey) throw new CryptographicException();
            using var rsa = RSA.Create(); rsa.ImportSubjectPublicKeyInfo(Convert.FromBase64String(proof.Metadata.SigningPublicKey), out _);
            if (rsa.KeySize < 2048 || !rsa.VerifyData(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(proof.Metadata, Json) + ":" + nonce), Convert.FromBase64String(proof.Signature), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1)) throw new CryptographicException();
        }
        catch (Exception error) when (error is CryptographicException or FormatException or ArgumentException)
        { throw new PairingException(422, "peer-proof-invalid", "The API address could not prove this installation's identity."); }
    }
    public static void ValidateMetadata(PairingMetadata peer, string product)
    {
        if (peer is null || peer.Contract != PairingProtocol.Contract || peer.Product != product || !Guid.TryParseExact(peer.InstallationId, "D", out var id) || id == Guid.Empty || id.ToString("D") != peer.InstallationId || peer.Name is not { Length: > 0 and <= 128 } || peer.SigningPublicKey is not { Length: > 0 and <= 8192 })
            throw new PairingException(422, "peer-incompatible", "This address does not identify a compatible installation.");
        _ = Origin(peer.ApiOrigin); _ = Origin(peer.WebOrigin);
        if (product == "netratel" && (!Guid.TryParseExact(peer.ProducerInstanceId, "D", out var producer) || producer == Guid.Empty || producer.ToString("D") != peer.ProducerInstanceId || peer.ReceiverInstanceId is not null))
            throw new PairingException(422, "producer-unavailable", "The NetRatel installation has no valid persistent Flow producer identity.");
        if (product == "rateldesk" && (peer.ProducerInstanceId is not null || !Guid.TryParseExact(peer.ReceiverInstanceId, "D", out var receiver) || receiver == Guid.Empty || receiver.ToString("D") != peer.ReceiverInstanceId))
            throw new PairingException(422, "receiver-identity-unavailable", "The RatelDesk installation has no valid preserved incident receiver identity.");
    }
    public async Task<T> SendAsync<T>(string origin, HttpMethod method, string path, object? body,
        string? secret, string? localInstallationId, CancellationToken ct, string? nonce = null, string? callerSecretHash = null)
    {
        if (!path.StartsWith('/') || path.Contains('?') || path.Contains('#') || path.Contains("..", StringComparison.Ordinal)) throw new InvalidOperationException("fixed-pairing-route-required");
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct); deadline.CancelAfter(TimeSpan.FromSeconds(15));
        using var request = new HttpRequestMessage(method, Origin(origin) + PairingProtocol.Route + path);
        if (correlation is not null) request.Headers.Add("X-Correlation-Id", PairingReadinessDiagnostics.NewReference(correlation.GetOrCreate()));
        if (nonce is not null) request.Headers.Add("X-Pairing-Nonce", nonce);
        if (body is not null) request.Content = JsonContent.Create(body, options: Json);
        if (secret is not null) { request.Headers.Authorization = new("Pairing", secret); request.Headers.Add("X-Pairing-Peer", localInstallationId); request.Headers.Add("X-Pairing-Caller", callerSecretHash ?? throw new InvalidOperationException("pairing-caller-generation-required")); }
        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token);
        if (response.Content.Headers.ContentLength > 65536) throw new PairingException(502, "peer-response-too-large", "The peer returned an oversized response.");
        await using var stream = await response.Content.ReadAsStreamAsync(deadline.Token);
        using var buffer = new MemoryStream(); var bytes = new byte[4096]; int read;
        while ((read = await stream.ReadAsync(bytes, deadline.Token)) != 0)
        { if (buffer.Length + read > 65536) throw new PairingException(502, "peer-response-too-large", "The peer returned an oversized response."); await buffer.WriteAsync(bytes.AsMemory(0, read), deadline.Token); }
        var bodySecret = body switch { PairingSaveRequest save => save.Credential?.ClientSecret, PairingExchangeRequest exchange => exchange.InboundSecret, _ => null };
        var codeSecret = body is PairingExchangeRequest codeExchange ? codeExchange.Code : null;
        var sensitive = new[] { secret, bodySecret, codeSecret, codeSecret?.Trim().Replace("-", "", StringComparison.Ordinal).ToUpperInvariant() }.Where(x => !string.IsNullOrEmpty(x)).ToArray();
        bool SafeDiagnostic(PairingReadinessDiagnostic? diagnostic)
        {
            if (!PairingReadinessDiagnostics.IsValid(diagnostic)) return false;
            var serialized = JsonSerializer.Serialize(diagnostic, Json);
            return !sensitive.Any(value => serialized.Contains(value!, StringComparison.Ordinal)) && !ContainsPairingCode(serialized, codeSecret);
        }
        if (!response.IsSuccessStatusCode)
        {
            string? message = null; string? code = null; PairingReadinessDiagnostic? diagnostic = null;
            try
            {
                using var doc = JsonDocument.Parse(buffer.ToArray());
                if (doc.RootElement.TryGetProperty("message", out var item) && item.ValueKind == JsonValueKind.String) message = item.GetString();
                if (doc.RootElement.TryGetProperty("code", out item) && item.ValueKind == JsonValueKind.String) code = item.GetString();
                if (doc.RootElement.TryGetProperty("diagnostic", out item))
                {
                    try { diagnostic = item.Deserialize<PairingReadinessDiagnostic>(Json); } catch (JsonException) { }
                    if (!SafeDiagnostic(diagnostic)) diagnostic = null;
                }
            }
            catch (Exception error) when (error is JsonException or InvalidOperationException) { }
            if (code is not { Length: > 0 and <= 80 } || code.Any(x => !char.IsAsciiLetterOrDigit(x) && x is not '-' and not '_')) code = "peer-rejected";
            if (sensitive.Any(x => code.Contains(x!, StringComparison.Ordinal)) || ContainsPairingCode(code, codeSecret)) code = "peer-rejected";
            if (message is not { Length: > 0 and <= 1024 } || sensitive.Any(x => message.Contains(x!, StringComparison.Ordinal)) || ContainsPairingCode(message, codeSecret)) message = $"The peer rejected this operation (HTTP {(int)response.StatusCode}).";
            throw new PairingException((int)response.StatusCode, code,
                diagnostic is not null ? PairingReadinessDiagnostics.Describe(diagnostic) : message, diagnostic);
        }
        if (typeof(T) == typeof(bool)) return (T)(object)true;
        try
        {
            var parsed = JsonSerializer.Deserialize<T>(buffer.ToArray(), Json) ?? throw new JsonException();
            if (parsed is PairingDirectory directory && (directory.Tenants is null || directory.Customers is null || directory.Tenants.Length > 10000 || directory.Customers.Length > 10000 || directory.Tenants.Concat(directory.Customers).Any(x => x is null || x.Id is not { Length: > 0 and <= 128 } || x.Name is not { Length: > 0 and <= 256 }))) throw new JsonException();
            if (parsed is PairingTestResult test)
            {
                if (test.Message is not { Length: > 0 and <= 1024 }) throw new JsonException();
                var diagnostic = !test.Success && SafeDiagnostic(test.Diagnostic) ? test.Diagnostic : null;
                parsed = (T)(object)(test with { Diagnostic = diagnostic,
                    Message = diagnostic is not null ? PairingReadinessDiagnostics.Describe(diagnostic) : test.Message });
            }
            if (parsed is PairingSaveResponse saved && saved.Mapping is null) throw new JsonException();
            return parsed;
        }
        catch (JsonException) { throw new PairingException(502, "peer-response-invalid", "The peer returned an invalid pairing response."); }
    }
    private static bool ContainsPairingCode(string value, string? code)
    {
        if (code is not { Length: > 0 and <= 32 }) return false;
        var normalized = code.Trim().Replace("-", "", StringComparison.Ordinal).ToUpperInvariant();
        if (normalized.Length != 8 || normalized.Any(character => !char.IsAsciiLetterOrDigit(character))) return false;
        // Redemption accepts case changes and hyphens anywhere. Match the same
        // capability in peer diagnostics without changing ordinary secret comparison.
        var pattern = string.Join("-*", normalized.Select(character => Regex.Escape(character.ToString())));
        try
        {
            return Regex.IsMatch(value, pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking,
                TimeSpan.FromMilliseconds(100));
        }
        catch (RegexMatchTimeoutException) { return true; }
    }
    public async Task<string> TokenAsync(PairingMetadata peer, PairingBusinessCredential credential, string scope, CancellationToken ct) =>
        (await IssueTokenAsync(peer, credential, scope, ct)).Value;

    internal async Task<PairingAccessToken> IssueTokenAsync(PairingMetadata peer, PairingBusinessCredential credential, string scope, CancellationToken ct)
    {
        if (credential.TokenEndpoint != Origin(peer.ApiOrigin) + "/connect/token" || !ScopesAllowed(credential.Scopes, scope))
            throw new PairingException(403, "business-credential-mismatch", "The selected connection does not authorize this operation.");
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct); deadline.CancelAfter(TimeSpan.FromSeconds(15));
        using var request = new HttpRequestMessage(HttpMethod.Post, credential.TokenEndpoint)
        { Content = new FormUrlEncodedContent(new Dictionary<string, string> { ["grant_type"] = "client_credentials", ["client_id"] = credential.ClientId, ["client_secret"] = credential.ClientSecret, ["scope"] = scope }) };
        if (correlation is not null) request.Headers.Add("X-Correlation-Id", PairingReadinessDiagnostics.NewReference(correlation.GetOrCreate()));
        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token);
        if (!response.IsSuccessStatusCode) throw new PairingException((int)response.StatusCode, "business-access-rejected", $"The peer rejected the selected connection credential (HTTP {(int)response.StatusCode}).");
        await using var stream = await response.Content.ReadAsStreamAsync(deadline.Token);
        using var buffer = new MemoryStream(); var bytes = new byte[4096]; int read;
        while ((read = await stream.ReadAsync(bytes, deadline.Token)) != 0)
        { if (buffer.Length + read > 32768) throw new PairingException(502, "token-response-invalid", "The peer returned an oversized token response."); await buffer.WriteAsync(bytes.AsMemory(0, read), deadline.Token); }
        try
        {
            using var doc = JsonDocument.Parse(buffer.ToArray());
            if (!doc.RootElement.TryGetProperty("access_token", out var token) || token.ValueKind != JsonValueKind.String ||
                token.GetString() is not { Length: > 0 and <= 16384 } value) throw new JsonException();
            var lifetime = doc.RootElement.TryGetProperty("expires_in", out var expires) &&
                expires.ValueKind == JsonValueKind.Number && expires.TryGetInt32(out var seconds) ? seconds : 0;
            return new(value, lifetime);
        }
        catch (Exception error) when (error is JsonException or InvalidOperationException)
        { throw new PairingException(502, "token-response-invalid", "The peer did not return a usable scoped access token."); }
    }
    internal static bool ScopesAllowed(IReadOnlyCollection<string> granted, string requested)
    {
        var scopes = requested.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return scopes.Length is > 0 and <= 5 && scopes.Distinct(StringComparer.Ordinal).Count() == scopes.Length &&
            scopes.All(scope => granted.Contains(scope, StringComparer.Ordinal));
    }
    public async Task<int> PostBusinessStatusAsync(string apiOrigin, string path, object body, string bearer, string correlationId, CancellationToken ct)
    {
        if (path != "/api/v1/orchestration/provider/callback") throw new InvalidOperationException("fixed-callback-route-required");
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct); deadline.CancelAfter(TimeSpan.FromSeconds(15));
        using var request = new HttpRequestMessage(HttpMethod.Post, Origin(apiOrigin) + path) { Content = JsonContent.Create(body, options: Json) };
        request.Headers.Authorization = new("Bearer", bearer); request.Headers.Add("X-Correlation-Id", correlationId);
        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token);
        return (int)response.StatusCode;
    }

}

internal sealed class PairingAccessToken(string value, int lifetimeSeconds)
{
    public string Value { get; } = value;
    public int LifetimeSeconds { get; } = lifetimeSeconds;
}
