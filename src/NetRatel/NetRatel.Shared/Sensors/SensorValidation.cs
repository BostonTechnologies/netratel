using System.Collections.Immutable;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text;
using NetRatel.Shared.Contracts.Secrets;
using NetRatel.Shared.Contracts.Sensors;

namespace NetRatel.Shared.Sensors;

public sealed class SensorValidationException(string code) : ArgumentException(code)
{
    public string Code { get; } = code;
    public Contracts.Flows.FlowValidationIssueDto? FlowIssue { get; init; }
}

public readonly record struct SensorEndpoint(SensorKind Kind, SensorProtocol Protocol, string Host, int Port)
{
    public string Label
    {
        get
        {
            var host = Host.Contains(':') ? $"[{Host}]" : Host;
            return Port == 0 ? $"{Protocol.ToString().ToLowerInvariant()}://{host}" :
                $"{Protocol.ToString().ToLowerInvariant()}://{host}:{Port}";
        }
    }
}

public static class SensorValidation
{
    public static readonly Guid DefaultConditionId = new("d00a361f-8514-4043-814f-ea07463bc853");
    private static readonly HashSet<string> ReservedHeaders = new(StringComparer.OrdinalIgnoreCase)
    {
        "Authorization", "Proxy-Authorization", "Cookie", "Set-Cookie", "Host", "Forwarded", "Connection",
        "Transfer-Encoding", "Upgrade", "Expect", "TE", "Trailer", "Keep-Alive", "Content-Length", "Content-Type",
        "Accept-Encoding", "Proxy-Connection", "X-HTTP-Method", "X-HTTP-Method-Override", "X-Method-Override",
        "X-Original-URL", "X-Rewrite-URL", "X-Real-IP"
    };

    public static SensorSettings Normalize(SensorSettings settings)
    {
        if (settings is null || !ValidText(settings.Name, 128) ||
            settings.Description is not null && !ValidText(settings.Description, 512))
            throw new SensorValidationException("sensor_invalid_name_or_description");
        RequireSource(settings.Source);
        var endpoint = Endpoint(settings.Target);
        if (settings.PollIntervalSeconds is < SensorLimits.MinimumIntervalSeconds or > SensorLimits.MaximumIntervalSeconds ||
            settings.TimeoutSeconds is < 1 or > SensorLimits.MaximumTimeoutSeconds ||
            settings.TimeoutSeconds >= settings.PollIntervalSeconds ||
            settings.FreshnessSeconds is { } freshness &&
                (freshness <= settings.TimeoutSeconds || freshness > 2 * SensorLimits.MaximumIntervalSeconds))
            throw new SensorValidationException("sensor_invalid_cadence");

        var tags = settings.Tags.IsDefault ? [] : settings.Tags;
        if (tags.Length > 10 || tags.Any(tag => !ValidText(tag, 40)))
            throw new SensorValidationException("sensor_invalid_tags");
        var conditions = settings.Conditions.IsDefault
            ? [new(DefaultConditionId, "Availability")] : settings.Conditions;
        if (conditions.Length > 8 || conditions.Any(condition => !ValidCondition(condition, endpoint.Kind)) ||
            conditions.DistinctBy(condition => condition.ConditionId).Count() != conditions.Length)
            throw new SensorValidationException("sensor_invalid_conditions");

        return settings with
        {
            Name = settings.Name.Trim(),
            Description = settings.Description?.Trim(),
            Target = NormalizeTarget(settings.Target, endpoint),
            Tags = tags.Select(tag => tag.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).ToImmutableArray(),
            Conditions = conditions.Select(condition => condition with { Name = condition.Name.Trim() }).ToImmutableArray()
        };
    }

    public static void RequireSource(SensorSource source)
    {
        if (source is not { Kind: SensorSourceKind.Server, AgentId: null } &&
            !(source is { Kind: SensorSourceKind.Client, AgentId: { } agentId } && agentId != Guid.Empty))
            throw new SensorValidationException("sensor_invalid_execution_source");
    }

    public static SensorEndpoint Endpoint(SensorTarget target) => target switch
    {
        HttpSensorTarget http => HttpEndpoint(ParseHttpUrl(http.Url)),
        TcpSensorTarget tcp => new(SensorKind.Tcp, SensorProtocol.Tcp, NormalizeHost(tcp.Host), RequirePort(tcp.Port)),
        DnsSensorTarget dns => new(SensorKind.Dns, SensorProtocol.Dns, NormalizeHost(dns.Host, allowLiteral: false), 53),
        IcmpSensorTarget icmp => new(SensorKind.Icmp, SensorProtocol.Icmp, NormalizeHost(icmp.Host), 0),
        TlsSensorTarget tls => new(SensorKind.Tls, SensorProtocol.Tls, NormalizeHost(tls.Host), RequirePort(tls.Port)),
        _ => throw new SensorValidationException("sensor_invalid_target")
    };

    public static Uri ParseHttpUrl(string url)
    {
        if (url is not { Length: > 0 and <= 2048 } || url != url.Trim() || url.Any(char.IsControl) ||
            url.IndexOfAny(['\\', '?', '#']) >= 0 || !url.Contains("://", StringComparison.Ordinal) ||
            !Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https") ||
            uri.UserInfo.Length != 0 || uri.Host.Length == 0 || uri.HostNameType == UriHostNameType.Unknown)
            throw new SensorValidationException("sensor_invalid_http_url");
        var authorityEnd = url.IndexOf('/', url.IndexOf("://", StringComparison.Ordinal) + 3);
        var authority = authorityEnd < 0 ? url.AsSpan() : url.AsSpan(0, authorityEnd);
        if (authority.Contains('%') || authority.Contains('@'))
            throw new SensorValidationException("sensor_invalid_http_url");
        return uri;
    }

    public static SensorEndpoint HttpEndpoint(Uri uri) => new(SensorKind.Http,
        uri.Scheme == "https" ? SensorProtocol.Https : SensorProtocol.Http,
        NormalizeHost(uri.IdnHost), RequirePort(uri.Port));

    public static string NormalizeHost(string host, bool allowLiteral = true)
    {
        if (host is not { Length: > 0 and <= 254 } || host != host.Trim() || host.IndexOfAny(['%', '/', '\\', '@']) >= 0)
            throw new SensorValidationException("sensor_invalid_host");
        var canonical = host.TrimEnd('.');
        if (IPAddress.TryParse(canonical, out var address))
        {
            if (!allowLiteral) throw new SensorValidationException("sensor_dns_requires_name");
            return SensorAddressPolicy.Normalize(address).ToString();
        }

        try { canonical = new IdnMapping { UseStd3AsciiRules = true }.GetAscii(canonical).ToLowerInvariant(); }
        catch (ArgumentException) { throw new SensorValidationException("sensor_invalid_host"); }
        var labels = canonical.Split('.');
        if (labels.Length < 2 || canonical.Length > 253 ||
            labels.Any(label => label.Length is 0 or > 63 || label[0] == '-' || label[^1] == '-' ||
                label.Any(character => !char.IsAsciiLetterOrDigit(character) && character != '-')))
            throw new SensorValidationException("sensor_invalid_host");
        return canonical;
    }

    internal static bool ValidSecret(SecretReference secret) =>
        secret is { SchemaVersion: SecretReference.CurrentSchemaVersion } && secret.ConnectionId != Guid.Empty &&
        ValidText(secret.Locator, 512) && (secret.Field is null || ValidText(secret.Field, 128)) &&
        (secret.VersionMode == SecretVersionMode.LatestAtExecution && secret.Version is null ||
            secret.VersionMode == SecretVersionMode.Pinned && ValidText(secret.Version, 256));

    internal static bool ValidHeaderName(string? name) => name is { Length: > 0 and <= 64 } &&
        name.All(character => char.IsAsciiLetterOrDigit(character) || character is '-' or '_') &&
        !ReservedHeaders.Contains(name) && !name.StartsWith("X-Forwarded-", StringComparison.OrdinalIgnoreCase) &&
        !name.StartsWith("Proxy-", StringComparison.OrdinalIgnoreCase);

    internal static bool ValidText(string? text, int maximumLength) =>
        text is { Length: > 0 } && text.Length <= maximumLength && !string.IsNullOrWhiteSpace(text) &&
        !text.Any(char.IsControl);

    private static int RequirePort(int port) => port is > 0 and <= 65535
        ? port : throw new SensorValidationException("sensor_invalid_port");

    private static SensorTarget NormalizeTarget(SensorTarget target, SensorEndpoint endpoint) => target switch
    {
        HttpSensorTarget http => NormalizeHttp(http, endpoint),
        TcpSensorTarget tcp => tcp with { Host = endpoint.Host },
        IcmpSensorTarget icmp => icmp with { Host = endpoint.Host },
        TlsSensorTarget tls => tls with { Host = endpoint.Host },
        DnsSensorTarget dns => dns with
        {
            Host = endpoint.Host,
            ExpectedValue = NormalizeDnsExpectation(dns.RecordType, dns.ExpectedValue),
            Resolver = dns.Resolver is { } resolver ? SensorTargetPolicy.ParseResolver(resolver).ToString() : null
        },
        _ => throw new SensorValidationException("sensor_invalid_dns_expectation")
    };

    public static string? NormalizeDnsExpectation(SensorDnsRecordType type, string? value)
    {
        if (!Enum.IsDefined(type)) throw new SensorValidationException("sensor_invalid_dns_record_type");
        if (string.IsNullOrWhiteSpace(value)) return null;
        if (!ValidText(value, 512)) throw new SensorValidationException("sensor_invalid_dns_expectation");
        return type switch
        {
            SensorDnsRecordType.A => NormalizeDnsAddress(value.Trim(), AddressFamily.InterNetwork, "sensor_dns_expected_ipv4"),
            SensorDnsRecordType.Aaaa => NormalizeDnsAddress(value.Trim(), AddressFamily.InterNetworkV6, "sensor_dns_expected_ipv6"),
            SensorDnsRecordType.Mx when value.Trim() == "." => ".",
            SensorDnsRecordType.Cname or SensorDnsRecordType.Mx => NormalizeHost(value.Trim(), allowLiteral: false),
            _ => value
        };
    }

    private static string NormalizeDnsAddress(string value, AddressFamily family, string error)
    {
        if (!IPAddress.TryParse(value, out var address) || address.AddressFamily != family || value.Contains('%') ||
            family == AddressFamily.InterNetwork && !StringComparer.Ordinal.Equals(value, address.ToString()))
            throw new SensorValidationException(error);
        return address.ToString();
    }

    private static HttpSensorTarget NormalizeHttp(HttpSensorTarget http, SensorEndpoint endpoint)
    {
        if (!Enum.IsDefined(http.Method) || http.MinimumStatus is < 100 or > 599 ||
            http.MaximumStatus < http.MinimumStatus || http.MaximumStatus > 599)
            throw new SensorValidationException("sensor_invalid_http_method_or_status");
        if (http.Method == SensorHttpMethod.Post)
        {
            if (!http.RepeatSafePost || http.AllowSameOriginRedirects ||
                http.Payload is { } payload && Encoding.UTF8.GetByteCount(payload) > SensorLimits.MaximumRequestBytes ||
                http.ContentType is { } contentType && (!ValidText(contentType, 128) || !MediaTypeHeaderValue.TryParse(contentType, out _)))
                throw new SensorValidationException("sensor_invalid_repeat_safe_post");
        }
        else if (http.RepeatSafePost || http.Payload is not null || http.ContentType is not null)
            throw new SensorValidationException("sensor_payload_requires_post");

        var headers = http.Headers.IsDefault ? [] : http.Headers;
        if (headers.Length > 12 || headers.Any(header => header is null || !ValidHeaderName(header.Name) ||
                !ValidText(header.Value, 512)) ||
            headers.DistinctBy(header => header.Name, StringComparer.OrdinalIgnoreCase).Count() != headers.Length)
            throw new SensorValidationException("sensor_invalid_http_headers");
        if (http.Assertion is { } assertion && (http.Method == SensorHttpMethod.Head || !ValidAssertion(assertion)))
            throw new SensorValidationException("sensor_invalid_http_assertion");
        if (http.Authentication is { } auth && (endpoint.Protocol != SensorProtocol.Https ||
            !ValidAuthentication(auth, headers)))
            throw new SensorValidationException("sensor_invalid_http_authentication");
        var uri = new UriBuilder(ParseHttpUrl(http.Url)) { Host = endpoint.Host };
        return http with { Url = uri.Uri.AbsoluteUri, Headers = headers };
    }

    private static bool ValidAssertion(SensorHttpAssertion assertion)
    {
        if (!Enum.IsDefined(assertion.Kind) || assertion.Expected is not { Length: <= 1024 }) return false;
        if (assertion.Kind != SensorAssertionKind.JsonScalarEquals) return assertion.JsonPointer is null;
        return assertion.JsonPointer is { Length: <= 256 } pointer && !pointer.Any(char.IsControl) &&
            (pointer.Length == 0 || pointer[0] == '/' && pointer.Count(character => character == '/') <= 12);
    }

    private static bool ValidAuthentication(SensorHttpAuthentication auth, ImmutableArray<SensorHeader> headers) =>
        ValidSecret(auth.Secret) && auth.Kind switch
        {
            SensorHttpAuthenticationKind.Basic => ValidText(auth.Username, 128) && !auth.Username!.Contains(':') && auth.HeaderName is null,
            SensorHttpAuthenticationKind.Bearer => auth.Username is null && auth.HeaderName is null,
            SensorHttpAuthenticationKind.Header => auth.Username is null && ValidHeaderName(auth.HeaderName) &&
                !headers.Any(header => StringComparer.OrdinalIgnoreCase.Equals(header.Name, auth.HeaderName)),
            _ => false
        };

    private static bool ValidCondition(SensorCondition condition, SensorKind kind)
    {
        if (condition is null || condition.ConditionId == Guid.Empty || !ValidText(condition.Name, 128) ||
            condition.BreachCount is < 1 or > 20 || condition.RecoveryCount is < 1 or > 20 ||
            !Enum.IsDefined(condition.Severity) || condition.PublishedFlowVersionId == Guid.Empty) return false;
        if (condition.Threshold is not { } threshold) return true;
        return SupportsChannel(kind, threshold.Channel) && double.IsFinite(threshold.BreachValue) &&
            double.IsFinite(threshold.RecoveryValue) && threshold.Direction switch
            {
                SensorThresholdDirection.Above => threshold.RecoveryValue <= threshold.BreachValue,
                SensorThresholdDirection.Below => threshold.RecoveryValue >= threshold.BreachValue,
                _ => false
            };
    }

    private static bool SupportsChannel(SensorKind kind, SensorChannel channel) => channel switch
    {
        SensorChannel.TotalMilliseconds => true,
        SensorChannel.HttpStatus or SensorChannel.ResponseBytes or SensorChannel.HeadersMilliseconds => kind == SensorKind.Http,
        SensorChannel.ConnectMilliseconds => kind is SensorKind.Tcp or SensorKind.Tls,
        SensorChannel.DnsAnswers => kind == SensorKind.Dns,
        SensorChannel.RoundTripMilliseconds => kind == SensorKind.Icmp,
        SensorChannel.CertificateDaysRemaining => kind == SensorKind.Tls,
        _ => false
    };
}
