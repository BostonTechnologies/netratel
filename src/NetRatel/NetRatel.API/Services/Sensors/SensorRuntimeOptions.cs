using System.Net;
using Microsoft.Extensions.Options;
using NetRatel.Shared.Contracts.Sensors;
using NetRatel.Shared.Sensors;

namespace NetRatel.API.Services.Sensors;

/// <summary>Operator-controlled directory projection. No token or secret is stored on a sensor.</summary>
public sealed class SensorOidcEntitlement
{
    public int TenantId { get; init; }
    public string Issuer { get; init; } = "";
    public string Subject { get; init; } = "";
    public string? ClientId { get; init; }
    public string? AuthorizedParty { get; init; }
    public string Resource { get; init; } = "";
    public string Instance { get; init; } = "";
    public string ServicePrincipal { get; init; } = "";
    public string[] Groups { get; init; } = [];
    public string[] Roles { get; init; } = [];
    public string[] Scopes { get; init; } = [];
    public DateTimeOffset IssuedAtUtc { get; init; }
    public DateTimeOffset ExpiresAtUtc { get; init; }
}

public sealed class SensorRuntimeOptions
{
    public const string SectionName = "Sensors";
    public int MinimumIntervalSeconds { get; init; } = SensorLimits.MinimumIntervalSeconds;
    public int GlobalParallelism { get; init; } = 32;
    public int TenantParallelism { get; init; } = 4;
    public int TargetParallelism { get; init; } = 2;
    public int ServerParallelism { get; init; } = 8;
    public string[] ProtectedHosts { get; init; } = [];
    public string[] ProtectedNetworks { get; init; } = [];
    public bool EnablePublicDnsResolverPresets { get; init; } = true;
    public string[] PrivateDnsSuffixes { get; init; } = [];
    public SensorOidcEntitlement[] OidcEntitlements { get; init; } = [];
    public Dictionary<int, int> TenantRetentionDays { get; init; } = [];

    internal static string NormalizeDnsSuffix(string suffix) =>
        SensorValidation.NormalizeHost("dns." + suffix, allowLiteral: false)["dns.".Length..];
}

public sealed class SensorRuntimeOptionsValidator : IValidateOptions<SensorRuntimeOptions>
{
    public ValidateOptionsResult Validate(string? name, SensorRuntimeOptions options)
    {
        if (options.MinimumIntervalSeconds is < SensorLimits.MinimumIntervalSeconds or > SensorLimits.MaximumIntervalSeconds ||
            options.GlobalParallelism is < 1 or > 128 || options.ServerParallelism < 1 ||
            options.ServerParallelism > Math.Min(32, options.GlobalParallelism) || options.TenantParallelism < 1 ||
            options.TenantParallelism > options.GlobalParallelism || options.TargetParallelism < 1 ||
            options.TargetParallelism > options.TenantParallelism || options.ProtectedHosts.Length > 112 ||
            options.ProtectedNetworks.Length > 128 || options.PrivateDnsSuffixes.Length > 128 || options.TenantRetentionDays.Count > 128 ||
            options.TenantRetentionDays.Any(entry => entry.Key <= 0 || entry.Value is < 1 or > SensorLimits.RawRetentionDays))
            return ValidateOptionsResult.Fail("Sensor runtime settings are outside the supported bounds.");
        try
        {
            foreach (var host in options.ProtectedHosts) SensorValidation.NormalizeHost(host);
            foreach (var network in options.ProtectedNetworks) IPNetwork.Parse(network);
            foreach (var suffix in options.PrivateDnsSuffixes) SensorRuntimeOptions.NormalizeDnsSuffix(suffix);
            return ValidateOptionsResult.Success;
        }
        catch (Exception error) when (error is SensorValidationException or FormatException or ArgumentNullException)
        {
            return ValidateOptionsResult.Fail("Sensor protected destinations and private DNS suffixes must be valid hostnames, CIDRs or domain suffixes.");
        }
    }
}
