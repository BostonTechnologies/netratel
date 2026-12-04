using System.Collections.Immutable;
using System.Net;
using System.Net.Sockets;
using NetRatel.Shared.Contracts.Sensors;

namespace NetRatel.Shared.Sensors;

/// <summary>Applies the same address restrictions before connections from either execution source.</summary>
public sealed class SensorAddressPolicy
{
    private static readonly IPNetwork[] Private = Parse(["10.0.0.0/8", "172.16.0.0/12", "192.168.0.0/16", "fc00::/7"]);
    private static readonly IPNetwork GlobalIPv6 = IPNetwork.Parse("2000::/3");
    private static readonly IPNetwork[] Prohibited = Parse(
    [
        "0.0.0.0/8", "100.64.0.0/10", "127.0.0.0/8", "168.63.129.16/32", "169.254.0.0/16",
        "192.0.0.0/24", "192.0.2.0/24", "192.88.99.0/24", "198.18.0.0/15", "198.51.100.0/24",
        "203.0.113.0/24", "224.0.0.0/3", "fd00:ec2::254/128", "2001::/23", "2001:db8::/32", "2002::/16", "3fff::/20"
    ]);
    private static readonly string[] ProhibitedHosts =
    [
        "localhost", "localdomain", "metadata.google.internal", "instance-data.ec2.internal", "metadata.oraclecloud.com"
    ];

    private readonly IPNetwork[] _approvedPrivate;
    private readonly IPNetwork[] _protectedNetworks;
    private readonly string[] _protectedHosts;

    public SensorAddressPolicy(ImmutableArray<string> approvedPrivate, IEnumerable<IPNetwork> protectedNetworks,
        IEnumerable<string> protectedHosts)
    {
        _approvedPrivate = ParseApprovedPrivate(approvedPrivate);
        _protectedNetworks = protectedNetworks.ToArray();
        _protectedHosts = protectedHosts.ToArray();
    }

    public static IPAddress Normalize(IPAddress address) => address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address;

    public static SensorAddressPolicy FromConfiguration(ImmutableArray<string> approvedPrivate, IEnumerable<string> protectedNetworks,
        IEnumerable<string> protectedHosts) => new(approvedPrivate, protectedNetworks.Select(IPNetwork.Parse),
        protectedHosts.Select(host => SensorValidation.NormalizeHost(host)));

    public bool AllowsHost(string host) =>
        !ProhibitedHosts.Any(reserved => MatchesDomain(host, reserved)) &&
        !_protectedHosts.Any(reserved => MatchesDomain(host, reserved));

    public bool AllowsAddress(IPAddress input)
    {
        var address = Normalize(input);
        return !IsProhibitedAddress(address) &&
            (!IsPrivateAddress(address) || _approvedPrivate.Any(network => network.Contains(address)));
    }

    public static bool IsPrivateAddress(IPAddress address) => Private.Any(network => network.Contains(Normalize(address)));

    public bool IsProhibitedAddress(IPAddress input)
    {
        var address = Normalize(input);
        if (address.AddressFamily is not (AddressFamily.InterNetwork or AddressFamily.InterNetworkV6) ||
            address.AddressFamily == AddressFamily.InterNetworkV6 && address.ScopeId != 0 ||
            Prohibited.Any(network => network.Contains(address)) ||
            _protectedNetworks.Any(network => network.Contains(address)) ||
            _protectedHosts.Contains(address.ToString(), StringComparer.Ordinal)) return true;
        return address.AddressFamily == AddressFamily.InterNetworkV6 &&
            !IsPrivateAddress(address) && !GlobalIPv6.Contains(address);
    }

    internal static IPNetwork[] ParseApprovedPrivate(ImmutableArray<string> configured)
    {
        if (configured.IsDefaultOrEmpty) return [];
        if (configured.Length > 8) throw new SensorValidationException("sensor_invalid_private_networks");
        var result = new IPNetwork[configured.Length];
        for (var index = 0; index < configured.Length; index++)
        {
            if (!IPNetwork.TryParse(configured[index], out var network) ||
                !Private.Any(scope => scope.Contains(network.BaseAddress) && network.PrefixLength >= scope.PrefixLength))
                throw new SensorValidationException("sensor_invalid_private_networks");
            result[index] = network;
        }
        return result;
    }

    private static bool MatchesDomain(string host, string reserved) =>
        host.Equals(reserved, StringComparison.OrdinalIgnoreCase) ||
        host.EndsWith("." + reserved, StringComparison.OrdinalIgnoreCase);

    private static IPNetwork[] Parse(string[] networks) => networks.Select(IPNetwork.Parse).ToArray();
}
