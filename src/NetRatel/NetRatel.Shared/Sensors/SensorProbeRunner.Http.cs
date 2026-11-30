using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using NetRatel.Shared.Contracts.Sensors;

namespace NetRatel.Shared.Sensors;

public sealed partial class SensorProbeRunner
{
    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    private async Task<SensorProbeResult> ProbeHttpAsync(HttpSensorTarget target, SensorAddressPolicy policy,
        SensorTargetApproval approval, string? secret, Func<CancellationToken, Task<bool>> isCurrent, long started,
        CancellationToken ct)
    {
        var uri = SensorValidation.ParseHttpUrl(target.Url);
        var origin = SensorValidation.HttpEndpoint(uri);
        for (var hop = 0; hop <= 2; hop++)
        {
            await RequireCurrentAsync(origin, policy, isCurrent, ct).ConfigureAwait(false);
            var connectionOpened = 0;
            using var client = new HttpClient(new SocketsHttpHandler
            {
                UseProxy = false,
                UseCookies = false,
                AllowAutoRedirect = false,
                AutomaticDecompression = DecompressionMethods.None,
                MaxResponseHeadersLength = 16,
                MaxResponseDrainSize = 0,
                SslOptions = { CertificateChainPolicy = CertificatePolicy() },
                ConnectCallback = async (context, token) =>
                {
                    if (SensorValidation.NormalizeHost(context.DnsEndPoint.Host) != origin.Host ||
                        context.DnsEndPoint.Port != origin.Port || Interlocked.Exchange(ref connectionOpened, 1) != 0)
                        throw new SensorProbeException(Unknown(SensorFailure.PolicyDenied));
                    return (await ConnectAsync(origin, policy, isCurrent, token).ConfigureAwait(false)).Stream;
                }
            }) { Timeout = Timeout.InfiniteTimeSpan };
            using var request = HttpRequest(target, uri, approval, secret);
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            var status = (int)response.StatusCode;
            var elapsed = Elapsed(started);
            var measurements = elapsed with { HttpStatus = status, HeadersMilliseconds = elapsed.TotalMilliseconds };
            if (status is >= 300 and < 400 && response.Headers.Location is { } location)
            {
                if (!target.AllowSameOriginRedirects || hop == 2 || !TryRedirect(uri, location, origin, out uri))
                    return Down(SensorFailure.RedirectDenied, measurements);
                continue;
            }

            return await ReadHttpResultAsync(target, response, measurements, started, ct).ConfigureAwait(false);
        }
        throw new InvalidOperationException("sensor_redirect_limit");
    }

    private static HttpRequestMessage HttpRequest(HttpSensorTarget target, Uri uri, SensorTargetApproval approval, string? secret)
    {
        var method = target.Method switch
        {
            SensorHttpMethod.Head => HttpMethod.Head,
            SensorHttpMethod.Post => HttpMethod.Post,
            _ => HttpMethod.Get
        };
        var request = new HttpRequestMessage(method, uri)
        {
            Version = HttpVersion.Version11,
            VersionPolicy = HttpVersionPolicy.RequestVersionExact
        };
        try
        {
            if (target.Authentication is { } authentication &&
                SensorTargetPolicy.AllowsCredential(approval, authentication, uri.AbsolutePath))
                ApplyAuthentication(request, authentication, secret);
            foreach (var header in target.Headers) request.Headers.TryAddWithoutValidation(header.Name, header.Value);
            if (method == HttpMethod.Post)
            {
                request.Content = new ByteArrayContent(Encoding.UTF8.GetBytes(target.Payload ?? ""));
                if (target.ContentType is { } contentType) request.Content.Headers.ContentType = MediaTypeHeaderValue.Parse(contentType);
            }
            return request;
        }
        catch
        {
            request.Dispose();
            throw;
        }
    }

    private static void ApplyAuthentication(HttpRequestMessage request, SensorHttpAuthentication authentication, string? secret)
    {
        if (!SensorValidation.ValidText(secret, 2048))
            throw new SensorProbeException(Unknown(SensorFailure.CredentialUnavailable));
        switch (authentication.Kind)
        {
            case SensorHttpAuthenticationKind.Basic:
                request.Headers.Authorization = new("Basic",
                    Convert.ToBase64String(Encoding.UTF8.GetBytes(authentication.Username + ":" + secret)));
                break;
            case SensorHttpAuthenticationKind.Bearer:
                request.Headers.Authorization = new("Bearer", secret);
                break;
            case SensorHttpAuthenticationKind.Header:
                request.Headers.TryAddWithoutValidation(authentication.HeaderName!, secret);
                break;
        }
    }

    private static bool TryRedirect(Uri current, Uri candidate, SensorEndpoint origin, out Uri redirect)
    {
        redirect = current;
        if (!Uri.TryCreate(current, candidate, out var destination)) return false;
        try
        {
            var checkedUri = SensorValidation.ParseHttpUrl(destination.AbsoluteUri);
            if (SensorValidation.HttpEndpoint(checkedUri) != origin) return false;
            redirect = checkedUri;
            return true;
        }
        catch (SensorValidationException) { return false; }
    }

    private async Task<SensorProbeResult> ReadHttpResultAsync(HttpSensorTarget target, HttpResponseMessage response,
        SensorMeasurements headers, long started, CancellationToken ct)
    {
        var buffer = new byte[SensorLimits.MaximumResponseBytes + 1];
        await using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        var bytes = await stream.ReadAtLeastAsync(buffer, buffer.Length, false, ct)
            .ConfigureAwait(false);
        var truncated = bytes > SensorLimits.MaximumResponseBytes;
        var measurements = headers with
        {
            TotalMilliseconds = Elapsed(started).TotalMilliseconds,
            ResponseBytes = Math.Min(bytes, SensorLimits.MaximumResponseBytes),
            ResponseTruncated = truncated
        };
        var status = (int)response.StatusCode;
        if (status < target.MinimumStatus || status > target.MaximumStatus)
            return Down(SensorFailure.UnexpectedStatus, measurements);
        if (target.Assertion is not { } assertion) return Up(measurements);
        if (truncated) return Down(SensorFailure.ResponseLimitExceeded, measurements);
        return response.Content.Headers.ContentEncoding.Count == 0 && MatchesAssertion(buffer.AsMemory(0, bytes), assertion)
            ? Up(measurements) : Down(SensorFailure.AssertionFailed, measurements);
    }

    private static bool MatchesAssertion(ReadOnlyMemory<byte> content, SensorHttpAssertion assertion)
    {
        try
        {
            if (assertion.Kind == SensorAssertionKind.JsonScalarEquals)
            {
                using var doc = JsonDocument.Parse(content, new JsonDocumentOptions { MaxDepth = 16 });
                return TryReadJsonScalar(doc.RootElement, assertion.JsonPointer!, out var value) &&
                    StringComparer.Ordinal.Equals(value, assertion.Expected);
            }
            var text = StrictUtf8.GetString(content.Span);
            return assertion.Kind == SensorAssertionKind.TextContains
                ? text.Contains(assertion.Expected, StringComparison.Ordinal)
                : StringComparer.Ordinal.Equals(text, assertion.Expected);
        }
        catch (JsonException) { return false; }
        catch (DecoderFallbackException) { return false; }
    }

    private static bool TryReadJsonScalar(JsonElement value, string pointer, out string? scalar)
    {
        scalar = null;
        if (pointer.Length != 0)
        {
            foreach (var token in pointer.Split('/').Skip(1))
            {
                var name = token.Replace("~1", "/", StringComparison.Ordinal).Replace("~0", "~", StringComparison.Ordinal);
                if (value.ValueKind == JsonValueKind.Object && value.TryGetProperty(name, out var child))
                    value = child;
                else if (value.ValueKind == JsonValueKind.Array && int.TryParse(name, NumberStyles.None,
                    CultureInfo.InvariantCulture, out var index) && index >= 0 && index < value.GetArrayLength())
                    value = value[index];
                else return false;
            }
        }
        scalar = value.ValueKind switch
        {
            JsonValueKind.String => value.GetString(),
            JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False or JsonValueKind.Null => value.GetRawText(),
            _ => null
        };
        return scalar is not null;
    }
}
