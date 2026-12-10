namespace NetRatel.Shared.Contracts;

/// <summary>
/// Presence-only gateway client record. Its identity is an enrolled Agent ID,
/// not a legacy SpacetimeDB client identity, so legacy remote actions cannot
/// be applied to it.
/// </summary>
public sealed record ClientPresenceDto(
    string PresenceId,
    int TenantId,
    Guid AgentId,
    string DisplayName,
    string? HostName,
    string? OperatingSystem,
    string? Architecture,
    bool Online,
    bool IsEnabled,
    DateTimeOffset? LastReceivedAtUtc,
    string? AgentVersion,
    IReadOnlyList<string> Capabilities,
    string Source,
    string Authority,
    bool IsAuthoritative,
    long Revision,
    GatewayTerminalCapabilityDto? Terminal = null,
    string? TenantName = null,
    GatewayFileCapabilityDto? File = null,
    double? LatencyMilliseconds = null,
    DateTimeOffset? LatencyMeasuredAtUtc = null,
    DateTimeOffset? LatencyExpiresAtUtc = null,
    string? ReportedAddress = null,
    IReadOnlyList<string>? Tags = null,
    string? FriendlyName = null,
    bool CanManage = false)
{
    public ClientActionPermissions? Actions { get; init; }
}

public sealed record ClientActionPermissions(bool Telemetry, bool MetricsHistory, bool Terminal, bool SavedTerminalAccountRequired,
    bool Files, bool LogsAndInventory, bool RemoteSupport)
{
    public bool ScopedTerminalPrerequisiteMissing { get; init; }
}

public sealed record GatewayTerminalCapabilityDto(
    bool Supported,
    IReadOnlyList<string> AvailableShells,
    bool TransportReady,
    string? ReadinessReason,
    DateTimeOffset? ObservedAtUtc);

/// <summary>
/// Bounded readiness evidence for the agent file gateway. No path, request,
/// stream, connection identifier, token, or file content is exposed.
/// </summary>
public sealed record GatewayFileCapabilityDto(
    bool Configured,
    bool Advertised,
    bool SessionActive,
    bool FenceMatchesPresence,
    string? ClientVersion,
    IReadOnlyList<string> NegotiatedCapabilities,
    DateTimeOffset? PresenceObservedAtUtc,
    DateTimeOffset? SessionRegisteredAtUtc,
    string? ReadinessReason);

public sealed record ClientPresenceListDto(
    string Mode,
    long Revision,
    IReadOnlyList<ClientPresenceDto> Items);
