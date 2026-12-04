using System.Collections.Immutable;
using System.Net;
using System.Net.Sockets;
using NetRatel.Shared.Contracts.Sensors;

namespace NetRatel.Shared.Sensors;

public static class SensorTargetPolicy
{
    public static SensorTargetApproval Normalize(SensorTargetApproval approval)
    {
        if (approval is null || !Enum.IsDefined(approval.Protocol))
            throw new SensorValidationException("sensor_invalid_target_policy");
        SensorValidation.RequireSource(approval.Source);
        if (approval.Protocol switch
            {
                SensorProtocol.Icmp => approval.Port != 0,
                SensorProtocol.Dns => approval.Port != 53,
                _ => approval.Port is <= 0 or > 65535
            })
            throw new SensorValidationException("sensor_invalid_policy_port");
        var host = SensorValidation.NormalizeHost(approval.Host, approval.Protocol != SensorProtocol.Dns);
        var networks = NormalizePrivateNetworks(approval.PrivateNetworks);
        if (approval.PublicInstanceCheck && (approval.Source.Kind != SensorSourceKind.Server || !networks.IsEmpty ||
            approval.Protocol is not (SensorProtocol.Tcp or SensorProtocol.Tls or SensorProtocol.Icmp)))
            throw new SensorValidationException("sensor_invalid_public_instance_check");
        var secrets = approval.HttpSecrets.IsDefault ? [] : approval.HttpSecrets;
        if (secrets.Length > 8 || approval.Protocol != SensorProtocol.Https && secrets.Length != 0 ||
            secrets.Any(secret => !ValidHttpSecret(secret)))
            throw new SensorValidationException("sensor_invalid_policy_credentials");
        if (approval.RepeatSafePostPath is { } postPath &&
            (approval.Protocol is not (SensorProtocol.Http or SensorProtocol.Https) || !IsCanonicalPath(postPath)))
            throw new SensorValidationException("sensor_invalid_policy_post_path");
        if ((approval.Protocol == SensorProtocol.Dns) != (approval.DnsResolver is not null))
            throw new SensorValidationException("sensor_dns_resolver_required");
        var resolver = approval.DnsResolver is { } value ? ParseResolver(value).ToString() : null;
        return approval with
        {
            Host = host,
            DnsResolver = resolver,
            PrivateNetworks = networks,
            HttpSecrets = secrets
        };
    }

    public static ImmutableArray<string> NormalizePrivateNetworks(ImmutableArray<string> networks) =>
        SensorAddressPolicy.ParseApprovedPrivate(networks).Select(network => network.ToString()).Distinct().ToImmutableArray();

    public static bool Grants(SensorTargetApproval approval, SensorSource source, SensorTarget target)
    {
        var endpoint = SensorValidation.Endpoint(target);
        if (approval.Source != source || approval.Protocol != endpoint.Protocol || approval.Port != endpoint.Port ||
            !StringComparer.Ordinal.Equals(approval.Host, endpoint.Host)) return false;
        if (target is DnsSensorTarget dns)
            return approval.DnsResolver is not null && (dns.Resolver is null ||
                StringComparer.Ordinal.Equals(approval.DnsResolver, dns.Resolver));
        if (target is not HttpSensorTarget http) return true;
        var path = SensorValidation.ParseHttpUrl(http.Url).AbsolutePath;
        return (http.Method != SensorHttpMethod.Post || StringComparer.Ordinal.Equals(approval.RepeatSafePostPath, path)) &&
            (http.Authentication is null || AllowsCredential(approval, http.Authentication, path));
    }

    public static bool AllowsCredential(SensorTargetApproval approval, SensorHttpAuthentication authentication, string path) =>
        !approval.HttpSecrets.IsDefaultOrEmpty && approval.HttpSecrets.Any(secret =>
            secret.Secret == authentication.Secret && secret.Kind == authentication.Kind &&
            StringComparer.Ordinal.Equals(secret.Path, path) &&
            StringComparer.OrdinalIgnoreCase.Equals(secret.HeaderName, authentication.HeaderName));

    public static IPAddress ParseResolver(string input)
    {
        if (!IPAddress.TryParse(input, out var address) || input.Contains('%') ||
            address.AddressFamily == AddressFamily.InterNetwork && input != address.ToString())
            throw new SensorValidationException("sensor_invalid_dns_resolver");
        return SensorAddressPolicy.Normalize(address);
    }

    private static bool ValidHttpSecret(SensorHttpSecretApproval secret) => secret is not null &&
        SensorValidation.ValidSecret(secret.Secret) && IsCanonicalPath(secret.Path) && secret.Kind switch
        {
            SensorHttpAuthenticationKind.Basic or SensorHttpAuthenticationKind.Bearer => secret.HeaderName is null,
            SensorHttpAuthenticationKind.Header => SensorValidation.ValidHeaderName(secret.HeaderName),
            _ => false
        };

    private static bool IsCanonicalPath(string path)
    {
        if (path is not { Length: > 0 and <= 1024 } || path[0] != '/' || path.StartsWith("//", StringComparison.Ordinal) ||
            path.IndexOfAny(['\\', '?', '#']) >= 0 || path.Any(char.IsControl)) return false;
        return Uri.TryCreate("https://probe.example" + path, UriKind.Absolute, out var uri) &&
            StringComparer.Ordinal.Equals(path, uri.AbsolutePath);
    }
}
