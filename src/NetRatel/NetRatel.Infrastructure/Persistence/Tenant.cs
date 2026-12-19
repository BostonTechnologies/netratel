using NetRatel.Shared.Contracts.RemoteSupport;

namespace NetRatel.Infrastructure.Persistence;

public sealed class Tenant
{
    public int Id { get; set; }
    public string Name { get; set; } = string.Empty;
    public string? Description { get; set; }
    public string? Location { get; set; }
    public List<string> Domains { get; set; } = new();
    public string? ContactPerson { get; set; }
    public string? ContactEmail { get; set; }
    public bool AutoUpdate { get; set; }
    public string AutoUpdateChannel { get; set; } = "stable";
    public string? AutoUpdateTargetVersion { get; set; }
    public RemoteSupportAccessMode RemoteSupportMode { get; set; }
    public bool? RemoteSupportAttendedPaste { get; set; }
    public bool? RemoteSupportAttendedVoice { get; set; }
    public bool? RemoteSupportManagedDesktopPaste { get; set; }
    public bool? RemoteSupportWindowsPaste { get; set; }
    public bool? RemoteSupportWindowsMicrophone { get; set; }
    public string? ManagedAccessPolicyJson { get; set; }
    public int RemoteSupportMaximumSessionMinutes { get; set; } = RemoteSupportSessionLimits.Default.MaximumSessionMinutes;
    public int RemoteSupportConsentTimeoutSeconds { get; set; } = RemoteSupportSessionLimits.Default.ConsentTimeoutSeconds;
    public DateTimeOffset CreatedAtUtc { get; set; }
    public DateTimeOffset UpdatedAtUtc { get; set; }
    // Retain the tenant identity for immutable history and revoked authority.
    public DateTimeOffset? DeletedAtUtc { get; set; }
    public long Version { get; set; } = 1;
}
