using System.IdentityModel.Tokens.Jwt;
using System.Net.Http.Headers;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.IdentityModel.JsonWebTokens;

namespace NetRatel.API.Security.Local;

/// <summary>Fills missing display claims from the configured issuer's UserInfo document.</summary>
internal sealed class OidcUserProfile(IHttpClientFactory clients) : IDisposable
{
    private const int MaximumResponseBytes = 16 * 1024;
    private static readonly string[] Claims = ["name", "preferred_username", "email", "given_name", "family_name"];
    private readonly MemoryCache _cache = new(new MemoryCacheOptions { SizeLimit = 512 });

    public async Task EnrichAsync(TokenValidatedContext context)
    {
        if (context.Principal?.Identity is not ClaimsIdentity identity ||
            identity.FindFirst("sub")?.Value is not { Length: > 0 and <= 512 } subject ||
            Claims.Take(3).All(name => identity.FindFirst(name) is { Value.Length: > 0 }))
            return;
        var encoded = context.SecurityToken switch
        {
            JsonWebToken token => token.EncodedToken,
            JwtSecurityToken token => token.RawData,
            _ => null
        };
        if (encoded is null) return;

        var key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(encoded)));
        if (!_cache.TryGetValue(key, out Claim[]? profile))
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(context.HttpContext.RequestAborted);
            timeout.CancelAfter(TimeSpan.FromSeconds(2));
            profile = await ReadAsync(context, encoded, subject, timeout.Token).ConfigureAwait(false);
            _cache.Set(key, profile, new MemoryCacheEntryOptions
            { Size = 1, AbsoluteExpirationRelativeToNow = profile.Length == 0 ? TimeSpan.FromMinutes(1) : TimeSpan.FromMinutes(5) });
        }

        foreach (var claim in profile ?? [])
            if (!identity.HasClaim(existing => existing.Type == claim.Type && !string.IsNullOrWhiteSpace(existing.Value)))
                identity.AddClaim(claim);
    }

    private async Task<Claim[]> ReadAsync(TokenValidatedContext context, string encoded, string subject, CancellationToken ct)
    {
        try
        {
            if (context.Options.ConfigurationManager is not { } manager) return [];
            var configuration = await manager.GetConfigurationAsync(ct).ConfigureAwait(false);
            if (!string.Equals(configuration.Issuer, context.SecurityToken.Issuer, StringComparison.Ordinal) ||
                !Uri.TryCreate(configuration.UserInfoEndpoint, UriKind.Absolute, out var endpoint) ||
                endpoint.Scheme != Uri.UriSchemeHttps || endpoint.UserInfo.Length != 0)
                return [];

            using var request = new HttpRequestMessage(HttpMethod.Get, endpoint);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", encoded);
            using var client = clients.CreateClient("oidc-profile");
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode) return [];
            await response.Content.LoadIntoBufferAsync(MaximumResponseBytes, ct).ConfigureAwait(false);
            using var json = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false),
                cancellationToken: ct).ConfigureAwait(false);
            return ReadClaims(json.RootElement, subject, configuration.Issuer);
        }
        catch (Exception error) when (error is HttpRequestException or JsonException or InvalidOperationException or OperationCanceledException)
        {
            return [];
        }
    }

    internal static Claim[] ReadClaims(JsonElement profile, string subject, string issuer)
    {
        if (profile.ValueKind != JsonValueKind.Object || !profile.TryGetProperty("sub", out var sub) ||
            sub.ValueKind != JsonValueKind.String || !string.Equals(subject, sub.GetString(), StringComparison.Ordinal))
            return [];

        var claims = new List<Claim>(Claims.Length);
        foreach (var type in Claims)
        {
            if (profile.TryGetProperty(type, out var claim) && claim.ValueKind == JsonValueKind.String &&
                claim.GetString()?.Trim() is { Length: > 0 and <= 320 } value && !value.Any(char.IsControl))
                claims.Add(new Claim(type, value, ClaimValueTypes.String, issuer));
        }
        return claims.ToArray();
    }

    public void Dispose() => _cache.Dispose();
}
