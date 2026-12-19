using NetRatel.Shared.Contracts.Secrets;

namespace NetRatel.Shared.Contracts.RemoteSupport;

public static class RemoteSupportV3Protocol
{
    public const int Version = 3;
    public const string ViewCapability = "remote-support-v3-view";
    public const int MaximumTargets = 32;
    public const int MaximumDisplays = 16;
    public const int MaximumPhysicalDisplayDimension = 16384;
    public const int MaximumDisplayTopologyBytes = 512;
    public const int MaximumLabelLength = 120;
    public const int MaximumReasonLength = 256;
    public const int MaximumControlBytes = 16 * 1024;
    public const int MaximumFrameBytes = 4 * 1024 * 1024;
    public const int MaximumMediaMessageBytes = MaximumFrameBytes + 1024;
    public const int MaximumDimension = 1920;
    public const int MaximumPixels = 1920 * 1080;
    public const int GrantBytes = 32;
    public const int FrameHeaderBytes = 52;
    public const int AckBytes = 28;

    public static bool ValidDimensions(uint width, uint height) =>
        width is > 0 and <= MaximumDimension && height is > 0 and <= MaximumDimension &&
        width * height <= MaximumPixels;

    public static bool ValidText(string? value, int maximum) =>
        value is { Length: > 0 } && value.Length <= maximum &&
        !string.IsNullOrWhiteSpace(value) && !value.Any(char.IsControl);

    public static bool ValidFingerprint(string? value) =>
        value is { Length: 64 } && value.All(char.IsAsciiHexDigit);

    public static string AgentPath(int tenantId, Guid agentId) =>
        $"/api/v2/agents/{tenantId}/{agentId:D}/remote-support/v3";

    public static Uri? ParseHttpsOrigin(string? value) =>
        Uri.TryCreate(value, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps &&
        uri.AbsolutePath == "/" && uri.Query.Length == 0 && uri.Fragment.Length == 0 && uri.UserInfo.Length == 0
            ? uri : null;
}

public static class RemoteSupportV3Readiness
{
    public const string Ready = "ready";
    public const string ClientDisabled = "client_disabled";
    public const string UnsupportedOs = "unsupported_os";
    public const string UnsupportedWindowsInstallation = "unsupported_windows_installation";
    public const string MissingHelper = "missing_helper";
    public const string UnsafeInstall = "unsafe_installation";
    public const string IntegrityFailed = "integrity_failed";
    public const string InvalidClientConfiguration = "invalid_client_configuration";
    public const string UnsupportedClientVersion = "unsupported_client_version";
    public const string MissingClientReadiness = "missing_client_readiness";
    public const string ManagedDesktopUnavailable = "managed_desktop_unavailable";
    public const string ManagedDesktopNotEnrolled = "managed_desktop_not_enrolled";
    public const string ManagedDesktopEnrollmentExpired = "managed_desktop_enrollment_expired";
    public const string ManagedDesktopAccountNotReported = "managed_desktop_account_not_reported";
    public const string ManagedDesktopLogonUnavailable = "managed_desktop_logon_unavailable";
    public const string ManagedDesktopPermissionRequired = "managed_desktop_permission_required";
    public const string ManagedStepUpRequired = "managed_step_up_required";
    public const string ManagedSignInProviderUnavailable = "managed_sign_in_provider_unavailable";
    public const string ControlPermissionRequired = "control_permission_required";
    public const string ViewPolicyDisabled = "tenant_disabled";
    public const string ControlPolicyDisabled = "control_policy_disabled";
    public const string ControlTenantDisabled = "control_tenant_disabled";
    public const string ClientInputUnsupported = "client_input_unsupported";
    public const string ControlSessionNotReady = "control_session_not_ready";
    public const string ControlSessionRestartRequired = "control_session_restart_required";
    public const string ControlInProgress = "control_in_progress";
    private const string Prefix = "remote-support-v3-status:";

    public static string Capability(string code) => Prefix + code;

    public static string? ClientBlocker(IReadOnlyCollection<string> capabilities)
    {
        foreach (var capability in capabilities)
        {
            if (!capability.StartsWith(Prefix, StringComparison.Ordinal)) continue;
            var code = capability[Prefix.Length..];
            if (code is ClientDisabled or UnsupportedOs or UnsupportedWindowsInstallation or
                MissingHelper or UnsafeInstall or IntegrityFailed or InvalidClientConfiguration)
                return code;
        }

        return capabilities.Contains(RemoteSupportV3Protocol.ViewCapability, StringComparer.Ordinal)
            ? null : MissingClientReadiness;
    }
}

public enum RemoteSupportV3AccessMode
{
    Attended = 0,
    ManagedDesktop = 1,
    ManagedWindowsSignIn = 2
}

public sealed record RemoteSupportV3UnavailableMode(RemoteSupportV3AccessMode Mode, string Reason);

public static class RemoteSupportV3ManagedSignInHostStatus
{
    public const string Configured = "rdp_host_configuration_ok";
    public const string ConfigurationUnavailable = "rdp_host_configuration_unavailable";
    public const string UnsupportedInstallation = "rdp_unsupported_windows_installation";
    public const string UnsupportedEdition = "rdp_unsupported_windows_edition";
    public const string RemoteDesktopDisabled = "rdp_host_disabled";
    public const string NlaRequired = "rdp_nla_required";
    public const string UnsupportedPort = "rdp_host_port_unsupported";
    public const string ListenerUnavailable = "rdp_listener_unavailable";
    public const string NotReported = "rdp_host_status_not_reported";

    private const string Prefix = "remote-support-v3-sign-in-host:";

    public static string Capability(string code) => Prefix + code;

    public static string Read(IReadOnlyCollection<string> capabilities)
    {
        var results = capabilities.Where(value => value.StartsWith(Prefix, StringComparison.Ordinal))
            .Select(value => value[Prefix.Length..]).Distinct(StringComparer.Ordinal).Take(2).ToArray();
        return results is [Configured or ConfigurationUnavailable or UnsupportedInstallation or UnsupportedEdition or
                RemoteDesktopDisabled or NlaRequired or UnsupportedPort or ListenerUnavailable or RemoteSupportV3Readiness.UnsupportedOs]
            ? results[0] : NotReported;
    }
}

public sealed record RemoteSupportV3InventoryResponse(
    bool Available, string? UnavailableReason, long Generation, IReadOnlyList<RemoteSupportV3TargetChoice> Targets)
{
    public string? ClientVersion { get; init; }
    public bool? CanManagePolicy { get; init; }
    public IReadOnlyList<RemoteSupportV3UnavailableMode> UnavailableModes { get; init; } = [];
    public RemoteSupportV3TargetChoice? ManagedDesktop { get; init; }
    public long ManagedDesktopInventoryGeneration { get; init; }
    public string? ManagedDesktopLogonFingerprint { get; init; }
    public bool? ManagedDesktopControlAuthorized { get; init; }
    public bool CanManageDesktopEnrollment { get; init; }
    public bool CanRequestManagedStepUp { get; init; }
    public bool CanSignInToWindows { get; init; }
    public bool AttendedPaste { get; init; }
    public bool ManagedDesktopPaste { get; init; }
    public bool WindowsPaste { get; init; }
    public bool AttendedVoice { get; init; }
    public bool WindowsMicrophone { get; init; }
    public bool LocalReauthentication { get; init; }
    public bool WindowsSavedCredentialRequired { get; init; }
    public bool WindowsProfilesDenied { get; init; }
    public WindowsCredentialReview[] WindowsCredentialReviews { get; init; } = [];
    public bool WindowsProfilesUnavailable { get; init; }
    public WindowsCredentialOption[] WindowsCredentials { get; init; } = [];
    public string? ManagedSignInHostStatus { get; init; }
}

public sealed record RemoteSupportV3Availability(bool Available, string? UnavailableReason);

public sealed record RemoteSupportV3TargetChoice(int WindowsSessionId, string Label)
{
    // Only returned by the enrollment administration endpoint.
    public string? EnrollmentLogonFingerprint { get; init; }
}

public sealed record WindowsCredentialOption(Guid Id, string DisplayName, long Revision)
{
    public SecretProviderKind? Provider { get; init; }
}

public sealed record WindowsCredentialReview(Guid Id, string DisplayName, string[] Reasons);

public sealed record RemoteSupportV3OpenRequest(
    Guid RequestId, int WindowsSessionId, long InventoryGeneration, string Reason, Guid? ViewerInstance = null)
{
    public RemoteSupportV3AccessMode AccessMode { get; init; }
    public Guid? WindowsProfileId { get; init; }
    public long? WindowsProfileRevision { get; init; }
    public string? ExpectedLogonFingerprint { get; init; }
}

public sealed record RemoteSupportV3EnrollDesktopRequest(int WindowsSessionId, long InventoryGeneration,
    string CustomerApprovalReference, bool AllowControl, DateTimeOffset ExpiresAtUtc, Guid? ExpectedEnrollmentId)
{
    public string? ExpectedLogonFingerprint { get; init; }
    public bool AllowAllDisplays { get; init; }
}

public sealed record RemoteSupportV3DesktopEnrollmentView(Guid Id, int WindowsSessionId, bool AllowControl,
    DateTimeOffset ExpiresAtUtc)
{
    public bool AccountBound { get; init; }
    public string? ApprovedBy { get; init; }
    public string? CustomerApprovalReference { get; init; }
    public DateTimeOffset? ApprovedAtUtc { get; init; }
    public bool AllowAllDisplays { get; init; }
}

public sealed record RemoteSupportV3DesktopEnrollmentState(RemoteSupportV3DesktopEnrollmentView? Enrollment,
    long InventoryGeneration, IReadOnlyList<RemoteSupportV3TargetChoice> Targets);

public sealed record RemoteSupportV3SessionView(
    Guid Id, string State, string? ReasonCode, DateTimeOffset ExpiresAtUtc, DateTimeOffset ConsentDeadlineUtc,
    DateTimeOffset? CreatedAtUtc = null, DateTimeOffset? ReconnectDeadlineUtc = null, long RouteEpoch = 0,
    DateTimeOffset? EndedAtUtc = null, bool ControlAvailable = false)
{
    public string? ControlUnavailableReason { get; init; }
    public RemoteSupportV3AccessMode AccessMode { get; init; }
}

public sealed record RemoteSupportV3HistoryEntry(
    Guid Id, string State, string? Reason, string? Outcome, DateTimeOffset StartedAtUtc, DateTimeOffset? EndedAtUtc);

public sealed record RemoteSupportV3ViewerTicket(string Ticket)
{
    public override string ToString() => nameof(RemoteSupportV3ViewerTicket);
}
