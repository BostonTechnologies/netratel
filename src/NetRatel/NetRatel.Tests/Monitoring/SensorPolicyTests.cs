using System.Net;
using System.Text.Json;
using NetRatel.Shared.Contracts.Secrets;
using NetRatel.Shared.Contracts.Sensors;
using NetRatel.Shared.Sensors;
using Xunit;

namespace NetRatel.Tests.Monitoring;

public sealed class SensorPolicyTests
{
    [Theory]
    [InlineData(0, 10000, 5000, false)]
    [InlineData(1250, 7500, 3750, false)]
    [InlineData(250, 800, 800, true)]
    [InlineData(5001, 1000, 0, false)]
    [InlineData(0, -1, 0, true)]
    public void Native_echo_uses_remaining_probe_and_lease_budget(int elapsed, int lease, int expected, bool leaseLimited)
    {
        Assert.Equal((TimeSpan.FromMilliseconds(expected), leaseLimited), SensorProbeRunner.NativeEchoTimeout(
            5, TimeSpan.FromMilliseconds(elapsed), TimeSpan.FromMilliseconds(lease)));
    }

    private static readonly SensorSource Server = new(SensorSourceKind.Server);

    [Fact]
    public void Definition_round_trips_with_typed_target_and_default_condition()
    {
        var settings = SensorValidation.Normalize(new(" Example ", Server, new HttpSensorTarget("https://Health.Example.test/status")));
        var encoded = JsonSerializer.Serialize(settings, SensorJsonContext.Default.SensorSettings);
        var decoded = JsonSerializer.Deserialize(encoded, SensorJsonContext.Default.SensorSettings)!;
        var condition = Assert.Single(decoded.Conditions);
        Assert.Equal("Example", decoded.Name);
        Assert.Equal("https://health.example.test/status", Assert.IsType<HttpSensorTarget>(decoded.Target).Url);
        Assert.Equal("https://health.example.test:443", SensorValidation.Endpoint(decoded.Target).Label);
        Assert.Equal(60, decoded.PollIntervalSeconds);
        Assert.Equal(10, decoded.TimeoutSeconds);
        Assert.Equal((3, 2), (condition.BreachCount, condition.RecoveryCount));
    }

    [Fact]
    public void Minimal_definition_keeps_defaults_when_jsonb_reorders_the_discriminator()
    {
        var input = JsonSerializer.Deserialize("""
            {"name":"Example","source":{"kind":1},"target":{"url":"https://health.example.test/","type":"http"}}
            """, SensorJsonContext.Default.SensorSettings)!;
        var settings = SensorValidation.Normalize(input);
        var http = Assert.IsType<HttpSensorTarget>(settings.Target);
        Assert.True(settings.Enabled);
        Assert.Equal((60, 10), (settings.PollIntervalSeconds, settings.TimeoutSeconds));
        Assert.Equal((200, 299), (http.MinimumStatus, http.MaximumStatus));
        Assert.Equal("Availability", Assert.Single(settings.Conditions).Name);
    }

    [Theory]
    [InlineData("127.0.0.1")]
    [InlineData("::1")]
    [InlineData("::ffff:127.0.0.1")]
    [InlineData("169.254.10.7")]
    [InlineData("fd00:ec2::254")]
    [InlineData("64:ff9b::c0a8:1")]
    [InlineData("192.0.2.25")]
    [InlineData("224.0.0.1")]
    public void Private_approval_never_enables_reserved_addresses(string address)
    {
        var policy = new SensorAddressPolicy(["10.20.0.0/16", "fd00::/8"], [], []);
        Assert.False(policy.AllowsAddress(IPAddress.Parse(address)));
    }

    [Fact]
    public void Exact_private_network_and_deployment_denials_apply_after_normalization()
    {
        var policy = SensorAddressPolicy.FromConfiguration(["10.20.0.0/16"], ["10.20.7.0/24"], ["control.example.test"]);
        Assert.True(policy.AllowsAddress(IPAddress.Parse("::ffff:10.20.8.22")));
        Assert.False(policy.AllowsAddress(IPAddress.Parse("10.20.7.22")));
        Assert.False(policy.AllowsAddress(IPAddress.Parse("10.21.8.22")));
        Assert.False(policy.AllowsHost("edge.control.example.test"));
    }

    [Fact]
    public void Credential_and_post_approval_require_the_exact_source_origin_and_path()
    {
        var reference = new SecretReference(1, Guid.NewGuid(), "sensors/health", null, SecretVersionMode.LatestAtExecution, null);
        var approval = SensorTargetPolicy.Normalize(new(Server, SensorProtocol.Https, "health.example.test", 443, RepeatSafePostPath: "/health")
        {
            HttpSecrets = [new(reference, SensorHttpAuthenticationKind.Bearer, "/health")]
        });
        var target = new HttpSensorTarget("https://health.example.test/health", SensorHttpMethod.Post, RepeatSafePost: true,
            Authentication: new(SensorHttpAuthenticationKind.Bearer, reference));
        Assert.True(SensorTargetPolicy.Grants(approval, Server, target));
        Assert.False(SensorTargetPolicy.Grants(approval, new(SensorSourceKind.Client, Guid.NewGuid()), target));
        Assert.False(SensorTargetPolicy.Grants(approval, Server, target with { Url = "https://health.example.test/ready" }));
        Assert.False(SensorTargetPolicy.Grants(approval, Server, target with
        {
            Authentication = new(SensorHttpAuthenticationKind.Bearer, reference with { Locator = "other" })
        }));
    }

    [Theory]
    [InlineData("https://health.example.test/status?mode=debug")]
    [InlineData("https://health.example.test/status#detail")]
    [InlineData("file:///example")]
    [InlineData("https://user@health.example.test/")]
    public void Http_targets_reject_unsupported_url_elements(string url) =>
        Assert.Throws<SensorValidationException>(() => SensorValidation.Normalize(new("Example", Server, new HttpSensorTarget(url))));

    [Theory]
    [InlineData(SensorDnsRecordType.A, "192.0.2.4", "192.0.2.4")]
    [InlineData(SensorDnsRecordType.Aaaa, "2001:DB8::0004", "2001:db8::4")]
    [InlineData(SensorDnsRecordType.Cname, "Status.Example.TEST.", "status.example.test")]
    [InlineData(SensorDnsRecordType.Mx, "MAIL.Example.TEST.", "mail.example.test")]
    [InlineData(SensorDnsRecordType.Mx, ".", ".")]
    [InlineData(SensorDnsRecordType.Txt, " value with spaces ", " value with spaces ")]
    [InlineData(SensorDnsRecordType.A, "", null)]
    [InlineData(SensorDnsRecordType.Aaaa, " ", null)]
    [InlineData(SensorDnsRecordType.Txt, null, null)]
    public void Dns_expectations_are_optional_and_normalized_by_type(SensorDnsRecordType type, string? value, string? expected) =>
        Assert.Equal(expected, SensorValidation.NormalizeDnsExpectation(type, value));

    [Theory]
    [InlineData(SensorDnsRecordType.A, "status.example.test")]
    [InlineData(SensorDnsRecordType.A, "2001:db8::4")]
    [InlineData(SensorDnsRecordType.Aaaa, "192.0.2.4")]
    [InlineData(SensorDnsRecordType.Aaaa, "fe80::1%2")]
    [InlineData(SensorDnsRecordType.Cname, "192.0.2.4")]
    [InlineData(SensorDnsRecordType.Mx, "10 mail.example.test")]
    [InlineData(SensorDnsRecordType.Txt, "unexpected\nline")]
    public void Dns_expectations_reject_values_that_cannot_match_the_record_type(SensorDnsRecordType type, string value) =>
        Assert.Throws<SensorValidationException>(() => SensorValidation.NormalizeDnsExpectation(type, value));

    [Fact]
    public void Dns_policy_is_bound_to_query_resolver_and_executor()
    {
        var approval = SensorTargetPolicy.Normalize(new(Server, SensorProtocol.Dns, "status.example.test", 53, DnsResolver: "8.8.8.8"));
        var legacy = new DnsSensorTarget("status.example.test", SensorDnsRecordType.A);
        Assert.True(SensorTargetPolicy.Grants(approval, Server, legacy));
        Assert.True(SensorTargetPolicy.Grants(approval, Server, legacy with { Resolver = "8.8.8.8" }));
        Assert.False(SensorTargetPolicy.Grants(approval, Server, legacy with { Resolver = "1.1.1.1" }));
        Assert.False(SensorTargetPolicy.Grants(approval, Server, legacy with { Host = "other.example.test" }));
        Assert.False(SensorTargetPolicy.Grants(approval, new(SensorSourceKind.Client, Guid.NewGuid()), legacy));
    }
}
