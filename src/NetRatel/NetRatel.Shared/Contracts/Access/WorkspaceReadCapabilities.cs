namespace NetRatel.Shared.Contracts.Access;

public sealed record WorkspaceReadCapabilities(string[] SearchSections, bool Dashboard, bool Monitoring, bool Sensors)
{
    public bool AccessAdministration { get; init; }
    public bool Notifications { get; init; }
    public bool TenantMetricsAdministration { get; init; }
}
