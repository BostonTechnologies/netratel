using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Threading.Channels;
using Google.Protobuf;
using Google.Protobuf.WellKnownTypes;
using NetRatel.AgentGateway.Contracts.V1;
using NetRatel.Application.Presence;
using NetRatel.Shared.Contracts.FileSystem;

namespace NetRatel.API.Gateway;

/// <summary>
/// Owns the bounded, transient transport state for one agent file stream.
/// It never persists file bytes or paths in actor state: request metadata is
/// fenced to the active presence lease and bytes remain in bounded channels.
/// </summary>
public interface IAgentFileGatewaySessionRegistry
{
    AgentFileGatewayRegistration Register(ClientKey client, Guid connectionId, ulong connectionEpoch);

    AgentFileGatewayRegistration Register(
        ClientKey client,
        Guid connectionId,
        ulong connectionEpoch,
        IReadOnlySet<string> capabilities) =>
        Register(client, connectionId, connectionEpoch);

    AgentFileGatewayRegistration Register(ClientKey client, Guid connectionId, ulong connectionEpoch,
        IReadOnlySet<string> capabilities, bool provisional) => Register(client, connectionId, connectionEpoch, capabilities);

    /// <summary>
    /// Returns only bounded, transport-local readiness facts for an admitted
    /// stream. It deliberately excludes paths, requests, and transferred data.
    /// </summary>
    GatewayFileGatewayAvailability? GetAvailability(ClientKey client) => null;

    Task<IReadOnlyList<GatewayFileEntry>> ListAsync(ClientKey client, string path, int pageSize, CancellationToken cancellationToken);
    Task<IReadOnlyList<GatewayFileEntry>> RootsAsync(ClientKey client, CancellationToken cancellationToken) =>
        Task.FromException<IReadOnlyList<GatewayFileEntry>>(new AgentFileGatewayOperationException("capability_unavailable"));

    Task<IReadOnlyList<GatewayFileEntry>> RootsAsync(ClientKey client, GatewayFileAccessPolicy accessPolicy, CancellationToken cancellationToken) =>
        RootsAsync(client, cancellationToken);

    Task<IReadOnlyList<GatewayFileEntry>> ListAsync(
        ClientKey client,
        string path,
        int pageSize,
        GatewayFileAccessPolicy accessPolicy,
        CancellationToken cancellationToken) =>
        ListAsync(client, path, pageSize, cancellationToken);

    Task<GatewayFileReadOperation> ReadAsync(ClientKey client, string path, CancellationToken cancellationToken);

    Task<GatewayFileReadOperation> ReadAsync(
        ClientKey client,
        string path,
        GatewayFileAccessPolicy accessPolicy,
        CancellationToken cancellationToken) =>
        ReadAsync(client, path, cancellationToken);

    Task<GatewayFileMetadata> StatAsync(ClientKey client, string path, CancellationToken cancellationToken) =>
        Task.FromException<GatewayFileMetadata>(new AgentFileGatewayOperationException("capability_unavailable"));

    Task<GatewayFileMetadata> StatAsync(
        ClientKey client,
        string path,
        GatewayFileAccessPolicy accessPolicy,
        CancellationToken cancellationToken) =>
        StatAsync(client, path, cancellationToken);

    Task CreateDirectoryAsync(ClientKey client, string path, CancellationToken cancellationToken) =>
        Task.FromException(new AgentFileGatewayOperationException("capability_unavailable"));

    Task CreateDirectoryAsync(
        ClientKey client,
        string path,
        GatewayFileAccessPolicy accessPolicy,
        CancellationToken cancellationToken) =>
        CreateDirectoryAsync(client, path, cancellationToken);

    Task DeleteAsync(ClientKey client, string path, CancellationToken cancellationToken) =>
        Task.FromException(new AgentFileGatewayOperationException("capability_unavailable"));

    Task DeleteAsync(
        ClientKey client,
        string path,
        GatewayFileAccessPolicy accessPolicy,
        CancellationToken cancellationToken) =>
        DeleteAsync(client, path, cancellationToken);

    Task DeleteDirectoryAsync(ClientKey client, string path, GatewayFileAccessPolicy accessPolicy, CancellationToken cancellationToken) =>
        Task.FromException(new AgentFileGatewayOperationException("capability_unavailable"));

    Task CopyAsync(
        ClientKey client,
        string sourcePath,
        string destinationPath,
        GatewayFileMoveCopyAccessPolicy accessPolicy,
        CancellationToken cancellationToken) =>
        Task.FromException(new AgentFileGatewayOperationException("capability_unavailable"));

    Task MoveAsync(
        ClientKey client,
        string sourcePath,
        string destinationPath,
        GatewayFileMoveCopyAccessPolicy accessPolicy,
        CancellationToken cancellationToken) =>
        Task.FromException(new AgentFileGatewayOperationException("capability_unavailable"));

    Task WriteAsync(ClientKey client, string path, Stream source, CancellationToken cancellationToken);

    Task WriteAsync(
        ClientKey client,
        string path,
        Stream source,
        GatewayFileAccessPolicy accessPolicy,
        CancellationToken cancellationToken) =>
        WriteAsync(client, path, source, cancellationToken);

    Task<long> MutateEntryAsync(ClientKey client, string operation, string path, string? destinationPath,
        GatewayFileAccessPolicy accessPolicy, GatewayFileMoveCopyAccessPolicy? movePolicy, CancellationToken cancellationToken) =>
        Task.FromException<long>(new AgentFileGatewayOperationException("capability_unavailable"));

    Task<GatewayFileReadOperation> ReadRangeAsync(ClientKey client, string path, long offset, long length,
        string expectedVersion, CancellationToken cancellationToken) =>
        Task.FromException<GatewayFileReadOperation>(new AgentFileGatewayOperationException("capability_unavailable"));

    Task WriteConditionalAsync(ClientKey client, string path, Stream source, bool createOnly, string expectedVersion,
        CancellationToken cancellationToken) =>
        Task.FromException(new AgentFileGatewayOperationException("capability_unavailable"));

    Task<GatewayFileReadOperation> ReadRangeAsync(ClientKey client, string path, long offset, long length,
        string expectedVersion, GatewayFileAccessPolicy accessPolicy, CancellationToken cancellationToken) =>
        ReadRangeAsync(client, path, offset, length, expectedVersion, cancellationToken);

    Task WriteConditionalAsync(ClientKey client, string path, Stream source, bool createOnly, string expectedVersion,
        GatewayFileAccessPolicy accessPolicy, CancellationToken cancellationToken) =>
        WriteConditionalAsync(client, path, source, createOnly, expectedVersion, cancellationToken);

    bool TryAccept(ClientKey client, FileRequestAccepted accepted);

    bool TryAddPage(ClientKey client, FileListPage page);

    Task<bool> TryAddReadChunkAsync(ClientKey client, FileTransferChunk chunk, CancellationToken cancellationToken);

    bool TrySetMetadata(ClientKey client, FileMetadata metadata) => false;

    bool TryComplete(ClientKey client, FileRequestCompleted completed);

    bool TryFail(ClientKey client, FileRequestFailed failed);
}

internal interface IAgentFileRegistrationBoundReads
{
    GatewayFileGatewayAvailability GetAvailability(ClientKey client, Guid registration);
    Task<IReadOnlyList<GatewayFileEntry>> RootsAsync(ClientKey client, Guid registration,
        GatewayFileAccessPolicy? accessPolicy, CancellationToken cancellationToken);
    Task<IReadOnlyList<GatewayFileEntry>> ListAsync(ClientKey client, Guid registration, string path, int pageSize,
        GatewayFileAccessPolicy? accessPolicy, CancellationToken cancellationToken);
    Task<GatewayFileMetadata> StatAsync(ClientKey client, Guid registration, string path,
        GatewayFileAccessPolicy? accessPolicy, CancellationToken cancellationToken);
    Task<GatewayFileReadOperation> ReadAsync(ClientKey client, Guid registration, string path,
        GatewayFileAccessPolicy? accessPolicy, CancellationToken cancellationToken);
    Task<GatewayFileReadOperation> ReadRangeAsync(ClientKey client, Guid registration, string path, long offset, long length,
        string expectedVersion, GatewayFileAccessPolicy? accessPolicy, CancellationToken cancellationToken);
}

// Call under the current shared lease fence. The outer task admits the native
// request; the inner task completes after the agent reports its outcome.
internal interface IAgentFileRegistrationBoundMutations
{
    Task<Task> CreateDirectoryAsync(ClientKey client, Guid registration, string path, GatewayFileAccessPolicy policy, CancellationToken token);
    Task<Task> DeleteAsync(ClientKey client, Guid registration, string path, GatewayFileAccessPolicy policy, CancellationToken token);
    Task<Task> WriteAsync(ClientKey client, Guid registration, string path, Stream source, GatewayFileAccessPolicy? policy, CancellationToken token);
    Task<Task> CopyAsync(ClientKey client, Guid registration, string source, string destination, GatewayFileMoveCopyAccessPolicy policy, CancellationToken token);
    Task<Task> MoveAsync(ClientKey client, Guid registration, string source, string destination, GatewayFileMoveCopyAccessPolicy policy, CancellationToken token);
    Task<Task<long>> MutateEntryAsync(ClientKey client, Guid registration, string operation, string path, string? destinationPath, GatewayFileAccessPolicy policy, GatewayFileMoveCopyAccessPolicy? movePolicy, CancellationToken token);
    Task<Task> DeleteDirectoryAsync(ClientKey client, Guid registration, string path, GatewayFileAccessPolicy policy, CancellationToken token);
    Task<Task> WriteConditionalAsync(ClientKey client, Guid registration, string path, Stream source, bool createOnly, string expectedVersion, GatewayFileAccessPolicy? policy, CancellationToken token);
}

public sealed record GatewayFileEntry(string Name, string FullPath, bool IsDirectory, long SizeBytes)
{
    public DateTimeOffset? CreatedUtc { get; init; }
    public DateTimeOffset? LastModifiedUtc { get; init; }
}

/// <summary>
/// Bounded metadata for one canonical file or directory. It intentionally
/// excludes file content and content hashes so a stat request never turns
/// into an unbounded read on the admitted agent.
/// </summary>
public sealed record GatewayFileMetadata(
    string FullPath,
    bool IsDirectory,
    long SizeBytes,
    DateTimeOffset LastModifiedUtc,
    string MimeType)
{
    public DateTimeOffset? CreatedUtc { get; init; }
    public string ObservedVersion { get; init; } = string.Empty;
}

/// <summary>
/// Server-issued physical-root constraint for an operator-policy file request.
/// It is carried over the authenticated gateway stream so the agent can reject
/// link and reparse-point escapes at the only machine able to resolve them.
/// </summary>
public sealed record GatewayFileAccessPolicy(IReadOnlyList<string> AllowedRoots)
{
    // Only the RBAC-authorized human-account REST surface selects this mode.
    // All existing policy/credential callers remain instance-root constrained.
    public bool UseNativeRoots { get; init; }
    public static GatewayFileAccessPolicy Interactive { get; } = new([]) { UseNativeRoots = true };
}

/// <summary>
/// Bounded readiness facts for one active file gateway stream. Connection IDs
/// remain server-local; callers receive only whether they match presence.
/// </summary>
public sealed record GatewayFileGatewayAvailability(
    Guid ConnectionId,
    ulong ConnectionEpoch,
    IReadOnlyList<string> NegotiatedCapabilities,
    DateTimeOffset RegisteredAtUtc)
{
    public Guid? RegistrationId { get; init; }
}

/// <summary>
/// Server-issued, independently constrained roots for a dual-path operation.
/// Copy reads only from <see cref="SourceAllowedRoots"/> and writes only to
/// <see cref="DestinationAllowedRoots"/>. Move constrains both ends to write
/// roots because it removes the source after creating the destination.
/// </summary>
public sealed record GatewayFileMoveCopyAccessPolicy(
    IReadOnlyList<string> SourceAllowedRoots,
    IReadOnlyList<string> DestinationAllowedRoots);

public sealed class AgentFileGatewaySessionUnavailableException(ClientKey client, string code = "file_gateway_session_unavailable")
    : InvalidOperationException($"No active file gateway session exists for tenant {client.TenantId}, agent {client.AgentId:D}. Reason: {code}.")
{
    public string Code { get; } = code;
}

/// <summary>
/// A non-sensitive filesystem outcome reported by the admitted remote client.
/// The code is safe to surface to an operator at the API edge.
/// </summary>
public sealed class AgentFileGatewayOperationException(string code, long affectedEntries = 0)
    : InvalidOperationException($"The remote file operation failed: {code}.")
{
    public string Code { get; } = string.IsNullOrWhiteSpace(code) ? "operation_failed" : code;
    public long AffectedEntries { get; } = affectedEntries;
}

public sealed class AgentFileGatewaySessionRegistry(IClientPresenceRouter presenceRouter, IConfiguration? configuration = null)
    : IAgentFileGatewaySessionRegistry, IAgentFileRegistrationBoundReads, IAgentFileRegistrationBoundMutations
{
    private const int MaximumPageSize = 256;
    private readonly IReadOnlyList<string> _configuredRoots = GatewayFileRootPolicy.ReadConfiguredRoots(configuration);
    private readonly ConcurrentDictionary<ClientKey, AgentFileGatewaySession> _sessions = new();
    private readonly object _registrationGate = new();

    public AgentFileGatewayRegistration Register(ClientKey client, Guid connectionId, ulong connectionEpoch) =>
        Register(client, connectionId, connectionEpoch, new HashSet<string>(StringComparer.Ordinal));

    public AgentFileGatewayRegistration Register(
        ClientKey client,
        Guid connectionId,
        ulong connectionEpoch,
        IReadOnlySet<string> capabilities) => Register(client, connectionId, connectionEpoch, capabilities, provisional: false);

    public AgentFileGatewayRegistration Register(ClientKey client, Guid connectionId, ulong connectionEpoch,
        IReadOnlySet<string> capabilities, bool provisional)
    {
        var session = new AgentFileGatewaySession(
            client,
            connectionId,
            connectionEpoch,
            presenceRouter,
            _configuredRoots,
            capabilities.Contains("file-policy-roots-v1"),
            capabilities.Contains("file-stat-v1"),
            capabilities.Contains("file-create-directory-v1"),
            capabilities.Contains("file-delete-v1"),
            capabilities.Contains("file-copy-v1"),
            capabilities.Contains("file-move-v1"),
            NormalizeCapabilities(capabilities));
        if (!provisional) session.Activate();

        // A transport reconnect can overlap a server-side stream teardown.
        // Replace the old instance atomically, fail only its pending work, and
        // never let its eventual Dispose remove the newer registration.
        lock (_registrationGate)
        while (true)
        {
            if (_sessions.TryAdd(client, session))
            {
                return CreateRegistration(client, session);
            }

            if (!_sessions.TryGetValue(client, out var previous))
            {
                continue;
            }

            if (!GatewaySessionRegistrationFence.CanReplace(
                    connectionId,
                    connectionEpoch,
                    previous.ConnectionId,
                    previous.ConnectionEpoch))
            {
                session.Complete("file_gateway_session_fenced");
                throw new AgentGatewayRegistrationFencedException();
            }

            if (_sessions.TryUpdate(client, session, previous))
            {
                previous.Complete("file_gateway_session_replaced");
                return CreateRegistration(client, session);
            }
        }
    }

    public GatewayFileGatewayAvailability? GetAvailability(ClientKey client) =>
        _sessions.TryGetValue(client, out var session) && session.IsActive
            ? session.Availability
            : null;

    public Task<IReadOnlyList<GatewayFileEntry>> ListAsync(ClientKey client, string path, int pageSize, CancellationToken cancellationToken) =>
        GetSession(client).ListAsync(path, Math.Clamp(pageSize, 1, MaximumPageSize), cancellationToken);
    public Task<IReadOnlyList<GatewayFileEntry>> RootsAsync(ClientKey client, CancellationToken cancellationToken) =>
        GetSession(client).RootsAsync(null, cancellationToken);

    public Task<IReadOnlyList<GatewayFileEntry>> RootsAsync(ClientKey client, GatewayFileAccessPolicy accessPolicy, CancellationToken cancellationToken) =>
        GetSession(client).RootsAsync(accessPolicy, cancellationToken);

    public Task<IReadOnlyList<GatewayFileEntry>> ListAsync(
        ClientKey client,
        string path,
        int pageSize,
        GatewayFileAccessPolicy accessPolicy,
        CancellationToken cancellationToken) =>
        GetSession(client).ListAsync(path, Math.Clamp(pageSize, 1, MaximumPageSize), accessPolicy, cancellationToken);

    public Task<GatewayFileReadOperation> ReadAsync(ClientKey client, string path, CancellationToken cancellationToken) =>
        GetSession(client).ReadAsync(path, cancellationToken);

    public Task<GatewayFileReadOperation> ReadAsync(
        ClientKey client,
        string path,
        GatewayFileAccessPolicy accessPolicy,
        CancellationToken cancellationToken) =>
        GetSession(client).ReadAsync(path, accessPolicy, cancellationToken);

    public Task<GatewayFileMetadata> StatAsync(ClientKey client, string path, CancellationToken cancellationToken) =>
        GetSession(client).StatAsync(path, cancellationToken);

    public Task<GatewayFileMetadata> StatAsync(
        ClientKey client,
        string path,
        GatewayFileAccessPolicy accessPolicy,
        CancellationToken cancellationToken) =>
        GetSession(client).StatAsync(path, accessPolicy, cancellationToken);

    public Task CreateDirectoryAsync(ClientKey client, string path, CancellationToken cancellationToken) =>
        GetSession(client).CreateDirectoryAsync(path, cancellationToken);

    public Task CreateDirectoryAsync(
        ClientKey client,
        string path,
        GatewayFileAccessPolicy accessPolicy,
        CancellationToken cancellationToken) =>
        GetSession(client).CreateDirectoryAsync(path, accessPolicy, cancellationToken);

    public Task DeleteAsync(ClientKey client, string path, CancellationToken cancellationToken) =>
        GetSession(client).DeleteAsync(path, cancellationToken);

    public Task DeleteAsync(
        ClientKey client,
        string path,
        GatewayFileAccessPolicy accessPolicy,
        CancellationToken cancellationToken) =>
        GetSession(client).DeleteAsync(path, accessPolicy, cancellationToken);

    public Task DeleteDirectoryAsync(ClientKey client, string path, GatewayFileAccessPolicy accessPolicy, CancellationToken cancellationToken) =>
        GetSession(client).DeleteDirectoryAsync(path, accessPolicy, cancellationToken);

    public Task CopyAsync(
        ClientKey client,
        string sourcePath,
        string destinationPath,
        GatewayFileMoveCopyAccessPolicy accessPolicy,
        CancellationToken cancellationToken) =>
        GetSession(client).CopyAsync(sourcePath, destinationPath, accessPolicy, cancellationToken);

    public Task MoveAsync(
        ClientKey client,
        string sourcePath,
        string destinationPath,
        GatewayFileMoveCopyAccessPolicy accessPolicy,
        CancellationToken cancellationToken) =>
        GetSession(client).MoveAsync(sourcePath, destinationPath, accessPolicy, cancellationToken);

    public Task WriteAsync(ClientKey client, string path, Stream source, CancellationToken cancellationToken) =>
        GetSession(client).WriteAsync(path, source, cancellationToken);

    public Task WriteAsync(
        ClientKey client,
        string path,
        Stream source,
        GatewayFileAccessPolicy accessPolicy,
        CancellationToken cancellationToken) =>
        GetSession(client).WriteAsync(path, source, accessPolicy, cancellationToken);

    public bool TryAccept(ClientKey client, FileRequestAccepted accepted) =>
        _sessions.TryGetValue(client, out var session) && session.TryAccept(accepted);

    public Task<long> MutateEntryAsync(ClientKey client, string operation, string path, string? destinationPath,
        GatewayFileAccessPolicy accessPolicy, GatewayFileMoveCopyAccessPolicy? movePolicy, CancellationToken cancellationToken) =>
        GetSession(client).MutateEntryAsync(operation, path, destinationPath, accessPolicy, movePolicy, cancellationToken);

    public Task<GatewayFileReadOperation> ReadRangeAsync(ClientKey client, string path, long offset, long length,
        string expectedVersion, CancellationToken cancellationToken) =>
        GetSession(client).ReadRangeAsync(path, offset, length, expectedVersion, null, cancellationToken);

    public Task<GatewayFileReadOperation> ReadRangeAsync(ClientKey client, string path, long offset, long length,
        string expectedVersion, GatewayFileAccessPolicy accessPolicy, CancellationToken cancellationToken) =>
        GetSession(client).ReadRangeAsync(path, offset, length, expectedVersion, accessPolicy, cancellationToken);

    public Task WriteConditionalAsync(ClientKey client, string path, Stream source, bool createOnly, string expectedVersion,
        CancellationToken cancellationToken) =>
        WriteConditionalCoreAsync(client, path, source, createOnly, expectedVersion, false, cancellationToken);

    public Task WriteConditionalAsync(ClientKey client, string path, Stream source, bool createOnly, string expectedVersion,
        GatewayFileAccessPolicy accessPolicy, CancellationToken cancellationToken) =>
        WriteConditionalCoreAsync(client, path, source, createOnly, expectedVersion, accessPolicy.UseNativeRoots, cancellationToken);

    private Task WriteConditionalCoreAsync(ClientKey client, string path, Stream source, bool createOnly, string expectedVersion,
        bool useNativeRoots, CancellationToken cancellationToken)
    {
        if (!RemoteFilePath.TryGetDirectoryParent(path, out var parent))
            throw new AgentFileGatewayOperationException("protected_path");
        return GetSession(client).WriteAsync(path, source, new([parent]) { UseNativeRoots = useNativeRoots }, cancellationToken, new FileRequestDispatch
        { CreateOnly = createOnly, ExpectedVersion = expectedVersion });
    }

    public bool TryAddPage(ClientKey client, FileListPage page) =>
        _sessions.TryGetValue(client, out var session) && session.TryAddPage(page);

    public Task<bool> TryAddReadChunkAsync(ClientKey client, FileTransferChunk chunk, CancellationToken cancellationToken) =>
        _sessions.TryGetValue(client, out var session)
            ? session.TryAddReadChunkAsync(chunk, cancellationToken)
            : Task.FromResult(false);

    public bool TrySetMetadata(ClientKey client, FileMetadata metadata) =>
        _sessions.TryGetValue(client, out var session) && session.TrySetMetadata(metadata);

    public bool TryComplete(ClientKey client, FileRequestCompleted completed) =>
        _sessions.TryGetValue(client, out var session) && session.TryComplete(completed);

    public bool TryFail(ClientKey client, FileRequestFailed failed) =>
        _sessions.TryGetValue(client, out var session) && session.TryFail(failed);

    private AgentFileGatewayRegistration CreateRegistration(ClientKey client, AgentFileGatewaySession session) =>
        new(
            session.Reader,
            accepted => IsCurrent(client, session) && session.TryAccept(accepted),
            page => IsCurrent(client, session) && session.TryAddPage(page),
            (chunk, token) => IsCurrent(client, session) ? session.TryAddReadChunkAsync(chunk, token) : Task.FromResult(false),
            metadata => IsCurrent(client, session) && session.TrySetMetadata(metadata),
            completed => IsCurrent(client, session) && session.TryComplete(completed),
            failed => IsCurrent(client, session) && session.TryFail(failed),
            () =>
            {
                lock (_registrationGate)
                {
                    ((ICollection<KeyValuePair<ClientKey, AgentFileGatewaySession>>)_sessions)
                        .Remove(new KeyValuePair<ClientKey, AgentFileGatewaySession>(client, session));
                    session.Complete("file_gateway_session_ended");
                }
            },
            () => IsCurrent(client, session),
            () => IsCurrent(client, session) && session.Activate() && IsCurrent(client, session),
            session.CompletionToken,
            session.RegistrationId);

    private bool IsCurrent(ClientKey client, AgentFileGatewaySession session) =>
        _sessions.TryGetValue(client, out var current) && ReferenceEquals(current, session) && !session.CompletionToken.IsCancellationRequested;

    private static IReadOnlyList<string> NormalizeCapabilities(IReadOnlySet<string> capabilities) =>
        capabilities
            .Where(capability => !string.IsNullOrWhiteSpace(capability) && capability.Length <= 128)
            .Distinct(StringComparer.Ordinal)
            .OrderBy(capability => capability, StringComparer.Ordinal)
            .ToArray();

    GatewayFileGatewayAvailability IAgentFileRegistrationBoundReads.GetAvailability(ClientKey client, Guid registration) =>
        GetSession(client, registration).Availability;

    Task<IReadOnlyList<GatewayFileEntry>> IAgentFileRegistrationBoundReads.RootsAsync(ClientKey client, Guid registration,
        GatewayFileAccessPolicy? accessPolicy, CancellationToken cancellationToken) =>
        GetSession(client, registration).RootsAsync(accessPolicy, cancellationToken);

    Task<IReadOnlyList<GatewayFileEntry>> IAgentFileRegistrationBoundReads.ListAsync(ClientKey client, Guid registration,
        string path, int pageSize, GatewayFileAccessPolicy? accessPolicy, CancellationToken cancellationToken) =>
        GetSession(client, registration).ListAsync(path, Math.Clamp(pageSize, 1, MaximumPageSize), accessPolicy, cancellationToken);

    Task<GatewayFileMetadata> IAgentFileRegistrationBoundReads.StatAsync(ClientKey client, Guid registration, string path,
        GatewayFileAccessPolicy? accessPolicy, CancellationToken cancellationToken) =>
        GetSession(client, registration).StatAsync(path, accessPolicy, cancellationToken);

    Task<GatewayFileReadOperation> IAgentFileRegistrationBoundReads.ReadAsync(ClientKey client, Guid registration, string path,
        GatewayFileAccessPolicy? accessPolicy, CancellationToken cancellationToken) =>
        GetSession(client, registration).ReadAsync(path, accessPolicy, cancellationToken);

    Task<GatewayFileReadOperation> IAgentFileRegistrationBoundReads.ReadRangeAsync(ClientKey client, Guid registration,
        string path, long offset, long length, string expectedVersion, GatewayFileAccessPolicy? accessPolicy,
        CancellationToken cancellationToken) =>
        GetSession(client, registration).ReadRangeAsync(path, offset, length, expectedVersion, accessPolicy, cancellationToken);

    private async Task<TTask> StartMutationAsync<TTask>(ClientKey client, Guid registration,
        Func<AgentFileGatewaySession, FileDispatchAdmission, TTask> start) where TTask : Task
    {
        var session = GetSession(client, registration);
        var admitted = new FileDispatchAdmission(frame =>
        {
            lock (_registrationGate)
            {
                if (!IsCurrent(client, session) || !session.IsActive || session.RegistrationId != registration)
                    throw new AgentFileGatewaySessionUnavailableException(client);
                if (!session.TryEnqueueDispatch(frame))
                    throw new AgentFileGatewayOperationException("file_gateway_backpressured");
            }
        });
        var operation = start(session, admitted);
        await Task.WhenAny(admitted.Started.Task, operation).ConfigureAwait(false);
        if (!admitted.Started.Task.IsCompletedSuccessfully) await operation.ConfigureAwait(false);
        return operation;
    }

    Task<Task> IAgentFileRegistrationBoundMutations.CreateDirectoryAsync(ClientKey client, Guid registration, string path,
        GatewayFileAccessPolicy policy, CancellationToken token) => StartMutationAsync(client, registration,
            (session, admission) => session.CreateDirectoryAsync(path, policy, token, admission));
    Task<Task> IAgentFileRegistrationBoundMutations.DeleteAsync(ClientKey client, Guid registration, string path,
        GatewayFileAccessPolicy policy, CancellationToken token) => StartMutationAsync(client, registration,
            (session, admission) => session.DeletePathAsync("delete", path, policy, token, admission));
    Task<Task> IAgentFileRegistrationBoundMutations.WriteAsync(ClientKey client, Guid registration, string path, Stream source,
        GatewayFileAccessPolicy? policy, CancellationToken token) => StartMutationAsync(client, registration,
            (session, admission) => session.WriteAsync(path, source, policy, token, null, admission));
    Task<Task> IAgentFileRegistrationBoundMutations.CopyAsync(ClientKey client, Guid registration, string source, string destination,
        GatewayFileMoveCopyAccessPolicy policy, CancellationToken token) => StartMutationAsync(client, registration,
            (session, admission) => session.MoveCopyBoundAsync("copy", source, destination, policy, token, admission));
    Task<Task> IAgentFileRegistrationBoundMutations.MoveAsync(ClientKey client, Guid registration, string source, string destination,
        GatewayFileMoveCopyAccessPolicy policy, CancellationToken token) => StartMutationAsync(client, registration,
            (session, admission) => session.MoveCopyBoundAsync("move", source, destination, policy, token, admission));

    Task<Task<long>> IAgentFileRegistrationBoundMutations.MutateEntryAsync(ClientKey client, Guid registration,
        string operation, string path, string? destinationPath, GatewayFileAccessPolicy policy,
        GatewayFileMoveCopyAccessPolicy? movePolicy, CancellationToken token) => StartMutationAsync(client, registration,
            (session, admission) => session.MutateEntryAsync(operation, path, destinationPath, policy, movePolicy, token, admission));

    Task<Task> IAgentFileRegistrationBoundMutations.DeleteDirectoryAsync(ClientKey client, Guid registration, string path,
        GatewayFileAccessPolicy policy, CancellationToken token) => StartMutationAsync(client, registration,
            (session, admission) => session.DeleteDirectoryAsync(path, policy, token, admission));

    Task<Task> IAgentFileRegistrationBoundMutations.WriteConditionalAsync(ClientKey client, Guid registration, string path,
        Stream source, bool createOnly, string expectedVersion, GatewayFileAccessPolicy? policy, CancellationToken token)
    {
        if (!RemoteFilePath.TryGetDirectoryParent(path, out var parent))
            throw new AgentFileGatewayOperationException("protected_path");
        return StartMutationAsync(client, registration, (session, admission) => session.WriteAsync(path, source,
            new([parent]) { UseNativeRoots = policy?.UseNativeRoots == true }, token,
            new FileRequestDispatch { CreateOnly = createOnly, ExpectedVersion = expectedVersion }, admission));
    }

    private AgentFileGatewaySession GetSession(ClientKey client, Guid? expectedRegistration = null) =>
        _sessions.TryGetValue(client, out var session) && session.IsActive &&
            (expectedRegistration is null || session.RegistrationId == expectedRegistration)
            ? session
            : throw new AgentFileGatewaySessionUnavailableException(client);
}

internal sealed class FileDispatchAdmission(Action<GatewayFileFrame> enqueue)
{
    public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public void Enqueue(GatewayFileFrame frame)
    {
        enqueue(frame);
        Started.TrySetResult();
    }
}

public sealed class AgentFileGatewayRegistration(
    ChannelReader<GatewayFileFrame> reader,
    Func<FileRequestAccepted, bool> tryAccept,
    Func<FileListPage, bool> tryAddPage,
    Func<FileTransferChunk, CancellationToken, Task<bool>> tryAddReadChunkAsync,
    Func<FileMetadata, bool> trySetMetadata,
    Func<FileRequestCompleted, bool> tryComplete,
    Func<FileRequestFailed, bool> tryFail,
    Action unregister,
    Func<bool>? isCurrent = null,
    Func<bool>? tryActivate = null,
    CancellationToken completionToken = default,
    Guid? registrationId = null) : IDisposable
{
    private int _disposed;

    public Guid RegistrationId { get; } = registrationId ?? Guid.NewGuid();
    public bool IsCurrent => Volatile.Read(ref _disposed) == 0 && (isCurrent?.Invoke() ?? true);
    public bool TryActivate() => IsCurrent && (tryActivate?.Invoke() ?? true);
    public CancellationToken CompletionToken => completionToken;
    public ChannelReader<GatewayFileFrame> Reader { get; } = reader;

    // Inbound frames are bound to this exact registration. An older stream can
    // therefore never complete requests that belong to its replacement.
    public bool TryAccept(FileRequestAccepted accepted) => tryAccept(accepted);
    public bool TryAddPage(FileListPage page) => tryAddPage(page);
    public Task<bool> TryAddReadChunkAsync(FileTransferChunk chunk, CancellationToken cancellationToken) => tryAddReadChunkAsync(chunk, cancellationToken);
    public bool TrySetMetadata(FileMetadata metadata) => trySetMetadata(metadata);
    public bool TryComplete(FileRequestCompleted completed) => tryComplete(completed);
    public bool TryFail(FileRequestFailed failed) => tryFail(failed);

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            unregister();
        }
    }
}

public sealed class GatewayFileReadOperation(
    ChannelReader<ReadOnlyMemory<byte>> chunks,
    Task completion,
    Func<string, CancellationToken, Task> cancel)
{
    public ChannelReader<ReadOnlyMemory<byte>> Chunks { get; } = chunks;
    public Task Completion { get; } = completion;
    public Task CancelAsync(string reason, CancellationToken cancellationToken) => cancel(reason, cancellationToken);
}

internal sealed class AgentFileGatewaySession(
    ClientKey client,
    Guid connectionId,
    ulong connectionEpoch,
    IClientPresenceRouter presenceRouter,
    IReadOnlyList<string> configuredRoots,
    bool supportsPolicyRoots,
    bool supportsStat,
    bool supportsCreateDirectory,
    bool supportsDelete,
    bool supportsCopy,
    bool supportsMove,
    IReadOnlyList<string> negotiatedCapabilities)
{
    private const int OutboundCapacity = 32;
    private const int ReadChunkCapacity = 8;
    private const int MaximumEntriesPerRequest = 4_096;
    private const int MaximumTransferChunkBytes = FileTransferFrameBudget.PayloadBytes;
    private readonly Channel<GatewayFileFrame> _outbound = Channel.CreateBounded<GatewayFileFrame>(
        new BoundedChannelOptions(OutboundCapacity)
        {
            FullMode = BoundedChannelFullMode.Wait,
            SingleReader = true,
            SingleWriter = false,
            AllowSynchronousContinuations = false
        });
    private readonly ConcurrentDictionary<Guid, PendingFileRequest> _requests = new();
    private SequencedFileFrameReader? _reader;
    internal static readonly TimeSpan CancellationEnqueueTimeout = TimeSpan.FromSeconds(1);
    private readonly CancellationTokenSource _completion = new();
    private int _active;
    private int _completed;
    public CancellationToken CompletionToken => _completion.Token;
    public bool IsActive => Volatile.Read(ref _active) != 0 && !CompletionToken.IsCancellationRequested;
    public bool Activate()
    {
        Volatile.Write(ref _active, 1);
        return !CompletionToken.IsCancellationRequested;
    }
    private readonly DateTimeOffset _registeredAtUtc = DateTimeOffset.UtcNow;

    public ChannelReader<GatewayFileFrame> Reader =>
        LazyInitializer.EnsureInitialized(ref _reader, () => new SequencedFileFrameReader(_outbound.Reader));
    public Guid ConnectionId => connectionId;
    public ulong ConnectionEpoch => connectionEpoch;
    public Guid RegistrationId { get; } = Guid.NewGuid();
    public GatewayFileGatewayAvailability Availability => new(connectionId, connectionEpoch, negotiatedCapabilities, _registeredAtUtc)
    {
        RegistrationId = RegistrationId
    };

    public async Task<IReadOnlyList<GatewayFileEntry>> ListAsync(string path, int pageSize, CancellationToken cancellationToken) =>
        await ListAsync(path, pageSize, null, cancellationToken).ConfigureAwait(false);

    public async Task<IReadOnlyList<GatewayFileEntry>> ListAsync(
        string path,
        int pageSize,
        GatewayFileAccessPolicy? accessPolicy,
        CancellationToken cancellationToken) =>
        await ListCoreAsync("list", path, pageSize, accessPolicy, cancellationToken).ConfigureAwait(false);

    public async Task<IReadOnlyList<GatewayFileEntry>> RootsAsync(GatewayFileAccessPolicy? accessPolicy, CancellationToken cancellationToken)
    {
        RequireCapability("file-roots-v1");
        var entries = await ListCoreAsync("roots", "/", 128, accessPolicy, cancellationToken).ConfigureAwait(false);
        // Accept only canonical volume roots from the existing roots response.
        return accessPolicy?.UseNativeRoots == true
            ? entries.Where(entry => entry.IsDirectory && GatewayFileRootPolicy.NativeVolumeCandidates.Contains(entry.FullPath, StringComparer.Ordinal))
                .DistinctBy(entry => entry.FullPath, StringComparer.OrdinalIgnoreCase).ToArray()
            : entries;
    }

    private async Task<IReadOnlyList<GatewayFileEntry>> ListCoreAsync(string operation, string path, int pageSize,
        GatewayFileAccessPolicy? accessPolicy, CancellationToken cancellationToken)
    {
        var pending = await BeginAsync(operation, path, pageSize, accessPolicy, cancellationToken).ConfigureAwait(false);
        try
        {
            await pending.Accepted.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
            await pending.Completion.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
            return pending.Entries.Values
                .OrderBy(entry => entry.IsDirectory ? 0 : 1)
                .ThenBy(entry => entry.Name, StringComparer.OrdinalIgnoreCase)
                .ToArray();
        }
        catch (OperationCanceledException)
        {
            await CancelAsync(pending, "operator_list_cancelled", CancellationToken.None).ConfigureAwait(false);
            throw;
        }
        finally
        {
            _requests.TryRemove(pending.RequestId, out _);
        }
    }

    public Task<GatewayFileReadOperation> ReadAsync(string path, CancellationToken cancellationToken) =>
        ReadAsync(path, null, cancellationToken);

    public async Task<GatewayFileReadOperation> ReadAsync(
        string path,
        GatewayFileAccessPolicy? accessPolicy,
        CancellationToken cancellationToken,
        FileRequestDispatch? options = null)
    {
        var pending = await BeginAsync("read", path, null, 0, accessPolicy, null, cancellationToken, options).ConfigureAwait(false);
        try
        {
            await pending.Accepted.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            await CancelAsync(pending, "operator_read_cancelled", CancellationToken.None).ConfigureAwait(false);
            throw;
        }
        catch
        {
            _requests.TryRemove(pending.RequestId, out _);
            throw;
        }

        return new GatewayFileReadOperation(
            pending.ReadChunks!.Reader,
            pending.Completion.Task,
            (reason, ct) => CancelAsync(pending, reason, ct));
    }

    public Task<GatewayFileReadOperation> ReadRangeAsync(string path, long offset, long length,
        string expectedVersion, GatewayFileAccessPolicy? accessPolicy, CancellationToken cancellationToken)
    {
        RequireCapability("file-read-range-v1");
        if (offset < 0 || length < 0 || offset > long.MaxValue - length || string.IsNullOrEmpty(expectedVersion))
            throw new AgentFileGatewayOperationException("invalid_range");
        return ReadAsync(path, accessPolicy, cancellationToken, new FileRequestDispatch
        { ReadOffset = offset, ReadLength = length, ExpectedVersion = expectedVersion });
    }

    public async Task<long> MutateEntryAsync(string operation, string path, string? destinationPath,
        GatewayFileAccessPolicy accessPolicy, GatewayFileMoveCopyAccessPolicy? movePolicy, CancellationToken cancellationToken,
        FileDispatchAdmission? admission = null)
    {
        RequireCapability(operation switch
        {
            "create_file" => "file-create-v1", "move_entry" => "file-move-entry-v1",
            "delete_recursive" => "file-delete-recursive-v1", _ => throw new AgentFileGatewayOperationException("invalid_dispatch")
        });
        var pending = await BeginAsync(operation, path, destinationPath, 0, accessPolicy, movePolicy, cancellationToken, admission: admission).ConfigureAwait(false);
        try
        {
            await pending.Accepted.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
            await pending.Completion.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
            return pending.AffectedEntries;
        }
        catch (OperationCanceledException)
        {
            await CancelAsync(pending, "operator_mutation_cancelled", CancellationToken.None).ConfigureAwait(false);
            // Cancellation after dispatch cannot establish whether a native mutation committed.
            throw new AgentFileGatewayOperationException("outcome_unknown", pending.AffectedEntries);
        }
        finally { _requests.TryRemove(pending.RequestId, out _); }
    }

    private void RequireCapability(string capability)
    {
        if (!negotiatedCapabilities.Contains(capability, StringComparer.Ordinal))
            throw new AgentFileGatewayOperationException("capability_unavailable");
    }

    public Task<GatewayFileMetadata> StatAsync(string path, CancellationToken cancellationToken) =>
        StatAsync(path, null, cancellationToken);

    public async Task<GatewayFileMetadata> StatAsync(
        string path,
        GatewayFileAccessPolicy? accessPolicy,
        CancellationToken cancellationToken)
    {
        if (!supportsStat)
        {
            throw new AgentFileGatewayOperationException("capability_unavailable");
        }

        var pending = await BeginAsync("stat", path, 0, accessPolicy, cancellationToken).ConfigureAwait(false);
        try
        {
            await pending.Accepted.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
            await pending.Completion.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
            return await pending.Metadata!.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            await CancelAsync(pending, "operator_stat_cancelled", CancellationToken.None).ConfigureAwait(false);
            throw;
        }
        finally
        {
            _requests.TryRemove(pending.RequestId, out _);
        }
    }

    public Task CreateDirectoryAsync(string path, CancellationToken cancellationToken) =>
        CreateDirectoryAsync(path, null, cancellationToken);

    public async Task CreateDirectoryAsync(
        string path,
        GatewayFileAccessPolicy? accessPolicy,
        CancellationToken cancellationToken,
        FileDispatchAdmission? admission = null)
    {
        if (!supportsCreateDirectory)
        {
            throw new AgentFileGatewayOperationException("capability_unavailable");
        }

        var pending = await BeginAsync("create_directory", path, null, 0, accessPolicy, null, cancellationToken, admission: admission).ConfigureAwait(false);
        try
        {
            await pending.Accepted.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
            await pending.Completion.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            await CancelAsync(pending, "operator_create_directory_cancelled", CancellationToken.None).ConfigureAwait(false);
            throw;
        }
        finally
        {
            _requests.TryRemove(pending.RequestId, out _);
        }
    }

    public Task DeleteAsync(string path, CancellationToken cancellationToken) =>
        DeleteAsync(path, null, cancellationToken);

    public Task DeleteAsync(
        string path,
        GatewayFileAccessPolicy? accessPolicy,
        CancellationToken cancellationToken) => DeletePathAsync("delete", path, accessPolicy, cancellationToken);

    public Task DeleteDirectoryAsync(string path, GatewayFileAccessPolicy accessPolicy, CancellationToken cancellationToken,
        FileDispatchAdmission? admission = null)
    {
        if (!negotiatedCapabilities.Contains("file-delete-directory-v1", StringComparer.Ordinal))
            return Task.FromException(new AgentFileGatewayOperationException("capability_unavailable"));
        return DeletePathAsync("delete_directory", path, accessPolicy, cancellationToken, admission);
    }

    internal async Task DeletePathAsync(string operation, string path, GatewayFileAccessPolicy? accessPolicy, CancellationToken cancellationToken, FileDispatchAdmission? admission = null)
    {
        if (!supportsDelete)
        {
            throw new AgentFileGatewayOperationException("capability_unavailable");
        }

        var pending = await BeginAsync(operation, path, null, 0, accessPolicy, null, cancellationToken, admission: admission).ConfigureAwait(false);
        try
        {
            await pending.Accepted.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
            await pending.Completion.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            await CancelAsync(pending, "operator_delete_cancelled", CancellationToken.None).ConfigureAwait(false);
            throw;
        }
        finally
        {
            _requests.TryRemove(pending.RequestId, out _);
        }
    }

    public async Task CopyAsync(
        string sourcePath,
        string destinationPath,
        GatewayFileMoveCopyAccessPolicy accessPolicy,
        CancellationToken cancellationToken)
    {
        if (!supportsCopy)
        {
            throw new AgentFileGatewayOperationException("capability_unavailable");
        }

        await MoveCopyAsync("copy", sourcePath, destinationPath, accessPolicy, cancellationToken).ConfigureAwait(false);
    }

    public async Task MoveAsync(
        string sourcePath,
        string destinationPath,
        GatewayFileMoveCopyAccessPolicy accessPolicy,
        CancellationToken cancellationToken)
    {
        if (!supportsMove)
        {
            throw new AgentFileGatewayOperationException("capability_unavailable");
        }

        await MoveCopyAsync("move", sourcePath, destinationPath, accessPolicy, cancellationToken).ConfigureAwait(false);
    }

    public Task WriteAsync(string path, Stream source, CancellationToken cancellationToken) =>
        WriteAsync(path, source, null, cancellationToken);

    public async Task WriteAsync(
        string path,
        Stream source,
        GatewayFileAccessPolicy? accessPolicy,
        CancellationToken cancellationToken,
        FileRequestDispatch? options = null,
        FileDispatchAdmission? admission = null)
    {
        if (options is not null) RequireCapability("file-write-conditional-v1");
        var pending = await BeginAsync("write", path, null, 0, accessPolicy, null, cancellationToken, options, admission).ConfigureAwait(false);
        try
        {
            await pending.Accepted.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
            var buffer = GC.AllocateUninitializedArray<byte>(MaximumTransferChunkBytes);
            ulong chunkIndex = 0;
            int bytesRead;
            while ((bytesRead = await source.ReadAsync(buffer.AsMemory(), cancellationToken).ConfigureAwait(false)) > 0)
            {
                var content = ByteString.CopyFrom(buffer, 0, bytesRead);
                await WriteOutboundAsync(new GatewayFileFrame
                {
                    ProtocolVersion = "1.0",
                    TenantId = client.TenantId,
                    ClientId = client.AgentId.ToString("D"),
                    ConnectionEpoch = connectionEpoch,
                    ConnectionId = connectionId.ToString("D"),
                    TransferChunk = new FileTransferChunk
                    {
                        RequestId = pending.RequestId.ToString("D"),
                        AttemptId = pending.AttemptId.ToString("D"),
                        ChunkIndex = chunkIndex++,
                        Content = content,
                        Sha256 = Convert.ToHexString(SHA256.HashData(content.Span)).ToLowerInvariant(),
                        IsLastChunk = false
                    }
                }, cancellationToken).ConfigureAwait(false);
            }

            await WriteOutboundAsync(new GatewayFileFrame
            {
                ProtocolVersion = "1.0",
                TenantId = client.TenantId,
                ClientId = client.AgentId.ToString("D"),
                ConnectionEpoch = connectionEpoch,
                ConnectionId = connectionId.ToString("D"),
                TransferChunk = new FileTransferChunk
                {
                    RequestId = pending.RequestId.ToString("D"),
                    AttemptId = pending.AttemptId.ToString("D"),
                    ChunkIndex = chunkIndex,
                    IsLastChunk = true
                }
            }, cancellationToken).ConfigureAwait(false);
            await pending.Completion.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            await CancelAsync(pending, "operator_upload_cancelled", CancellationToken.None).ConfigureAwait(false);
            throw;
        }
        catch
        {
            // A disconnected HTTP body or a source limit can fail after the
            // native writer has opened its staging file. End that writer before
            // relinquishing this request; never replay a partly sent upload.
            await CancelAsync(pending, "operator_upload_source_failed", CancellationToken.None).ConfigureAwait(false);
            throw;
        }
        finally
        {
            _requests.TryRemove(pending.RequestId, out _);
        }
    }

    public bool TryAccept(FileRequestAccepted accepted)
    {
        if (!TryGet(accepted.RequestId, accepted.AttemptId, out var pending) || !pending.Accepted.TrySetResult())
        {
            return false;
        }

        if (!string.Equals(pending.Operation, "read", StringComparison.Ordinal))
        {
            return true;
        }

        // A read starts with exactly one 16 KiB credit. Each accepted chunk
        // returns its byte credit after it has entered the bounded API
        // transport buffer, so an agent cannot outrun that buffer.
        if (TryGrantReadCredit(pending, MaximumTransferChunkBytes))
        {
            return true;
        }

        FailAndRemove(pending, new InvalidOperationException("The gateway could not grant the initial file read credit."));
        return false;
    }

    public bool TryAddPage(FileListPage page)
    {
        if (!TryGet(page.RequestId, page.AttemptId, out var pending) || pending.Operation is not ("list" or "roots"))
        {
            return false;
        }

        if (pending.Entries.Count + page.Entries.Count > MaximumEntriesPerRequest)
        {
            FailAndRemove(pending, new AgentFileGatewayOperationException("file_listing_too_large"));
            return false;
        }

        if (pending.ListCompleted || page.PageIndex != pending.NextPageIndex)
        {
            FailAndRemove(pending, "The agent sent an invalid, out-of-order, or oversized file list page.");
            return false;
        }

        foreach (var entry in page.Entries)
        {
            if (string.IsNullOrWhiteSpace(entry.FullPath) || string.IsNullOrEmpty(entry.Name))
            {
                return false;
            }

            pending.Entries[entry.FullPath] = new GatewayFileEntry(entry.Name, entry.FullPath, entry.IsDirectory, entry.SizeBytes)
            {
                CreatedUtc = ReadOptionalTimestamp(entry.CreatedUtc),
                LastModifiedUtc = ReadOptionalTimestamp(entry.LastModifiedUtc)
            };
        }

        pending.NextPageIndex++;
        pending.ListCompleted = page.IsLastPage;

        return true;
    }

    public async Task<bool> TryAddReadChunkAsync(FileTransferChunk chunk, CancellationToken cancellationToken)
    {
        if (!TryGet(chunk.RequestId, chunk.AttemptId, out var pending))
        {
            return false;
        }

        if (!string.Equals(pending.Operation, "read", StringComparison.Ordinal) ||
            pending.ReadChunks is null || chunk.Content.Length > MaximumTransferChunkBytes ||
            chunk.ChunkIndex != pending.NextReadChunkIndex || !HasValidHash(chunk))
        {
            FailAndRemove(pending, "The agent sent an invalid or out-of-order file read chunk.");
            return false;
        }

        pending.NextReadChunkIndex++;
        try
        {
            await pending.ReadChunks.Writer.WriteAsync(chunk.Content.Memory, cancellationToken).ConfigureAwait(false);
        }
        catch (ChannelClosedException)
        {
            FailAndRemove(pending, "The gateway file read consumer closed before receiving the chunk.");
            return false;
        }

        if (!TryGrantReadCredit(pending, checked((uint)chunk.Content.Length)))
        {
            FailAndRemove(pending, "The gateway could not return file read credit.");
            return false;
        }

        return true;
    }

    public bool TrySetMetadata(FileMetadata metadata)
    {
        if (!TryGet(metadata.RequestId, metadata.AttemptId, out var pending) ||
            !string.Equals(pending.Operation, "stat", StringComparison.Ordinal) ||
            pending.Metadata is null || string.IsNullOrWhiteSpace(metadata.FullPath) ||
            metadata.SizeBytes < 0 || string.IsNullOrWhiteSpace(metadata.MimeType) || metadata.LastModifiedUtc is null)
        {
            return false;
        }

        DateTimeOffset lastModifiedUtc;
        try
        {
            lastModifiedUtc = metadata.LastModifiedUtc.ToDateTimeOffset();
        }
        catch (InvalidOperationException)
        {
            return false;
        }

        return pending.Metadata.TrySetResult(new GatewayFileMetadata(
            metadata.FullPath,
            metadata.IsDirectory,
            metadata.SizeBytes,
            lastModifiedUtc,
            metadata.MimeType)
        {
            CreatedUtc = ReadOptionalTimestamp(metadata.CreatedUtc),
            ObservedVersion = metadata.ObservedVersion
        });
    }

    private static DateTimeOffset? ReadOptionalTimestamp(Timestamp? timestamp)
    {
        try { return timestamp?.ToDateTimeOffset(); }
        catch (InvalidOperationException) { return null; }
    }

    public bool TryComplete(FileRequestCompleted completed)
    {
        if (!TryGet(completed.RequestId, completed.AttemptId, out var pending))
        {
            return false;
        }

        if (pending.Operation is "list" or "roots" && !pending.ListCompleted)
        {
            FailAndRemove(pending, "The agent completed a file list before sending its final page.");
            return false;
        }

        if (string.Equals(pending.Operation, "stat", StringComparison.Ordinal) && pending.Metadata is { Task.IsCompletedSuccessfully: false })
        {
            FailAndRemove(pending, "The agent completed a file stat before sending metadata.");
            return false;
        }

        pending.AffectedEntries = Math.Max(0, completed.AffectedEntries);
        pending.ReadChunks?.Writer.TryComplete();
        pending.Completion.TrySetResult();
        _requests.TryRemove(pending.RequestId, out _);
        return true;
    }

    public bool TryFail(FileRequestFailed failed)
    {
        if (!TryGet(failed.RequestId, failed.AttemptId, out var pending))
        {
            return false;
        }

        FailAndRemove(pending, new AgentFileGatewayOperationException(failed.Code, Math.Max(0, failed.AffectedEntries)));
        return true;
    }

    public void Complete(string reason)
    {
        if (Interlocked.Exchange(ref _completed, 1) != 0) return;
        _completion.Cancel();
        _outbound.Writer.TryComplete();
        // Remove before completing. This prevents a racing late frame from
        // completing a request after its owning transport has been fenced.
        foreach (var pair in _requests.ToArray())
        {
            if (!_requests.TryRemove(pair.Key, out var pending))
            {
                continue;
            }

            var exception = new AgentFileGatewaySessionUnavailableException(client, reason);
            FailPending(pending, exception);
        }
    }

    private async Task<PendingFileRequest> BeginAsync(
        string operation,
        string path,
        int pageSize,
        GatewayFileAccessPolicy? accessPolicy,
        CancellationToken cancellationToken) =>
        await BeginAsync(operation, path, null, pageSize, accessPolicy, null, cancellationToken).ConfigureAwait(false);

    internal Task MoveCopyBoundAsync(string operation, string source, string destination,
        GatewayFileMoveCopyAccessPolicy policy, CancellationToken token, FileDispatchAdmission admission)
    {
        if (operation == "copy" && !supportsCopy || operation == "move" && !supportsMove)
            throw new AgentFileGatewayOperationException("capability_unavailable");
        return MoveCopyAsync(operation, source, destination, policy, token, admission);
    }

    private async Task MoveCopyAsync(
        string operation,
        string sourcePath,
        string destinationPath,
        GatewayFileMoveCopyAccessPolicy accessPolicy,
        CancellationToken cancellationToken,
        FileDispatchAdmission? admission = null)
    {
        var pending = await BeginAsync(operation, sourcePath, destinationPath, 0, null, accessPolicy, cancellationToken, admission: admission).ConfigureAwait(false);
        try
        {
            await pending.Accepted.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
            await pending.Completion.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            await CancelAsync(pending, $"operator_{operation}_cancelled", CancellationToken.None).ConfigureAwait(false);
            throw;
        }
        finally
        {
            _requests.TryRemove(pending.RequestId, out _);
        }
    }

    private async Task<PendingFileRequest> BeginAsync(
        string operation,
        string path,
        string? destinationPath,
        int pageSize,
        GatewayFileAccessPolicy? accessPolicy,
        GatewayFileMoveCopyAccessPolicy? moveCopyAccessPolicy,
        CancellationToken cancellationToken,
        FileRequestDispatch? options = null,
        FileDispatchAdmission? admission = null)
    {
        RequireCapability(FileGatewaySecurityCapabilities.ProtectedPaths);
        if (!supportsPolicyRoots)
            throw new AgentFileGatewayOperationException("capability_unavailable");
        var interactive = accessPolicy?.UseNativeRoots == true;
        if (!interactive && configuredRoots.Count == 0)
            throw new AgentFileGatewayOperationException("file_roots_not_configured");

        var isRelocation = operation is "copy" or "move" or "move_entry";
        var roots = operation == "roots" ? (interactive ? GatewayFileRootPolicy.NativeVolumeCandidates : configuredRoots) :
            isRelocation ? [] : AdmitRequestPath(path, accessPolicy?.AllowedRoots, interactive);
        IReadOnlyList<string> sourceRoots = [];
        IReadOnlyList<string> destinationRoots = [];
        if (isRelocation)
        {
            if (moveCopyAccessPolicy is null)
                throw new AgentFileGatewayOperationException("access_denied");

            sourceRoots = AdmitRequestPath(path, moveCopyAccessPolicy.SourceAllowedRoots, interactive);
            destinationRoots = AdmitRequestPath(destinationPath ?? "", moveCopyAccessPolicy.DestinationAllowedRoots, interactive);
            if (sourceRoots.Count == 0 || destinationRoots.Count == 0)
                throw new AgentFileGatewayOperationException("access_denied");
        }
        else if (roots.Count == 0)
        {
            throw new AgentFileGatewayOperationException(operation == "list" && accessPolicy is null
                ? "file_path_outside_roots" : "access_denied");
        }

        if (admission is null) await EnsurePresenceLeaseAsync(cancellationToken).ConfigureAwait(false);
        CompletionToken.ThrowIfCancellationRequested();
        var pending = new PendingFileRequest(operation);
        if (!_requests.TryAdd(pending.RequestId, pending))
        {
            throw new InvalidOperationException("The generated gateway file request ID was already in use.");
        }

        try
        {
            var dispatch = options?.Clone() ?? new FileRequestDispatch();
            dispatch.RequestId = pending.RequestId.ToString("D");
            dispatch.AttemptId = pending.AttemptId.ToString("D");
            dispatch.Operation = operation;
            dispatch.Path = path;
            dispatch.PageSize = checked((uint)pageSize);
            dispatch.AllowedRoots.Add(roots);
            dispatch.DestinationPath = destinationPath ?? string.Empty;
            dispatch.SourceAllowedRoots.Add(sourceRoots);
            dispatch.DestinationAllowedRoots.Add(destinationRoots);
            var frame = new GatewayFileFrame
            {
                ProtocolVersion = "1.0",
                TenantId = client.TenantId,
                ClientId = client.AgentId.ToString("D"),
                ConnectionEpoch = connectionEpoch,
                ConnectionId = connectionId.ToString("D"),
                Dispatch = dispatch
            };
            if (admission is null) await WriteOutboundAsync(frame, cancellationToken).ConfigureAwait(false);
            else
            {
                cancellationToken.ThrowIfCancellationRequested();
                admission.Enqueue(frame);
            }
            return pending;
        }
        catch
        {
            _requests.TryRemove(pending.RequestId, out _);
            throw;
        }
    }

    private string[] AdmitRequestPath(string path, IReadOnlyList<string>? approved, bool interactive) =>
        interactive ? GatewayFileRootPolicy.AdmitInteractivePath(path, approved) : GatewayFileRootPolicy.AdmitPath(path, configuredRoots, approved);

    private async Task CancelAsync(PendingFileRequest pending, string reason, CancellationToken cancellationToken)
    {
        if (!_requests.TryRemove(pending.RequestId, out _))
        {
            return;
        }

        // The request relinquishes local ownership before transport cleanup.
        // A stalled outbound consumer must not suppress the caller's original
        // cancellation, or leave a read completion waiting for a retired request.
        pending.ReadChunks?.Writer.TryComplete(new OperationCanceledException(reason));
        pending.Metadata?.TrySetCanceled();
        pending.Accepted.TrySetCanceled();
        pending.Completion.TrySetCanceled();
        using var cleanup = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, CompletionToken);
        cleanup.CancelAfter(CancellationEnqueueTimeout);
        try
        {
            await WriteOutboundAsync(new GatewayFileFrame
            {
                ProtocolVersion = "1.0",
                TenantId = client.TenantId,
                ClientId = client.AgentId.ToString("D"),
                ConnectionEpoch = connectionEpoch,
                ConnectionId = connectionId.ToString("D"),
                Cancel = new FileRequestCancel
                {
                    RequestId = pending.RequestId.ToString("D"),
                    AttemptId = pending.AttemptId.ToString("D"),
                    Reason = string.IsNullOrWhiteSpace(reason) ? "cancelled" : reason[..Math.Min(reason.Length, 128)]
                }
            }, cleanup.Token).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is OperationCanceledException or ChannelClosedException)
        {
            // If cancellation cannot reach this stream, retire its owner so
            // the remote worker is cancelled by stream loss and readiness is
            // withdrawn. Do not replace the initiating operation's outcome.
            Complete("file_gateway_cancel_delivery_failed");
        }
    }

    private async Task EnsurePresenceLeaseAsync(CancellationToken cancellationToken)
    {
        var presence = await presenceRouter.GetSnapshotAsync(client, cancellationToken).ConfigureAwait(false);
        if (presence.Status != ClientPresenceStatus.Online || presence.ConnectionId != connectionId ||
            presence.ConnectionEpoch != checked((long)connectionEpoch))
        {
            throw new AgentFileGatewaySessionUnavailableException(client);
        }
    }

    internal bool TryEnqueueDispatch(GatewayFileFrame frame) => _outbound.Writer.TryWrite(frame);

    private async ValueTask WriteOutboundAsync(GatewayFileFrame frame, CancellationToken cancellationToken)
    {
        using var ownedWrite = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, CompletionToken);
        await _outbound.Writer.WriteAsync(frame, ownedWrite.Token).ConfigureAwait(false);
    }

    private bool TryGrantReadCredit(PendingFileRequest pending, uint availableBytes) =>
        _outbound.Writer.TryWrite(new GatewayFileFrame
        {
            ProtocolVersion = "1.0",
            TenantId = client.TenantId,
            ClientId = client.AgentId.ToString("D"),
            ConnectionEpoch = connectionEpoch,
            ConnectionId = connectionId.ToString("D"),
            Credit = new FileTransferCredit
            {
                RequestId = pending.RequestId.ToString("D"),
                AttemptId = pending.AttemptId.ToString("D"),
                AvailableBytes = availableBytes
            }
        });

    private bool TryGet(string requestId, string attemptId, out PendingFileRequest pending)
    {
        pending = null!;
        if (!Guid.TryParse(requestId, out var request) || !Guid.TryParse(attemptId, out var attempt) ||
            !_requests.TryGetValue(request, out var found) || found is null || found.AttemptId != attempt)
        {
            return false;
        }

        pending = found;
        return true;
    }

    private static bool HasValidHash(FileTransferChunk chunk) =>
        chunk.Content.Length == 0 || (!string.IsNullOrWhiteSpace(chunk.Sha256) &&
            string.Equals(chunk.Sha256, Convert.ToHexString(SHA256.HashData(chunk.Content.Span)), StringComparison.OrdinalIgnoreCase));

    private static void FailPending(PendingFileRequest pending, Exception exception)
    {
        pending.ReadChunks?.Writer.TryComplete(exception);
        pending.Metadata?.TrySetException(exception);
        pending.Accepted.TrySetException(exception);
        pending.Completion.TrySetException(exception);
    }

    private void FailAndRemove(PendingFileRequest pending, string message)
    {
        FailAndRemove(pending, new InvalidOperationException(message));
    }

    private void FailAndRemove(PendingFileRequest pending, Exception exception)
    {
        FailPending(pending, exception);
        _requests.TryRemove(pending.RequestId, out _);
    }

    private sealed class PendingFileRequest
    {
        public PendingFileRequest(string operation)
        {
            Operation = operation;
            if (string.Equals(operation, "read", StringComparison.Ordinal))
            {
                ReadChunks = Channel.CreateBounded<ReadOnlyMemory<byte>>(new BoundedChannelOptions(ReadChunkCapacity)
                {
                    FullMode = BoundedChannelFullMode.Wait,
                    SingleReader = true,
                    SingleWriter = true,
                    AllowSynchronousContinuations = false
                });
            }

            if (string.Equals(operation, "stat", StringComparison.Ordinal))
            {
                Metadata = new TaskCompletionSource<GatewayFileMetadata>(TaskCreationOptions.RunContinuationsAsynchronously);
            }
        }

        public Guid RequestId { get; } = Guid.NewGuid();
        public Guid AttemptId { get; } = Guid.NewGuid();
        public string Operation { get; }
        public TaskCompletionSource Accepted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        // POSIX directories may legitimately contain both "A" and "a". The
        // admitted agent supplies canonical names on Windows as well.
        public Dictionary<string, GatewayFileEntry> Entries { get; } = new(StringComparer.Ordinal);
        public Channel<ReadOnlyMemory<byte>>? ReadChunks { get; }
        public TaskCompletionSource<GatewayFileMetadata>? Metadata { get; }
        public ulong NextReadChunkIndex { get; set; }
        public uint NextPageIndex { get; set; }
        public bool ListCompleted { get; set; }
        public long AffectedEntries { get; set; }
    }
}

/// <summary>
/// Assigns wire sequence at the one outbound consumer, after bounded FIFO
/// enqueue. Producers may race or wait for capacity without reserving sequence
/// numbers that a later producer could put on the wire first.
/// </summary>
internal sealed class SequencedFileFrameReader(ChannelReader<GatewayFileFrame> inner) : ChannelReader<GatewayFileFrame>
{
    private ulong _sequence;
    public override Task Completion => inner.Completion;
    public override bool CanCount => inner.CanCount;
    public override int Count => inner.Count;

    public override bool TryRead(out GatewayFileFrame item)
    {
        if (!inner.TryRead(out item!))
        {
            return false;
        }

        item.Sequence = checked(++_sequence);
        return true;
    }

    public override ValueTask<bool> WaitToReadAsync(CancellationToken cancellationToken = default) =>
        inner.WaitToReadAsync(cancellationToken);
}
