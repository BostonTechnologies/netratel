using NetRatel.Shared.Contracts.RemoteSupport;

namespace NetRatel.Application.RemoteSupport;

/// <summary>Read-only access to the historical Remote Support projection and audit.</summary>
public interface IRemoteSupportLifecycleStore
{
    Task<RemoteSupportSessionSnapshot?> LoadAsync(
        RemoteSupportSessionKey session,
        CancellationToken cancellationToken);

    Task<IReadOnlyList<RemoteSupportAuditEvent>> ReadAuditAsync(
        RemoteSupportSessionKey session,
        long afterAuditSequence,
        CancellationToken cancellationToken);
}
