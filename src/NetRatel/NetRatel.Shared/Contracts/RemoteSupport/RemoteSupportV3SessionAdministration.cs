namespace NetRatel.Shared.Contracts.RemoteSupport;

public sealed record RemoteSupportV3SessionAdministrationEntry(Guid SessionId, Guid AgentId, string AccessMode,
    string State, string? ReasonCode, DateTimeOffset StartedAtUtc, DateTimeOffset UpdatedAtUtc,
    DateTimeOffset? ExpiresAtUtc, DateTimeOffset? EndedAtUtc);

public sealed record RemoteSupportV3TerminateRequest(Guid RequestId);
