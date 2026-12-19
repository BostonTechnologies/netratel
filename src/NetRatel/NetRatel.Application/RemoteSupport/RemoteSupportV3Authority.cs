using System.Text.Json;
using NetRatel.Shared.Contracts.RemoteSupport;

namespace NetRatel.Application.RemoteSupport;

public sealed record RemoteSupportV3Operator(string Subject, string LoginSession)
{
    public override string ToString() => nameof(RemoteSupportV3Operator);
}

public sealed record RemoteSupportV3Agent(Guid ConnectionId, long ConnectionEpoch);

public sealed record RemoteSupportV3Target(int WindowsSessionId, string LogonFingerprint, long InventoryGeneration)
{
    public override string ToString() => nameof(RemoteSupportV3Target);
}

public sealed record RemoteSupportV3Route(Guid Owner, long Epoch, DateTimeOffset ExpiresAtUtc);

public sealed record RemoteSupportV3Controller(Guid Id, bool Granted, DateTimeOffset ExpiresAtUtc);

public enum RemoteSupportV3State
{
    AwaitingConsent,
    Preparing,
    AwaitingFirstFrame,
    Viewing,
    Suspended,
    Ended,
    Denied,
    Failed,
    Expired
}

public sealed record RemoteSupportV3Session(
    RemoteSupportSessionKey Key,
    Guid OpenRequestId,
    RemoteSupportV3Operator Operator,
    RemoteSupportV3Agent Agent,
    RemoteSupportV3Target Target,
    string Reason,
    RemoteSupportV3State State,
    long Revision,
    DateTimeOffset CreatedAtUtc,
    DateTimeOffset UpdatedAtUtc,
    DateTimeOffset ExpiresAtUtc,
    DateTimeOffset ConsentDeadlineUtc,
    long RouteEpoch = 0,
    RemoteSupportV3Route? Route = null,
    DateTimeOffset? ReconnectDeadlineUtc = null,
    string? FailureCode = null,
    RemoteSupportV3Controller? Controller = null)
{
    public const int ContractVersion = 3;
    public const int MaxReasonLength = 256;
    public const int MaximumActiveSessions = 8;
    public const int MaximumActiveSessionsPerTenant = 2;
    public static readonly TimeSpan PreparationAllowance = TimeSpan.FromSeconds(15);
    public static readonly TimeSpan MetadataRetention = TimeSpan.FromDays(30);
    public Guid? ManagedDesktopEnrollmentId { get; init; }

    public bool IsTerminal => State is RemoteSupportV3State.Ended or RemoteSupportV3State.Denied
        or RemoteSupportV3State.Failed or RemoteSupportV3State.Expired;

    public override string ToString() => $"RemoteSupportV3Session ({State}, revision {Revision})";
}

public sealed record RemoteSupportV3Policy(RemoteSupportAccessMode Mode = RemoteSupportAccessMode.Disabled)
{
    public TimeSpan Lifetime { get; init; } = TimeSpan.FromMinutes(30);
    public TimeSpan ConsentTimeout { get; init; } = TimeSpan.FromMinutes(2);
    public TimeSpan ReconnectGrace { get; init; } = TimeSpan.FromSeconds(60);
    public TimeSpan RouteLease { get; init; } = TimeSpan.FromSeconds(10);
    public RemoteSupportV3ManagedDesktopEnrollment? ManagedDesktop { get; init; }

    public bool IsValid =>
        Lifetime >= TimeSpan.FromMinutes(1) && Lifetime <= TimeSpan.FromMinutes(30) &&
        ConsentTimeout >= TimeSpan.FromSeconds(10) && ConsentTimeout <= Lifetime &&
        ReconnectGrace >= TimeSpan.Zero && ReconnectGrace <= TimeSpan.FromSeconds(60) &&
        RouteLease >= TimeSpan.FromSeconds(2) && RouteLease <= TimeSpan.FromSeconds(15);

    public bool AllowsView => IsValid && Mode is RemoteSupportAccessMode.ViewOnly or RemoteSupportAccessMode.AttendedControl;
    public bool AllowsControl => IsValid && Mode == RemoteSupportAccessMode.AttendedControl;
    public bool AllowsViewFor(Guid? enrollmentId, RemoteSupportV3Target target, DateTimeOffset now) =>
        enrollmentId is { } id ? IsValid && ManagedDesktop?.Matches(id, target, now) == true : AllowsView;

    public bool AllowsOpen(OpenRemoteSupportV3 request, DateTimeOffset now) =>
        AllowsViewFor(request.ManagedDesktopEnrollmentId, request.Target, now) &&
        (request.ManagedDesktopEnrollmentId is null || ManagedDesktop?.MatchesAccount(request.ManagedDesktopAccountFingerprint) == true);

    public bool AllowsControlFor(RemoteSupportV3Session session, DateTimeOffset now) =>
        session.ManagedDesktopEnrollmentId is { } id
            ? IsValid && ManagedDesktop is { AllowControl: true } enrollment && enrollment.Matches(id, session.Target, now)
            : AllowsControl;

    public static bool IsDeviceMode(RemoteSupportAccessMode mode) => mode is
        RemoteSupportAccessMode.Disabled or RemoteSupportAccessMode.ViewOnly or RemoteSupportAccessMode.AttendedControl;

    public static RemoteSupportAccessMode EffectiveMode(RemoteSupportAccessMode tenant, RemoteSupportAccessMode? device)
    {
        if (!Enum.IsDefined(tenant) || device is { } mode && !IsDeviceMode(mode))
            return RemoteSupportAccessMode.Disabled;

        return tenant switch
        {
            RemoteSupportAccessMode.AllDevicesViewOnly => RemoteSupportAccessMode.ViewOnly,
            RemoteSupportAccessMode.AllDevicesAttendedControl => RemoteSupportAccessMode.AttendedControl,
            RemoteSupportAccessMode.SelectedDevicesOnly => device ?? RemoteSupportAccessMode.Disabled,
            _ => (RemoteSupportAccessMode)Math.Min((short)tenant, (short)(device ?? tenant))
        };
    }
}

public sealed record RemoteSupportV3ManagedDesktopEnrollment(Guid Id, int WindowsSessionId, string LogonFingerprint,
    bool AllowControl, DateTimeOffset ExpiresAtUtc)
{
    public const int MaximumJsonLength = 1024;

    public int TenantId { get; init; }
    public Guid AgentId { get; init; }
    public string? AccountFingerprint { get; init; }
    public string? ApprovedBy { get; init; }
    public string? CustomerApprovalReference { get; init; }
    public DateTimeOffset? ApprovedAtUtc { get; init; }
    public bool AllowAllDisplays { get; init; }

    public bool Matches(Guid id, RemoteSupportV3Target target, DateTimeOffset now) =>
        id != Guid.Empty && Id == id && now < ExpiresAtUtc && MatchesLogon(target.WindowsSessionId, target.LogonFingerprint);

    public bool MatchesLogon(int windowsSessionId, string logonFingerprint) =>
        AccountFingerprint is not null || (WindowsSessionId == windowsSessionId && LogonFingerprint == logonFingerprint);

    public bool MatchesAccount(string? fingerprint) => AccountFingerprint is null || AccountFingerprint == fingerprint;

    public static RemoteSupportV3ManagedDesktopEnrollment? ReadForClient(string? json, int tenantId, Guid agentId) =>
        Read(json) is { } enrollment && (enrollment.AccountFingerprint is null ||
            (enrollment.TenantId == tenantId && enrollment.AgentId == agentId)) ? enrollment : null;

    public static RemoteSupportV3ManagedDesktopEnrollment? Read(string? json)
    {
        if (json is not { Length: > 0 and <= MaximumJsonLength }) return null;
        try
        {
            var enrollment = JsonSerializer.Deserialize<RemoteSupportV3ManagedDesktopEnrollment>(json);
            return enrollment is { WindowsSessionId: > 0 } &&
                enrollment.Id != Guid.Empty && RemoteSupportV3Protocol.ValidFingerprint(enrollment.LogonFingerprint) &&
                (enrollment.AccountFingerprint is null || IsAccountEnrollment(enrollment))
                ? enrollment : null;
        }
        catch (JsonException)
        {
            // An incomplete or corrupt enrollment grants no access.
            return null;
        }
    }

    private static bool IsAccountEnrollment(RemoteSupportV3ManagedDesktopEnrollment enrollment) =>
        RemoteSupportV3Protocol.ValidFingerprint(enrollment.AccountFingerprint) && enrollment.TenantId > 0 &&
        enrollment.AgentId != Guid.Empty && enrollment.ApprovedAtUtc is { } approvedAt && approvedAt < enrollment.ExpiresAtUtc &&
        RemoteSupportV3Protocol.ValidText(enrollment.ApprovedBy, 128) &&
        RemoteSupportV3Protocol.ValidText(enrollment.CustomerApprovalReference, 120);

    public override string ToString() => nameof(RemoteSupportV3ManagedDesktopEnrollment);
}

public interface IRemoteSupportV3PolicySource
{
    Task<RemoteSupportV3Policy> ReadAsync(int tenantId, Guid agentId, CancellationToken cancellationToken);
}

public sealed record OpenRemoteSupportV3(
    int TenantId,
    Guid AgentId,
    Guid RequestId,
    RemoteSupportV3Operator Operator,
    RemoteSupportV3Agent Agent,
    RemoteSupportV3Target Target,
    string Reason)
{
    public Guid? ManagedDesktopEnrollmentId { get; init; }
    public string? ManagedDesktopAccountFingerprint { get; init; }
    public override string ToString() => nameof(OpenRemoteSupportV3);
}

public enum RemoteSupportV3AgentAction
{
    AllowView,
    DenyView,
    Ready,
    Suspend,
    Reconnect,
    Stop,
    Fail,
    ManagedReady
}

public enum RemoteSupportV3RelayAction
{
    Acquire,
    Renew,
    FirstRender,
    Disconnect,
    DetachBeforeRoute,
    ResumeBeforeRoute
}

public abstract record RemoteSupportV3Change(RemoteSupportSessionKey Session, Guid RequestId);

public sealed record RemoteSupportV3AgentChange(
    RemoteSupportSessionKey Session, Guid RequestId, RemoteSupportV3Agent Agent,
    RemoteSupportV3Target Target, RemoteSupportV3AgentAction Action, string? FailureCode = null) : RemoteSupportV3Change(Session, RequestId);

// FirstRender is accepted from the owning relay after it verifies the browser's acknowledgement of a delivered frame.
public sealed record RemoteSupportV3RelayChange(
    RemoteSupportSessionKey Session, Guid RequestId, Guid Owner, long Epoch, RemoteSupportV3RelayAction Action)
    : RemoteSupportV3Change(Session, RequestId);

public sealed record StopRemoteSupportV3(
    RemoteSupportSessionKey Session, Guid RequestId, RemoteSupportV3Operator Operator, string? ReasonCode = null)
    : RemoteSupportV3Change(Session, RequestId);

public sealed record TerminateRemoteSupportV3(
    RemoteSupportSessionKey Session, Guid RequestId, string AdministratorId)
    : RemoteSupportV3Change(Session, RequestId);

public abstract record RemoteSupportV3ControlChange(
    RemoteSupportSessionKey Session, Guid RequestId, Guid Owner, long Epoch)
    : RemoteSupportV3Change(Session, RequestId);

public sealed record RequestRemoteSupportV3Control(
    RemoteSupportSessionKey Session, Guid RequestId, Guid Owner, long Epoch, RemoteSupportV3Operator Operator)
    : RemoteSupportV3ControlChange(Session, RequestId, Owner, Epoch);

public sealed record DecideRemoteSupportV3Control(
    RemoteSupportSessionKey Session, Guid RequestId, Guid Owner, long Epoch, Guid ControllerId,
    RemoteSupportV3Agent Agent, RemoteSupportV3Target Target, bool Allowed)
    : RemoteSupportV3ControlChange(Session, RequestId, Owner, Epoch);

public sealed record ReleaseRemoteSupportV3Control(
    RemoteSupportSessionKey Session, Guid RequestId, Guid Owner, long Epoch, Guid ControllerId)
    : RemoteSupportV3ControlChange(Session, RequestId, Owner, Epoch);

public enum RemoteSupportV3Disposition
{
    Applied,
    Duplicate,
    Missing,
    Rejected,
    Conflict,
    TargetBusy,
    CapacityReached
}

public sealed record RemoteSupportV3Result(
    RemoteSupportV3Disposition Disposition, RemoteSupportV3Session? Session = null);

/// <summary>Trusted server-side lifecycle ingress. Adapters authenticate actors and resolve current policy before dispatch.</summary>
public interface IRemoteSupportV3Authority
{
    Task<RemoteSupportV3Result> OpenAsync(OpenRemoteSupportV3 request, CancellationToken cancellationToken);
    Task<RemoteSupportV3Session?> GetAsync(RemoteSupportSessionKey session, RemoteSupportV3Operator actor, CancellationToken cancellationToken);
    Task<RemoteSupportV3Result> ChangeAsync(RemoteSupportV3Change change, CancellationToken cancellationToken);
}

/// <summary>Metadata-only persistence for the sharded authority, implemented by the existing lifecycle store.</summary>
public interface IRemoteSupportV3LifecycleStore
{
    Task<DateTimeOffset> GetTimeAsync(CancellationToken cancellationToken);
    Task<RemoteSupportV3Session?> GetAsync(RemoteSupportSessionKey key, CancellationToken cancellationToken);
    Task<RemoteSupportV3Result> OpenAsync(RemoteSupportV3Session candidate, CancellationToken cancellationToken);
    Task<RemoteSupportV3Result> CommitAsync(RemoteSupportV3Commit commit, CancellationToken cancellationToken);
    Task<RemoteSupportSessionKey?> FindExpiredReservationAsync(
        int tenantId, Guid agentId, int windowsSessionId, DateTimeOffset now, CancellationToken cancellationToken);
}

public sealed record RemoteSupportV3Commit(
    RemoteSupportV3Session Before, RemoteSupportV3Session After, Guid RequestId,
    string? AuditEvent, string ActorKind, string ActorId, DateTimeOffset? ApplyBeforeUtc = null);

// Only signaling crosses the shard boundary. Process loss discards the call.
public sealed record RemoteSupportVoiceChange(RemoteSupportSessionKey Session, Guid RequestId, Guid Owner,
    long Epoch, RemoteSupportV3Operator Operator, RemoteSupportV3Agent Agent, RemoteSupportV3Target Target,
    Guid Generation, VoiceSignal? Signal) : RemoteSupportV3Change(Session, RequestId);
