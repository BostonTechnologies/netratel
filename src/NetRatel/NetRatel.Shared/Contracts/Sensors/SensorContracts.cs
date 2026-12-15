using System.Collections.Immutable;
using System.Text.Json;
using System.Text.Json.Serialization;
using NetRatel.Shared.Contracts.Monitoring;
using NetRatel.Shared.Contracts.Secrets;

namespace NetRatel.Shared.Contracts.Sensors;

public enum SensorKind { Http = 1, Tcp = 2, Dns = 3, Icmp = 4, Tls = 5 }
public enum SensorSourceKind { Server = 1, Client = 2 }
public enum SensorProtocol { Http = 1, Https = 2, Tcp = 3, Dns = 4, Icmp = 5, Tls = 6 }
public enum SensorHttpMethod { Get, Head, Post }
public enum SensorHttpAuthenticationKind { Basic = 1, Bearer = 2, Header = 3 }
public enum SensorAssertionKind { TextEquals = 1, TextContains = 2, JsonScalarEquals = 3 }
public enum SensorDnsRecordType { A = 1, Aaaa = 28, Cname = 5, Mx = 15, Txt = 16 }
public enum SensorTrigger { Scheduled, Manual }
public enum SensorOutcome { Unknown, Up, Down }
public enum SensorState { Unknown, Up, Down, Paused, Degraded }
public enum SensorSort { Name, State, Kind, LastPoll }
public enum SensorFailure
{
    None, ExecutorUnavailable, Unsupported, PolicyDenied, CredentialUnavailable, MissedDeadline,
    Overloaded, NameNotFound, DnsServerFailure, ConnectionRefused, TimedOut, NetworkUnreachable,
    TlsUntrusted, TlsNameMismatch, CertificateExpired, UnexpectedStatus, AssertionFailed,
    ResponseLimitExceeded, RedirectDenied, ProtocolError, Cancelled, ExecutorPermissionDenied,
    ExecutionIdentityUnavailable, ExecutionPermissionDenied, DelegatedPolicyDenied, ExecutionCredentialUnavailable,
    DestinationDenied
}

public enum SensorChannel
{
    TotalMilliseconds = 1, HttpStatus = 2, ResponseBytes = 3, HeadersMilliseconds = 4,
    ConnectMilliseconds = 5, DnsAnswers = 6, RoundTripMilliseconds = 7, CertificateDaysRemaining = 8
}

public enum SensorThresholdDirection { Above = 1, Below = 2 }

public sealed record SensorSource(SensorSourceKind Kind, Guid? AgentId = null);

[JsonPolymorphic(TypeDiscriminatorPropertyName = "type")]
[JsonDerivedType(typeof(HttpSensorTarget), "http")]
[JsonDerivedType(typeof(TcpSensorTarget), "tcp")]
[JsonDerivedType(typeof(DnsSensorTarget), "dns")]
[JsonDerivedType(typeof(IcmpSensorTarget), "icmp")]
[JsonDerivedType(typeof(TlsSensorTarget), "tls")]
public abstract record SensorTarget;

public sealed record SensorHeader(string Name, string Value);
public sealed record SensorHttpAuthentication(SensorHttpAuthenticationKind Kind, SecretReference Secret,
    string? Username = null, string? HeaderName = null);
public sealed record SensorHttpAssertion(SensorAssertionKind Kind, string Expected, string? JsonPointer = null);

public sealed record HttpSensorTarget(
    [property: JsonRequired] string Url, SensorHttpMethod Method = SensorHttpMethod.Get, int MinimumStatus = 200, int MaximumStatus = 299,
    string? Payload = null, string? ContentType = null,
    bool RepeatSafePost = false, SensorHttpAssertion? Assertion = null, SensorHttpAuthentication? Authentication = null,
    bool AllowSameOriginRedirects = false) : SensorTarget
{
    public ImmutableArray<SensorHeader> Headers { get; init; } = [];
}

public sealed record TcpSensorTarget(string Host, int Port) : SensorTarget;
public sealed record DnsSensorTarget(string Host, SensorDnsRecordType RecordType, string? ExpectedValue = null) : SensorTarget
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Resolver { get; init; }
}
public sealed record IcmpSensorTarget(string Host) : SensorTarget;
public sealed record TlsSensorTarget(string Host, int Port = 443) : SensorTarget;

public sealed record SensorThreshold(SensorChannel Channel, SensorThresholdDirection Direction,
    double BreachValue, double RecoveryValue);

public sealed record SensorCondition(Guid ConditionId, string Name, int BreachCount = 3, int RecoveryCount = 2,
    MonitoringSeverity Severity = MonitoringSeverity.Warning, SensorThreshold? Threshold = null,
    Guid? PublishedFlowVersionId = null);

public sealed record SensorSettings(
    [property: JsonRequired] string Name, [property: JsonRequired] SensorSource Source,
    [property: JsonRequired] SensorTarget Target, bool Enabled = true,
    int PollIntervalSeconds = 60, int TimeoutSeconds = 10, int? FreshnessSeconds = null,
    string? Description = null)
{
    public ImmutableArray<string> Tags { get; init; } = [];
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public ImmutableArray<SensorCondition> Conditions { get; init; }
}

public sealed record SensorDefinition(int TenantId, Guid SensorId, long Revision, int SchemaVersion,
    SensorSettings Settings, string TargetLabel, DateTimeOffset CreatedAtUtc, DateTimeOffset UpdatedAtUtc)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ClientName { get; init; }
}

public sealed record SensorWrite(long ExpectedRevision, SensorSettings Settings);
public sealed record SensorRevision(long ExpectedRevision);
public sealed record SensorRebindRequest(long ExpectedRevision, bool TransferFlowAuthority = false);
public sealed record SensorAuthorityStatus(Guid SensorId, long Revision, bool Enabled, bool Delegated,
    bool CredentialBound, bool CurrentAccount, bool SeparateFlowOwner, bool Ready, string? Reason);
public sealed record SensorRangeQuery(DateTimeOffset FromUtc, DateTimeOffset ToExclusiveUtc, long? BeforeOrdinal = null,
    int Limit = 50, int Points = 24);
public sealed record SensorTenant(int TenantId, string Name);
public sealed record SensorPermissions(bool CanManage, bool CanRun, bool CanApproveTargets)
{
    public bool? CanReadAlerts { get; init; }
}
public sealed record SensorClientOption(Guid AgentId, string Name, string? Version, DateTimeOffset? LastSeenUtc,
    bool Available, uint SupportedKinds)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? HostName { get; init; }
}

public sealed record SensorListQuery(string? Search = null, SensorKind? Kind = null, SensorState? State = null,
    SensorSourceKind? Source = null, string? Tag = null, SensorSort Sort = SensorSort.Name, bool Descending = false,
    int Offset = 0, int PageSize = 20);

public sealed record SensorListItem(Guid SensorId, long Revision, string Name, SensorKind Kind, SensorSource Source,
    string TargetLabel, SensorState State, ImmutableArray<string> Tags, DateTimeOffset? LastPollUtc,
    SensorProbeResult? Latest, DateTimeOffset? NextPollUtc, SensorOutcome? LastKnownOutcome, DateTimeOffset? LastKnownAtUtc,
    string? ClientName = null, double? Availability24Hours = null)
{
    public double? Coverage24Hours { get; init; }
    public SensorFailure? MonitoringFault { get; init; }
}

public sealed record SensorListPage(IReadOnlyList<SensorListItem> Items, int TotalCount, int Offset, int PageSize);
public sealed record SensorStateCount(SensorState State, int Count);

public sealed record SensorHttpSecretApproval(SecretReference Secret, SensorHttpAuthenticationKind Kind, string Path,
    string? HeaderName = null);

public sealed record SensorTargetApproval([property: JsonRequired] SensorSource Source, [property: JsonRequired] SensorProtocol Protocol,
    [property: JsonRequired] string Host, [property: JsonRequired] int Port,
    string? RepeatSafePostPath = null, string? DnsResolver = null)
{
    public ImmutableArray<string> PrivateNetworks { get; init; } = [];
    public ImmutableArray<SensorHttpSecretApproval> HttpSecrets { get; init; } = [];
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool PublicInstanceCheck { get; init; }
}

public sealed record SensorTargetPolicyDefinition(Guid PolicyId, long Revision, SensorTargetApproval Approval);
public sealed record SensorTargetPolicyWrite(long ExpectedRevision, SensorTargetApproval Approval);
public sealed record SensorTargetReviewRequest(SensorSettings Settings)
{
    public ImmutableArray<string> PrivateNetworks { get; init; } = [];
}

public sealed record SensorPolicyRevision(Guid PolicyId, long Revision);
public sealed record SensorDnsResolverOption(string Name, string Address);

public sealed record SensorTargetReview(bool Approved, SensorTargetApproval? SuggestedApproval = null)
{
    public string? Reason { get; init; }
    public string? DnsResolver { get; init; }
    public SensorPolicyRevision? PolicyToUpdate { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<SensorDnsResolverOption>? DnsResolverOptions { get; init; }
}

public sealed record SensorMeasurements(double? TotalMilliseconds = null, int? HttpStatus = null,
    int? ResponseBytes = null, double? HeadersMilliseconds = null, double? ConnectMilliseconds = null,
    int? DnsAnswers = null, double? RoundTripMilliseconds = null, DateTimeOffset? CertificateExpiresAtUtc = null,
    double? CertificateDaysRemaining = null, bool ResponseTruncated = false)
{
    public double? Value(SensorChannel channel) => channel switch
    {
        SensorChannel.TotalMilliseconds => TotalMilliseconds,
        SensorChannel.HttpStatus => HttpStatus,
        SensorChannel.ResponseBytes => ResponseBytes,
        SensorChannel.HeadersMilliseconds => HeadersMilliseconds,
        SensorChannel.ConnectMilliseconds => ConnectMilliseconds,
        SensorChannel.DnsAnswers => DnsAnswers,
        SensorChannel.RoundTripMilliseconds => RoundTripMilliseconds,
        SensorChannel.CertificateDaysRemaining => CertificateDaysRemaining,
        _ => null
    };
}

public sealed record SensorProbeResult(SensorOutcome Outcome, SensorFailure Failure, SensorMeasurements Measurements);

public sealed record SensorSample(Guid PollId, long DefinitionRevision, SensorSource Source, SensorTrigger Trigger,
    DateTimeOffset SlotUtc, DateTimeOffset ObservedAtUtc, DateTimeOffset ReceivedAtUtc, SensorProbeResult Result);

public sealed record SensorHistoryPage(IReadOnlyList<SensorSample> Items, long? BeforeOrdinal);
public sealed record SensorAlertLink(Guid OccurrenceId, string Condition, MonitoringPhase Phase, Guid? FlowRunId,
    string? IncidentUrl)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Guid? ConditionId { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? TrackingNumber { get; init; }
}
public sealed record SensorAvailabilityPoint(DateTimeOffset FromUtc, DateTimeOffset ToExclusiveUtc, long Expected,
    long Up, long Down, double? P50Milliseconds, double? P95Milliseconds)
{
    public long? DurationSampleCount { get; init; }
    public double? LatestDurationMilliseconds { get; init; }
    public long? CompressedGapCount { get; init; }
    public long Unknown => Expected - Up - Down;
    public double? AvailabilityPercent => Up + Down == 0 ? null : Up * 100d / (Up + Down);
    public double? CoveragePercent => Expected == 0 ? null : (Up + Down) * 100d / Expected;
}

public static class SensorLimits
{
    public const int SchemaVersion = 1;
    public const int MinimumIntervalSeconds = 15;
    public const int MaximumIntervalSeconds = 86400;
    public const int MaximumTimeoutSeconds = 60;
    public const int MaximumRecordedDurationMilliseconds = 120000;
    public const int MaximumSensorsPerTenant = 1000;
    public const int MaximumApprovalsPerTenant = 2000;
    public const int MaximumRequestBytes = 8192;
    public const int MaximumResponseBytes = 16384;
    public const int MaximumDnsAnswers = 32;
    public const int MaximumListSize = 100;
    public const int MaximumHistorySize = 200;
    public const int RawRetentionDays = 30;
    public const int GatewayVersion = 1;
    public const int MaximumGatewayOfferBytes = 65536;
    public const uint AllKinds = 31;
    public static uint Capability(SensorKind kind) => 1u << ((int)kind - 1);
}

[JsonSourceGenerationOptions(JsonSerializerDefaults.Web, AllowOutOfOrderMetadataProperties = true)]
[JsonSerializable(typeof(SensorSettings))]
[JsonSerializable(typeof(SensorTargetApproval))]
[JsonSerializable(typeof(SensorProbeResult))]
public sealed partial class SensorJsonContext : JsonSerializerContext;
