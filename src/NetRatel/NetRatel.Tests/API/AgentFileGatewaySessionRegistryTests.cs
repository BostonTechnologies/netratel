using System.Threading.Channels;
using AwesomeAssertions;
using Google.Protobuf;
using Microsoft.Extensions.Configuration;
using NetRatel.Shared.Contracts.FileSystem;
using NetRatel.API.Gateway;
using NetRatel.AgentGateway.Contracts.V1;
using NetRatel.Application.Presence;
using Xunit;

namespace NetRatel.Tests.API;

public sealed class AgentFileGatewaySessionRegistryTests
{
    private static readonly IConfiguration FileConfiguration = new ConfigurationBuilder()
        .AddInMemoryCollection(new Dictionary<string, string?> { ["NetRatel:FileGateway:AllowedRoots:0"] = "/" }).Build();
    private static readonly HashSet<string> ProtectedCapabilities = new(StringComparer.Ordinal)
    {
        "file-policy-roots-v1", FileGatewaySecurityCapabilities.ProtectedPaths
    };

    [Fact]
    public async Task BoundRecursiveDeleteReturnsNativeAffectedCountAndRejectsReplacedRegistration()
    {
        var client = new ClientKey(3, Guid.NewGuid());
        var connection = Guid.NewGuid();
        var registry = new AgentFileGatewaySessionRegistry(new CurrentPresenceRouter(client, connection, 2), FileConfiguration);
        var capabilities = new HashSet<string>([FileGatewaySecurityCapabilities.ProtectedPaths, "file-policy-roots-v1", "file-delete-recursive-v1"], StringComparer.Ordinal);
        using var old = registry.Register(client, connection, 2, capabilities);
        using var current = registry.Register(client, connection, 2, capabilities);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var bound = (IAgentFileRegistrationBoundMutations)registry;
        Task<Task<long>> Start(Guid registration) => bound.MutateEntryAsync(client, registration, "delete_recursive",
            "/data/folder", null, new GatewayFileAccessPolicy(["/data"]), null, deadline.Token);

        await ((Func<Task>)(async () => _ = await Start(old.RegistrationId))).Should().ThrowAsync<AgentFileGatewaySessionUnavailableException>();
        current.Reader.TryRead(out _).Should().BeFalse();
        var receipt = await Start(current.RegistrationId);
        var frame = await current.Reader.ReadAsync(deadline.Token);
        frame.Dispatch.Operation.Should().Be("delete_recursive");
        current.Reader.TryRead(out _).Should().BeFalse();
        registry.TryAccept(client, new FileRequestAccepted { RequestId = frame.Dispatch.RequestId, AttemptId = frame.Dispatch.AttemptId }).Should().BeTrue();
        registry.TryComplete(client, new FileRequestCompleted { RequestId = frame.Dispatch.RequestId, AttemptId = frame.Dispatch.AttemptId, AffectedEntries = 7 }).Should().BeTrue();
        (await receipt.WaitAsync(deadline.Token)).Should().Be(7);
    }

    [Theory]
    [InlineData("create_directory")]
    [InlineData("move")]
    public async Task BoundMutationRejectsReplacedRegistrationAndSeparatesEnqueueFromReceipt(string operation)
    {
        var client = new ClientKey(3, Guid.NewGuid());
        var connection = Guid.NewGuid();
        var registry = new AgentFileGatewaySessionRegistry(new CurrentPresenceRouter(client, connection, 2), FileConfiguration);
        var capabilities = new HashSet<string>([FileGatewaySecurityCapabilities.ProtectedPaths, "file-policy-roots-v1", "file-create-directory-v1", "file-move-v1"], StringComparer.Ordinal);
        using var old = registry.Register(client, connection, 2, capabilities);
        using var current = registry.Register(client, connection, 2, capabilities);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var bound = (IAgentFileRegistrationBoundMutations)registry;
        Task<Task> Start(Guid registration) => operation == "move"
            ? bound.MoveAsync(client, registration, "/data/source", "/data/destination", new GatewayFileMoveCopyAccessPolicy(["/data"], ["/data"]), deadline.Token)
            : bound.CreateDirectoryAsync(client, registration, "/data/new", new GatewayFileAccessPolicy(["/data"]), deadline.Token);

        var stale = () => Start(old.RegistrationId);
        await stale.Should().ThrowAsync<AgentFileGatewaySessionUnavailableException>();
        old.Reader.TryRead(out _).Should().BeFalse();
        current.Reader.TryRead(out _).Should().BeFalse();

        var receipt = await Start(current.RegistrationId);
        receipt.IsCompleted.Should().BeFalse("enqueue is complete but the agent has not acknowledged the operation");
        var frame = await current.Reader.ReadAsync(deadline.Token);
        frame.Dispatch.Operation.Should().Be(operation);
        current.Reader.TryRead(out _).Should().BeFalse();
        registry.TryAccept(client, new FileRequestAccepted { RequestId = frame.Dispatch.RequestId, AttemptId = frame.Dispatch.AttemptId }).Should().BeTrue();
        receipt.IsCompleted.Should().BeFalse("acceptance is not the final operation receipt");
        registry.TryComplete(client, new FileRequestCompleted { RequestId = frame.Dispatch.RequestId, AttemptId = frame.Dispatch.AttemptId }).Should().BeTrue();
        await receipt.WaitAsync(deadline.Token);
    }

    [Fact]
    public async Task Missing_instance_roots_deny_requests_even_with_a_reviewed_root()
    {
        var client = new ClientKey(3, Guid.NewGuid());
        var connection = Guid.NewGuid();
        var registry = new AgentFileGatewaySessionRegistry(new CurrentPresenceRouter(client, connection, 2));
        using var registration = registry.Register(client, connection, 2, ProtectedCapabilities);

        var listing = () => registry.ListAsync(client, "/data", 32, new(["/data"]), CancellationToken.None);
        (await listing.Should().ThrowAsync<AgentFileGatewayOperationException>()).Which.Code.Should().Be("file_roots_not_configured");
        registration.Reader.TryRead(out _).Should().BeFalse();
    }

    [Theory]
    [InlineData("/", "/", null)]
    [InlineData("/etc", "/", "/srv/shared-reports")]
    [InlineData("C:\\", "C:\\", null)]
    [InlineData("D:\\Data", "D:\\", "C:\\SharedReports")]
    public async Task Interactive_listing_uses_native_root_independent_of_instance_configuration(string path, string nativeRoot, string? configuredRoot)
    {
        var client = new ClientKey(3, Guid.NewGuid());
        var connection = Guid.NewGuid();
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(
            new Dictionary<string, string?> { ["NetRatel:FileGateway:AllowedRoots:0"] = configuredRoot }).Build();
        // No configuration object when testing the empty instance allowlist.
        var registry = new AgentFileGatewaySessionRegistry(new CurrentPresenceRouter(client, connection, 2),
            configuredRoot is null ? null : configuration);
        using var registration = registry.Register(client, connection, 2, ProtectedCapabilities);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var listing = registry.ListAsync(client, path, 32, GatewayFileAccessPolicy.Interactive, deadline.Token);
        var dispatch = (await registration.Reader.ReadAsync(deadline.Token)).Dispatch;
        dispatch.Path.Should().Be(path);
        dispatch.AllowedRoots.Should().Equal(nativeRoot);
        registry.TryAccept(client, new FileRequestAccepted { RequestId = dispatch.RequestId, AttemptId = dispatch.AttemptId }).Should().BeTrue();
        registry.TryAddPage(client, new FileListPage
        {
            RequestId = dispatch.RequestId, AttemptId = dispatch.AttemptId, IsLastPage = true
        }).Should().BeTrue();
        registry.TryComplete(client, new FileRequestCompleted { RequestId = dispatch.RequestId, AttemptId = dispatch.AttemptId }).Should().BeTrue();
        (await listing).Should().BeEmpty();

        // A reviewed MCP path still cannot expand the instance root constraint.
        var policyListing = () => registry.ListAsync(client, path, 32, new([nativeRoot]), deadline.Token);
        (await policyListing.Should().ThrowAsync<AgentFileGatewayOperationException>()).Which.Code.Should()
            .Be(configuredRoot is null ? "file_roots_not_configured" : "access_denied");
        registration.Reader.TryRead(out _).Should().BeFalse();
    }

    [Fact]
    public async Task Interactive_root_discovery_uses_native_volume_candidates_and_filters_non_volume_results()
    {
        var client = new ClientKey(3, Guid.NewGuid());
        var connection = Guid.NewGuid();
        var registry = new AgentFileGatewaySessionRegistry(new CurrentPresenceRouter(client, connection, 2));
        using var registration = registry.Register(client, connection, 2, new HashSet<string>(ProtectedCapabilities) { "file-roots-v1" });
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var listing = registry.RootsAsync(client, GatewayFileAccessPolicy.Interactive, deadline.Token);
        var dispatch = (await registration.Reader.ReadAsync(deadline.Token)).Dispatch;
        dispatch.Operation.Should().Be("roots");
        dispatch.AllowedRoots.Should().HaveCount(27).And.Contain(new[] { "/", "C:\\", "D:\\" });
        registry.TryAccept(client, new FileRequestAccepted { RequestId = dispatch.RequestId, AttemptId = dispatch.AttemptId }).Should().BeTrue();
        registry.TryAddPage(client, new FileListPage
        {
            RequestId = dispatch.RequestId, AttemptId = dispatch.AttemptId, IsLastPage = true,
            Entries =
            {
                new FileEntry { Name = "/", FullPath = "/", IsDirectory = true },
                new FileEntry { Name = "/tmp/unrelated", FullPath = "/tmp/unrelated", IsDirectory = true }
            }
        }).Should().BeTrue();
        registry.TryComplete(client, new FileRequestCompleted { RequestId = dispatch.RequestId, AttemptId = dispatch.AttemptId }).Should().BeTrue();
        (await listing).Should().ContainSingle(entry => entry.FullPath == "/");
    }

    [Theory]
    [InlineData("/", "/srv/shared-reports")]
    [InlineData("C:\\", "C:\\SharedReports")]
    public async Task Listing_outside_configured_roots_is_denied_before_dispatch(string volume, string allowedFolder)
    {
        var client = new ClientKey(3, Guid.NewGuid());
        var connection = Guid.NewGuid();
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["NetRatel:FileGateway:AllowedRoots:0"] = allowedFolder }).Build();
        var registry = new AgentFileGatewaySessionRegistry(new CurrentPresenceRouter(client, connection, 2), configuration);
        using var registration = registry.Register(client, connection, 2, ProtectedCapabilities);

        var denied = () => registry.ListAsync(client, volume, 32, CancellationToken.None);
        (await denied.Should().ThrowAsync<AgentFileGatewayOperationException>()).Which.Code.Should().Be("file_path_outside_roots");
        registration.Reader.TryRead(out _).Should().BeFalse();

        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var listing = registry.ListAsync(client, allowedFolder, 32, deadline.Token);
        var dispatch = (await registration.Reader.ReadAsync(deadline.Token)).Dispatch;
        dispatch.Path.Should().Be(allowedFolder);
        dispatch.AllowedRoots.Should().Equal(allowedFolder);
        registry.TryAccept(client, new FileRequestAccepted { RequestId = dispatch.RequestId, AttemptId = dispatch.AttemptId }).Should().BeTrue();
        registry.TryAddPage(client, new FileListPage
        {
            RequestId = dispatch.RequestId, AttemptId = dispatch.AttemptId, IsLastPage = true
        }).Should().BeTrue();
        registry.TryComplete(client, new FileRequestCompleted { RequestId = dispatch.RequestId, AttemptId = dispatch.AttemptId }).Should().BeTrue();
        (await listing).Should().BeEmpty();
    }

    [Fact]
    public async Task FailedUploadSourceCancelsTheNativeWriterWithoutSendingACommit()
    {
        var client = new ClientKey(3, Guid.NewGuid());
        var connection = Guid.NewGuid();
        var registry = new AgentFileGatewaySessionRegistry(new CurrentPresenceRouter(client, connection, 2), FileConfiguration);
        using var registration = registry.Register(client, connection, 2, ProtectedCapabilities);
        using var source = new FailedUploadSource();
        var writing = registry.WriteAsync(client, "/data/upload.bin", source, CancellationToken.None);
        var dispatch = (await registration.Reader.ReadAsync()).Dispatch;
        registry.TryAccept(client, new FileRequestAccepted { RequestId = dispatch.RequestId, AttemptId = dispatch.AttemptId }).Should().BeTrue();
        var outcome = () => writing;
        await outcome.Should().ThrowAsync<IOException>().WithMessage("source disconnected");
        var cancel = await registration.Reader.ReadAsync();
        cancel.Cancel.RequestId.Should().Be(dispatch.RequestId);
        cancel.Cancel.Reason.Should().Be("operator_upload_source_failed");
        registration.Reader.TryRead(out _).Should().BeFalse();
    }

    private sealed class FailedUploadSource : MemoryStream
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            ValueTask.FromException<int>(new IOException("source disconnected"));
    }

    [Fact]
    public async Task ListAsync_PreservesCaseDistinctPosixNamesForContinuation()
    {
        var client = new ClientKey(3, Guid.NewGuid());
        var connection = Guid.NewGuid();
        var registry = new AgentFileGatewaySessionRegistry(new CurrentPresenceRouter(client, connection, 2), FileConfiguration);
        using var registration = registry.Register(client, connection, 2, ProtectedCapabilities);
        var listing = registry.ListAsync(client, "/data", 1, CancellationToken.None);
        var dispatch = (await registration.Reader.ReadAsync()).Dispatch;
        registry.TryAccept(client, new FileRequestAccepted { RequestId = dispatch.RequestId, AttemptId = dispatch.AttemptId }).Should().BeTrue();
        foreach (var (name, index) in new[] { ("a", 0u), ("A", 1u) })
            registry.TryAddPage(client, new FileListPage
            {
                RequestId = dispatch.RequestId, AttemptId = dispatch.AttemptId,
                PageIndex = index, IsLastPage = index == 1,
                Entries = { new FileEntry { Name = name, FullPath = "/data/" + name } }
            }).Should().BeTrue();
        registry.TryComplete(client, new FileRequestCompleted { RequestId = dispatch.RequestId, AttemptId = dispatch.AttemptId }).Should().BeTrue();
        (await listing).Select(entry => entry.FullPath).Should().BeEquivalentTo("/data/a", "/data/A");
    }

    [Fact]
    public async Task ListAsync_RejectsAnOversizedDirectoryWithABoundedTypedOutcome()
    {
        var client = new ClientKey(3, Guid.NewGuid());
        var connection = Guid.NewGuid();
        var registry = new AgentFileGatewaySessionRegistry(new CurrentPresenceRouter(client, connection, 2), FileConfiguration);
        using var registration = registry.Register(client, connection, 2, ProtectedCapabilities);
        var listing = registry.ListAsync(client, "/data", 100, CancellationToken.None);
        var dispatch = (await registration.Reader.ReadAsync()).Dispatch;
        registry.TryAccept(client, new FileRequestAccepted { RequestId = dispatch.RequestId, AttemptId = dispatch.AttemptId }).Should().BeTrue();
        registry.TryAddPage(client, new FileListPage
        {
            RequestId = dispatch.RequestId, AttemptId = dispatch.AttemptId, IsLastPage = true,
            Entries = { Enumerable.Range(0, 4097).Select(index => new FileEntry { Name = index.ToString(), FullPath = "/data/" + index }) }
        }).Should().BeFalse();
        var act = () => listing;
        (await act.Should().ThrowAsync<AgentFileGatewayOperationException>()).Which.Code.Should().Be("file_listing_too_large");
    }

    [Fact]
    public async Task ListAsync_RoutesA_FencedPagedRequest_AndReturnsEntries()
    {
        var client = new ClientKey(3, Guid.NewGuid());
        var connectionId = Guid.NewGuid();
        var registry = new AgentFileGatewaySessionRegistry(new CurrentPresenceRouter(client, connectionId, 2), FileConfiguration);
        using var registration = registry.Register(client, connectionId, 2, ProtectedCapabilities);

        var listing = registry.ListAsync(client, "/var/log", 32, CancellationToken.None);
        var dispatch = await registration.Reader.ReadAsync();
        dispatch.Dispatch.Operation.Should().Be("list");
        registry.TryAccept(client, new FileRequestAccepted { RequestId = dispatch.Dispatch.RequestId, AttemptId = dispatch.Dispatch.AttemptId }).Should().BeTrue();
        registry.TryAddPage(client, new FileListPage
        {
            RequestId = dispatch.Dispatch.RequestId,
            AttemptId = dispatch.Dispatch.AttemptId,
            IsLastPage = true,
            Entries = { new FileEntry
            {
                Name = "messages", FullPath = "/var/log/messages", SizeBytes = 42,
                CreatedUtc = Google.Protobuf.WellKnownTypes.Timestamp.FromDateTimeOffset(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero)),
                LastModifiedUtc = Google.Protobuf.WellKnownTypes.Timestamp.FromDateTimeOffset(new DateTimeOffset(2026, 1, 2, 0, 0, 0, TimeSpan.Zero))
            } }
        }).Should().BeTrue();
        registry.TryComplete(client, new FileRequestCompleted { RequestId = dispatch.Dispatch.RequestId, AttemptId = dispatch.Dispatch.AttemptId }).Should().BeTrue();

        var entries = await listing;
        entries.Should().ContainSingle(entry => entry.FullPath == "/var/log/messages" && entry.SizeBytes == 42);
        entries[0].CreatedUtc.Should().Be(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
        entries[0].LastModifiedUtc.Should().Be(new DateTimeOffset(2026, 1, 2, 0, 0, 0, TimeSpan.Zero));
    }

    [Fact]
    public async Task DirectoryDeletionRequiresTheDirectoryOnlyCapabilityAndCarriesItsParentBoundary()
    {
        var client = new ClientKey(3, Guid.NewGuid());
        var connection = Guid.NewGuid();
        var registry = new AgentFileGatewaySessionRegistry(new CurrentPresenceRouter(client, connection, 2), FileConfiguration);
        using var old = registry.Register(client, connection, 2, new HashSet<string>(["file-delete-v1", FileGatewaySecurityCapabilities.ProtectedPaths, "file-policy-roots-v1"]));
        var denied = () => registry.DeleteDirectoryAsync(client, "/data/empty", new(["/data"]), CancellationToken.None);
        (await denied.Should().ThrowAsync<AgentFileGatewayOperationException>()).Which.Code.Should().Be("capability_unavailable");
        old.Reader.TryRead(out _).Should().BeFalse();
        using var current = registry.Register(client, connection, 2,
            new HashSet<string>(["file-delete-v1", "file-delete-directory-v1", FileGatewaySecurityCapabilities.ProtectedPaths, "file-policy-roots-v1"]));
        var deletion = registry.DeleteDirectoryAsync(client, "/data/empty", new(["/data"]), CancellationToken.None);
        var dispatch = await current.Reader.ReadAsync();
        dispatch.Dispatch.Operation.Should().Be("delete_directory");
        dispatch.Dispatch.AllowedRoots.Should().Equal("/data");
        registry.TryAccept(client, new FileRequestAccepted { RequestId = dispatch.Dispatch.RequestId, AttemptId = dispatch.Dispatch.AttemptId }).Should().BeTrue();
        registry.TryComplete(client, new FileRequestCompleted { RequestId = dispatch.Dispatch.RequestId, AttemptId = dispatch.Dispatch.AttemptId }).Should().BeTrue();
        await deletion;
    }

    [Fact]
    public async Task ReadAsync_RejectsChunkWithInvalidHash()
    {
        var client = new ClientKey(3, Guid.NewGuid());
        var connectionId = Guid.NewGuid();
        var registry = new AgentFileGatewaySessionRegistry(new CurrentPresenceRouter(client, connectionId, 2), FileConfiguration);
        using var registration = registry.Register(client, connectionId, 2, ProtectedCapabilities);

        var read = registry.ReadAsync(client, "/var/log/messages", CancellationToken.None);
        var dispatch = await registration.Reader.ReadAsync();
        registry.TryAccept(client, new FileRequestAccepted { RequestId = dispatch.Dispatch.RequestId, AttemptId = dispatch.Dispatch.AttemptId }).Should().BeTrue();
        var operation = await read;

        (await registry.TryAddReadChunkAsync(client, new FileTransferChunk
        {
            RequestId = dispatch.Dispatch.RequestId,
            AttemptId = dispatch.Dispatch.AttemptId,
            ChunkIndex = 0,
            Content = ByteString.CopyFromUtf8("tampered"),
            Sha256 = "not-a-sha256"
        }, CancellationToken.None)).Should().BeFalse();

        var completion = () => operation.Completion;
        await completion.Should().ThrowAsync<InvalidOperationException>();
    }

    [Fact]
    public async Task ListAsync_PreservesTheTypedRemoteFailureCode()
    {
        var client = new ClientKey(3, Guid.NewGuid());
        var connectionId = Guid.NewGuid();
        var registry = new AgentFileGatewaySessionRegistry(new CurrentPresenceRouter(client, connectionId, 2), FileConfiguration);
        using var registration = registry.Register(client, connectionId, 2, ProtectedCapabilities);

        var listing = registry.ListAsync(client, "/missing", 32, CancellationToken.None);
        var dispatch = await registration.Reader.ReadAsync();
        registry.TryAccept(client, new FileRequestAccepted { RequestId = dispatch.Dispatch.RequestId, AttemptId = dispatch.Dispatch.AttemptId }).Should().BeTrue();
        registry.TryFail(client, new FileRequestFailed
        {
            RequestId = dispatch.Dispatch.RequestId,
            AttemptId = dispatch.Dispatch.AttemptId,
            Code = "directory_not_found"
        }).Should().BeTrue();

        var assertion = () => listing;
        var exception = await assertion.Should().ThrowAsync<AgentFileGatewayOperationException>();
        exception.Which.Code.Should().Be("directory_not_found");
    }

    [Fact]
    public async Task ReadAsync_GrantsInitialAndReturnedByteCredits()
    {
        var client = new ClientKey(3, Guid.NewGuid());
        var connectionId = Guid.NewGuid();
        var registry = new AgentFileGatewaySessionRegistry(new CurrentPresenceRouter(client, connectionId, 2), FileConfiguration);
        using var registration = registry.Register(client, connectionId, 2, ProtectedCapabilities);

        var read = registry.ReadAsync(client, "/var/log/messages", CancellationToken.None);
        var dispatch = await registration.Reader.ReadAsync();
        registry.TryAccept(client, new FileRequestAccepted { RequestId = dispatch.Dispatch.RequestId, AttemptId = dispatch.Dispatch.AttemptId }).Should().BeTrue();
        var initialCredit = await registration.Reader.ReadAsync();
        initialCredit.Credit.AvailableBytes.Should().Be(FileTransferFrameBudget.PayloadBytes);
        var operation = await read;
        var content = ByteString.CopyFromUtf8("gateway-read");

        (await registry.TryAddReadChunkAsync(client, new FileTransferChunk
        {
            RequestId = dispatch.Dispatch.RequestId,
            AttemptId = dispatch.Dispatch.AttemptId,
            ChunkIndex = 0,
            Content = content,
            Sha256 = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(content.Span)).ToLowerInvariant()
        }, CancellationToken.None)).Should().BeTrue();

        var returnedCredit = await registration.Reader.ReadAsync();
        returnedCredit.Credit.AvailableBytes.Should().Be((uint)content.Length);
        (await operation.Chunks.ReadAsync()).ToArray().Should().Equal(content.ToByteArray());
    }

    [Fact]
    public async Task PolicyRootConstrainedList_RequiresTheAgentCapability_AndCarriesOnlyTheApprovedRoot()
    {
        var client = new ClientKey(3, Guid.NewGuid());
        var connectionId = Guid.NewGuid();
        var registry = new AgentFileGatewaySessionRegistry(new CurrentPresenceRouter(client, connectionId, 2), FileConfiguration);
        using var registration = registry.Register(
            client,
            connectionId,
            2,
            new HashSet<string>([FileGatewaySecurityCapabilities.ProtectedPaths, "file-policy-roots-v1"], StringComparer.Ordinal));

        var listing = registry.ListAsync(
            client,
            "/var/log/netratel",
            32,
            new GatewayFileAccessPolicy(["/var/log"]),
            CancellationToken.None);
        var dispatch = await registration.Reader.ReadAsync();

        dispatch.Dispatch.AllowedRoots.Should().Equal("/var/log");
        registry.TryAccept(client, new FileRequestAccepted { RequestId = dispatch.Dispatch.RequestId, AttemptId = dispatch.Dispatch.AttemptId }).Should().BeTrue();
        registry.TryAddPage(client, new FileListPage
        {
            RequestId = dispatch.Dispatch.RequestId,
            AttemptId = dispatch.Dispatch.AttemptId,
            IsLastPage = true
        }).Should().BeTrue();
        registry.TryComplete(client, new FileRequestCompleted { RequestId = dispatch.Dispatch.RequestId, AttemptId = dispatch.Dispatch.AttemptId }).Should().BeTrue();

        (await listing).Should().BeEmpty();
    }

    [Fact]
    public async Task PolicyRootConstrainedRead_FailsClosedWhenTheAgentDidNotAdvertiseTheCapability()
    {
        var client = new ClientKey(3, Guid.NewGuid());
        var connectionId = Guid.NewGuid();
        var registry = new AgentFileGatewaySessionRegistry(new CurrentPresenceRouter(client, connectionId, 2), FileConfiguration);
        using var registration = registry.Register(client, connectionId, 2, new HashSet<string>(["file-policy-roots-v1"]));

        var action = () => registry.ReadAsync(
            client,
            "/var/log/netratel/agent.log",
            new GatewayFileAccessPolicy(["/var/log"]),
            CancellationToken.None);

        var exception = await action.Should().ThrowAsync<AgentFileGatewayOperationException>();
        exception.Which.Code.Should().Be("capability_unavailable");
        registration.Reader.TryRead(out _).Should().BeFalse();
    }

    [Fact]
    public async Task PolicyRootConstrainedStat_RequiresTheAdvertisedCapability_AndReturnsOnlyBoundedMetadata()
    {
        var client = new ClientKey(3, Guid.NewGuid());
        var connectionId = Guid.NewGuid();
        var registry = new AgentFileGatewaySessionRegistry(new CurrentPresenceRouter(client, connectionId, 2), FileConfiguration);
        using var registration = registry.Register(
            client,
            connectionId,
            2,
            new HashSet<string>([FileGatewaySecurityCapabilities.ProtectedPaths, "file-policy-roots-v1", "file-stat-v1"], StringComparer.Ordinal));

        var stat = registry.StatAsync(
            client,
            "/var/log/netratel/agent.log",
            new GatewayFileAccessPolicy(["/var/log"]),
            CancellationToken.None);
        var dispatch = await registration.Reader.ReadAsync();

        dispatch.Dispatch.Operation.Should().Be("stat");
        dispatch.Dispatch.AllowedRoots.Should().Equal("/var/log");
        registry.TryAccept(client, new FileRequestAccepted { RequestId = dispatch.Dispatch.RequestId, AttemptId = dispatch.Dispatch.AttemptId }).Should().BeTrue();
        registry.TrySetMetadata(client, new FileMetadata
        {
            RequestId = dispatch.Dispatch.RequestId,
            AttemptId = dispatch.Dispatch.AttemptId,
            FullPath = "/var/log/netratel/agent.log",
            SizeBytes = 42,
            LastModifiedUtc = Google.Protobuf.WellKnownTypes.Timestamp.FromDateTime(new DateTime(2026, 8, 30, 12, 0, 0, DateTimeKind.Utc)),
            MimeType = "text/plain; charset=utf-8"
        }).Should().BeTrue();
        registry.TryComplete(client, new FileRequestCompleted { RequestId = dispatch.Dispatch.RequestId, AttemptId = dispatch.Dispatch.AttemptId }).Should().BeTrue();

        var metadata = await stat;
        metadata.Should().BeEquivalentTo(new GatewayFileMetadata(
            "/var/log/netratel/agent.log",
            false,
            42,
            new DateTimeOffset(2026, 8, 30, 12, 0, 0, TimeSpan.Zero),
            "text/plain; charset=utf-8"));
    }

    [Fact]
    public async Task PolicyRootConstrainedStat_FailsClosedWhenTheAgentDidNotAdvertiseTheCapability()
    {
        var client = new ClientKey(3, Guid.NewGuid());
        var connectionId = Guid.NewGuid();
        var registry = new AgentFileGatewaySessionRegistry(new CurrentPresenceRouter(client, connectionId, 2), FileConfiguration);
        using var registration = registry.Register(client, connectionId, 2, new HashSet<string>([FileGatewaySecurityCapabilities.ProtectedPaths, "file-policy-roots-v1"], StringComparer.Ordinal));

        var action = () => registry.StatAsync(
            client,
            "/var/log/netratel/agent.log",
            new GatewayFileAccessPolicy(["/var/log"]),
            CancellationToken.None);

        var exception = await action.Should().ThrowAsync<AgentFileGatewayOperationException>();
        exception.Which.Code.Should().Be("capability_unavailable");
        registration.Reader.TryRead(out _).Should().BeFalse();
    }

    [Fact]
    public async Task PolicyRootConstrainedCreateDirectory_RequiresTheAdvertisedCapability_AndCompletesExactlyOnce()
    {
        var client = new ClientKey(3, Guid.NewGuid());
        var connectionId = Guid.NewGuid();
        var registry = new AgentFileGatewaySessionRegistry(new CurrentPresenceRouter(client, connectionId, 2), FileConfiguration);
        using var registration = registry.Register(
            client,
            connectionId,
            2,
            new HashSet<string>([FileGatewaySecurityCapabilities.ProtectedPaths, "file-policy-roots-v1", "file-create-directory-v1"], StringComparer.Ordinal));

        var create = registry.CreateDirectoryAsync(
            client,
            "/var/lib/netratel/exports",
            new GatewayFileAccessPolicy(["/var/lib/netratel"]),
            CancellationToken.None);
        var dispatch = await registration.Reader.ReadAsync();

        dispatch.Dispatch.Operation.Should().Be("create_directory");
        dispatch.Dispatch.AllowedRoots.Should().Equal("/var/lib/netratel");
        registry.TryAccept(client, new FileRequestAccepted { RequestId = dispatch.Dispatch.RequestId, AttemptId = dispatch.Dispatch.AttemptId }).Should().BeTrue();
        registry.TryComplete(client, new FileRequestCompleted { RequestId = dispatch.Dispatch.RequestId, AttemptId = dispatch.Dispatch.AttemptId }).Should().BeTrue();
        await create;
    }

    [Fact]
    public async Task PolicyRootConstrainedCreateDirectory_FailsClosedWhenTheAgentDidNotAdvertiseTheCapability()
    {
        var client = new ClientKey(3, Guid.NewGuid());
        var connectionId = Guid.NewGuid();
        var registry = new AgentFileGatewaySessionRegistry(new CurrentPresenceRouter(client, connectionId, 2), FileConfiguration);
        using var registration = registry.Register(client, connectionId, 2, new HashSet<string>([FileGatewaySecurityCapabilities.ProtectedPaths, "file-policy-roots-v1"], StringComparer.Ordinal));

        var action = () => registry.CreateDirectoryAsync(
            client,
            "/var/lib/netratel/exports",
            new GatewayFileAccessPolicy(["/var/lib/netratel"]),
            CancellationToken.None);

        var exception = await action.Should().ThrowAsync<AgentFileGatewayOperationException>();
        exception.Which.Code.Should().Be("capability_unavailable");
        registration.Reader.TryRead(out _).Should().BeFalse();
    }

    [Fact]
    public async Task PolicyRootConstrainedDelete_RequiresTheAdvertisedCapability_AndCompletesExactlyOnce()
    {
        var client = new ClientKey(3, Guid.NewGuid());
        var connectionId = Guid.NewGuid();
        var registry = new AgentFileGatewaySessionRegistry(new CurrentPresenceRouter(client, connectionId, 2), FileConfiguration);
        using var registration = registry.Register(
            client,
            connectionId,
            2,
            new HashSet<string>([FileGatewaySecurityCapabilities.ProtectedPaths, "file-policy-roots-v1", "file-delete-v1"], StringComparer.Ordinal));

        var delete = registry.DeleteAsync(
            client,
            "/var/lib/netratel/exports/marker.txt",
            new GatewayFileAccessPolicy(["/var/lib/netratel"]),
            CancellationToken.None);
        var dispatch = await registration.Reader.ReadAsync();

        dispatch.Dispatch.Operation.Should().Be("delete");
        dispatch.Dispatch.AllowedRoots.Should().Equal("/var/lib/netratel");
        registry.TryAccept(client, new FileRequestAccepted { RequestId = dispatch.Dispatch.RequestId, AttemptId = dispatch.Dispatch.AttemptId }).Should().BeTrue();
        registry.TryComplete(client, new FileRequestCompleted { RequestId = dispatch.Dispatch.RequestId, AttemptId = dispatch.Dispatch.AttemptId }).Should().BeTrue();
        await delete;
    }

    [Fact]
    public async Task PolicyRootConstrainedDelete_FailsClosedWhenTheAgentDidNotAdvertiseTheCapability()
    {
        var client = new ClientKey(3, Guid.NewGuid());
        var connectionId = Guid.NewGuid();
        var registry = new AgentFileGatewaySessionRegistry(new CurrentPresenceRouter(client, connectionId, 2), FileConfiguration);
        using var registration = registry.Register(client, connectionId, 2, new HashSet<string>([FileGatewaySecurityCapabilities.ProtectedPaths, "file-policy-roots-v1"], StringComparer.Ordinal));

        var action = () => registry.DeleteAsync(
            client,
            "/var/lib/netratel/exports/marker.txt",
            new GatewayFileAccessPolicy(["/var/lib/netratel"]),
            CancellationToken.None);

        var exception = await action.Should().ThrowAsync<AgentFileGatewayOperationException>();
        exception.Which.Code.Should().Be("capability_unavailable");
        registration.Reader.TryRead(out _).Should().BeFalse();
    }

    [Theory]
    [InlineData("copy", "file-copy-v1")]
    [InlineData("move", "file-move-v1")]
    public async Task PolicyRootConstrainedMoveCopy_RequiresTheAdvertisedCapability_AndCarriesIndependentRoots(
        string operationName,
        string capability)
    {
        var client = new ClientKey(3, Guid.NewGuid());
        var connectionId = Guid.NewGuid();
        var registry = new AgentFileGatewaySessionRegistry(new CurrentPresenceRouter(client, connectionId, 2), FileConfiguration);
        using var registration = registry.Register(
            client,
            connectionId,
            2,
            new HashSet<string>([FileGatewaySecurityCapabilities.ProtectedPaths, "file-policy-roots-v1", capability], StringComparer.Ordinal));
        var accessPolicy = new GatewayFileMoveCopyAccessPolicy(["/var/log"], ["/var/lib/netratel"]);

        Task relocation = operationName == "copy"
            ? registry.CopyAsync(client, "/var/log/agent.log", "/var/lib/netratel/agent-copy.log", accessPolicy, CancellationToken.None)
            : registry.MoveAsync(client, "/var/log/agent.log", "/var/lib/netratel/agent-moved.log", accessPolicy, CancellationToken.None);
        var dispatch = await registration.Reader.ReadAsync();

        dispatch.Dispatch.Operation.Should().Be(operationName);
        dispatch.Dispatch.Path.Should().Be("/var/log/agent.log");
        dispatch.Dispatch.DestinationPath.Should().Be(operationName == "copy" ? "/var/lib/netratel/agent-copy.log" : "/var/lib/netratel/agent-moved.log");
        dispatch.Dispatch.AllowedRoots.Should().BeEmpty();
        dispatch.Dispatch.SourceAllowedRoots.Should().Equal("/var/log");
        dispatch.Dispatch.DestinationAllowedRoots.Should().Equal("/var/lib/netratel");
        registry.TryAccept(client, new FileRequestAccepted { RequestId = dispatch.Dispatch.RequestId, AttemptId = dispatch.Dispatch.AttemptId }).Should().BeTrue();
        registry.TryComplete(client, new FileRequestCompleted { RequestId = dispatch.Dispatch.RequestId, AttemptId = dispatch.Dispatch.AttemptId }).Should().BeTrue();
        await relocation;
    }

    [Theory]
    [InlineData("copy")]
    [InlineData("move")]
    public async Task PolicyRootConstrainedMoveCopy_FailsClosedWhenTheAgentDidNotAdvertiseTheOperationCapability(string operationName)
    {
        var client = new ClientKey(3, Guid.NewGuid());
        var connectionId = Guid.NewGuid();
        var registry = new AgentFileGatewaySessionRegistry(new CurrentPresenceRouter(client, connectionId, 2), FileConfiguration);
        using var registration = registry.Register(client, connectionId, 2, new HashSet<string>([FileGatewaySecurityCapabilities.ProtectedPaths, "file-policy-roots-v1"], StringComparer.Ordinal));
        var accessPolicy = new GatewayFileMoveCopyAccessPolicy(["/var/log"], ["/var/lib/netratel"]);

        var action = () => operationName == "copy"
            ? registry.CopyAsync(client, "/var/log/agent.log", "/var/lib/netratel/agent-copy.log", accessPolicy, CancellationToken.None)
            : registry.MoveAsync(client, "/var/log/agent.log", "/var/lib/netratel/agent-moved.log", accessPolicy, CancellationToken.None);

        var exception = await action.Should().ThrowAsync<AgentFileGatewayOperationException>();
        exception.Which.Code.Should().Be("capability_unavailable");
        registration.Reader.TryRead(out _).Should().BeFalse();
    }

    [Fact]
    public async Task Stat_RejectsMalformedTimestampMetadataBeforeCompletingTheRequest()
    {
        var client = new ClientKey(3, Guid.NewGuid());
        var connectionId = Guid.NewGuid();
        var registry = new AgentFileGatewaySessionRegistry(new CurrentPresenceRouter(client, connectionId, 2), FileConfiguration);
        using var registration = registry.Register(client, connectionId, 2, new HashSet<string>(["file-stat-v1", "file-policy-roots-v1", FileGatewaySecurityCapabilities.ProtectedPaths], StringComparer.Ordinal));

        var stat = registry.StatAsync(client, "/var/log/agent.log", CancellationToken.None);
        var dispatch = await registration.Reader.ReadAsync();
        registry.TryAccept(client, new FileRequestAccepted { RequestId = dispatch.Dispatch.RequestId, AttemptId = dispatch.Dispatch.AttemptId }).Should().BeTrue();
        registry.TrySetMetadata(client, new FileMetadata
        {
            RequestId = dispatch.Dispatch.RequestId,
            AttemptId = dispatch.Dispatch.AttemptId,
            FullPath = "/var/log/agent.log",
            SizeBytes = 42,
            LastModifiedUtc = new Google.Protobuf.WellKnownTypes.Timestamp { Nanos = 1_000_000_000 },
            MimeType = "text/plain; charset=utf-8"
        }).Should().BeFalse();
        registry.TryComplete(client, new FileRequestCompleted { RequestId = dispatch.Dispatch.RequestId, AttemptId = dispatch.Dispatch.AttemptId }).Should().BeFalse();

        var assertion = () => stat;
        var exception = await assertion.Should().ThrowAsync<InvalidOperationException>();
        exception.Which.Message.Should().Contain("metadata");
    }

    [Fact]
    public void TransferFrames_ReserveSpaceForProtobufAndGrpcEnvelope()
    {
        var content = ByteString.CopyFrom(new byte[FileTransferFrameBudget.PayloadBytes]);
        var chunk = new FileTransferChunk
        {
            RequestId = Guid.NewGuid().ToString("D"),
            AttemptId = Guid.NewGuid().ToString("D"),
            ChunkIndex = 42,
            Content = content,
            Sha256 = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(content.Span)).ToLowerInvariant()
        };

        var clientFrame = new AgentFileFrame
        {
            ProtocolVersion = "1.0",
            TenantId = 3,
            ClientId = Guid.NewGuid().ToString("D"),
            ConnectionId = Guid.NewGuid().ToString("D"),
            ConnectionEpoch = 2,
            Sequence = 1,
            TransferChunk = chunk
        };
        var gatewayFrame = new GatewayFileFrame
        {
            ProtocolVersion = "1.0",
            TenantId = 3,
            ClientId = Guid.NewGuid().ToString("D"),
            ConnectionId = Guid.NewGuid().ToString("D"),
            ConnectionEpoch = 2,
            Sequence = 1,
            TransferChunk = chunk
        };

        clientFrame.CalculateSize().Should().BeLessThan(16 * 1024);
        gatewayFrame.CalculateSize().Should().BeLessThan(16 * 1024);
    }

    [Fact]
    public async Task Register_ReplacesOnlyThePriorTransport_AndFailsItsPendingRequestDeterministically()
    {
        var client = new ClientKey(3, Guid.NewGuid());
        var firstConnection = Guid.NewGuid();
        var replacementConnection = Guid.NewGuid();
        var presence = new SwitchingPresenceRouter(client, firstConnection, 2);
        var registry = new AgentFileGatewaySessionRegistry(presence, FileConfiguration);
        using var first = registry.Register(client, firstConnection, 2, ProtectedCapabilities);

        var pending = registry.ListAsync(client, "/var/log", 32, CancellationToken.None);
        var firstDispatch = await first.Reader.ReadAsync();
        first.TryAccept(new FileRequestAccepted
        {
            RequestId = firstDispatch.Dispatch.RequestId,
            AttemptId = firstDispatch.Dispatch.AttemptId
        }).Should().BeTrue();

        presence.SetCurrentFence(replacementConnection, 3);
        using var replacement = registry.Register(client, replacementConnection, 3, new HashSet<string>([FileGatewaySecurityCapabilities.ProtectedPaths, "file-policy-roots-v1"], StringComparer.Ordinal));

        var assertion = () => pending;
        var failure = await assertion.Should().ThrowAsync<AgentFileGatewaySessionUnavailableException>();
        failure.Which.Code.Should().Be("file_gateway_session_replaced");
        first.TryComplete(new FileRequestCompleted
        {
            RequestId = firstDispatch.Dispatch.RequestId,
            AttemptId = firstDispatch.Dispatch.AttemptId
        }).Should().BeFalse("the old transport must not complete work for its replacement");

        var replacementRequest = registry.ListAsync(client, "/var/log", 32, CancellationToken.None);
        var replacementDispatch = await replacement.Reader.ReadAsync();
        replacement.TryAccept(new FileRequestAccepted
        {
            RequestId = replacementDispatch.Dispatch.RequestId,
            AttemptId = replacementDispatch.Dispatch.AttemptId
        }).Should().BeTrue();
        replacement.TryAddPage(new FileListPage
        {
            RequestId = replacementDispatch.Dispatch.RequestId,
            AttemptId = replacementDispatch.Dispatch.AttemptId,
            IsLastPage = true
        }).Should().BeTrue();
        replacement.TryComplete(new FileRequestCompleted
        {
            RequestId = replacementDispatch.Dispatch.RequestId,
            AttemptId = replacementDispatch.Dispatch.AttemptId
        }).Should().BeTrue();
        (await replacementRequest).Should().BeEmpty();
    }

    [Fact]
    public async Task Register_RejectsAnOlderOrAmbiguousFence_AndRetainsTheCurrentTransport()
    {
        var client = new ClientKey(3, Guid.NewGuid());
        var currentConnection = Guid.NewGuid();
        var registry = new AgentFileGatewaySessionRegistry(new CurrentPresenceRouter(client, currentConnection, 5), FileConfiguration);
        using var current = registry.Register(client, currentConnection, 5, ProtectedCapabilities);

        var staleEpoch = () => registry.Register(client, Guid.NewGuid(), 4, new HashSet<string>(StringComparer.Ordinal));
        staleEpoch.Should().Throw<AgentGatewayRegistrationFencedException>();
        var ambiguousFence = () => registry.Register(client, Guid.NewGuid(), 5, new HashSet<string>(StringComparer.Ordinal));
        ambiguousFence.Should().Throw<AgentGatewayRegistrationFencedException>();

        var availability = registry.GetAvailability(client);
        availability.Should().NotBeNull();
        availability!.ConnectionId.Should().Be(currentConnection);
        availability.ConnectionEpoch.Should().Be(5);

        var request = registry.ListAsync(client, "/var/log", 32, CancellationToken.None);
        var dispatch = await current.Reader.ReadAsync();
        current.TryAccept(new FileRequestAccepted { RequestId = dispatch.Dispatch.RequestId, AttemptId = dispatch.Dispatch.AttemptId }).Should().BeTrue();
        current.TryAddPage(new FileListPage { RequestId = dispatch.Dispatch.RequestId, AttemptId = dispatch.Dispatch.AttemptId, IsLastPage = true }).Should().BeTrue();
        current.TryComplete(new FileRequestCompleted { RequestId = dispatch.Dispatch.RequestId, AttemptId = dispatch.Dispatch.AttemptId }).Should().BeTrue();
        (await request).Should().BeEmpty();
    }

    [Fact]
    public void DisposingAnOldRegistration_DoesNotRemoveTheReplacementTransport()
    {
        var client = new ClientKey(3, Guid.NewGuid());
        var firstConnection = Guid.NewGuid();
        var replacementConnection = Guid.NewGuid();
        var registry = new AgentFileGatewaySessionRegistry(new CurrentPresenceRouter(client, replacementConnection, 3), FileConfiguration);
        var first = registry.Register(client, firstConnection, 2, new HashSet<string>(StringComparer.Ordinal));
        using var replacement = registry.Register(client, replacementConnection, 3, new HashSet<string>(["file-stat-v1"], StringComparer.Ordinal));

        first.Dispose();

        var availability = registry.GetAvailability(client);
        availability.Should().NotBeNull();
        availability!.ConnectionId.Should().Be(replacementConnection);
        availability.ConnectionEpoch.Should().Be(3);
        availability.NegotiatedCapabilities.Should().Equal("file-stat-v1");
    }

    [Fact]
    public async Task ExactReconnect_RejectsOldCompletionForNewRequest_AndPreservesReplacementAfterDispose()
    {
        var client = new ClientKey(3, Guid.NewGuid());
        var connection = Guid.NewGuid();
        var registry = new AgentFileGatewaySessionRegistry(new CurrentPresenceRouter(client, connection, 5), FileConfiguration);
        using var old = registry.Register(client, connection, 5, ProtectedCapabilities);
        using var current = registry.Register(client, connection, 5, ProtectedCapabilities);
        old.CompletionToken.IsCancellationRequested.Should().BeTrue();
        old.IsCurrent.Should().BeFalse();
        old.Dispose();
        current.IsCurrent.Should().BeTrue();
        var pending = registry.ListAsync(client, "/var/log", 32, CancellationToken.None);
        var dispatch = (await current.Reader.ReadAsync()).Dispatch;
        var completed = new FileRequestCompleted { RequestId = dispatch.RequestId, AttemptId = dispatch.AttemptId };
        old.TryComplete(completed).Should().BeFalse();
        pending.IsCompleted.Should().BeFalse();
        current.TryAccept(new FileRequestAccepted { RequestId = dispatch.RequestId, AttemptId = dispatch.AttemptId }).Should().BeTrue();
        current.TryAddPage(new FileListPage { RequestId = dispatch.RequestId, AttemptId = dispatch.AttemptId, IsLastPage = true }).Should().BeTrue();
        current.TryComplete(completed).Should().BeTrue();
        (await pending).Should().BeEmpty();
    }

    [Fact]
    public void ProvisionalRegistration_IsInvisibleUntilActivated_AndCannotActivateAfterReplacement()
    {
        var client = new ClientKey(3, Guid.NewGuid());
        var connection = Guid.NewGuid();
        var registry = new AgentFileGatewaySessionRegistry(new CurrentPresenceRouter(client, connection, 5), FileConfiguration);
        using var candidate = registry.Register(client, connection, 5, new HashSet<string>(), provisional: true);
        registry.GetAvailability(client).Should().BeNull();
        Action dispatch = () => _ = registry.ListAsync(client, "/var/log", 32, CancellationToken.None);
        dispatch.Should().Throw<AgentFileGatewaySessionUnavailableException>();
        using var replacement = registry.Register(client, connection, 5, new HashSet<string>(), provisional: true);
        candidate.TryActivate().Should().BeFalse();
        replacement.TryActivate().Should().BeTrue();
        replacement.RegistrationId.Should().NotBe(candidate.RegistrationId);
        registry.GetAvailability(client)!.RegistrationId.Should().Be(replacement.RegistrationId);
        Action staleRoots = () => _ = ((IAgentFileRegistrationBoundReads)registry)
            .RootsAsync(client, candidate.RegistrationId, null, CancellationToken.None);
        staleRoots.Should().Throw<AgentFileGatewaySessionUnavailableException>();
        replacement.Reader.TryRead(out _).Should().BeFalse();
    }

    [Fact]
    public async Task OutboundReader_AssignsSequenceAfterFifoEnqueue_InsteadOfProducerReservationOrder()
    {
        var queue = Channel.CreateBounded<GatewayFileFrame>(1);
        var reader = new SequencedFileFrameReader(queue.Reader);
        // Gate the exact old reservation/enqueue race: producer one reserves
        // first, then producer two fills the available FIFO slot before it.
        long reservedSequence = 0;
        var firstReserved = new TaskCompletionSource<GatewayFileFrame>(TaskCreationOptions.RunContinuationsAsynchronously);
        var enqueueFirst = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var firstProducer = Task.Run(async () =>
        {
            var frame = new GatewayFileFrame
            {
                Sequence = (ulong)Interlocked.Increment(ref reservedSequence), Dispatch = new FileRequestDispatch()
            };
            firstReserved.SetResult(frame);
            await enqueueFirst.Task;
            await queue.Writer.WriteAsync(frame);
        });
        var earlierReservation = await firstReserved.Task;
        var laterReservation = new GatewayFileFrame
        {
            Sequence = (ulong)Interlocked.Increment(ref reservedSequence), Credit = new FileTransferCredit()
        };
        await queue.Writer.WriteAsync(laterReservation);
        enqueueFirst.SetResult();
        firstProducer.IsCompleted.Should().BeFalse();

        var first = await reader.ReadAsync();
        await firstProducer;
        var second = await reader.ReadAsync();

        first.Should().BeSameAs(laterReservation);
        second.Should().BeSameAs(earlierReservation);
        new[] { first.Sequence, second.Sequence }.Should().Equal(1UL, 2UL);
    }

    [Fact]
    public async Task ConcurrentDispatchCreditAndCancellation_HaveIncreasingWireSequence_WithBoundedBackpressure()
    {
        var client = new ClientKey(3, Guid.NewGuid());
        var connection = Guid.NewGuid();
        var registry = new AgentFileGatewaySessionRegistry(new CurrentPresenceRouter(client, connection, 5), FileConfiguration);
        using var registration = registry.Register(client, connection, 5, ProtectedCapabilities);
        var reading = registry.ReadAsync(client, "/data/source", CancellationToken.None);
        var readDispatch = await registration.Reader.ReadAsync();
        registration.TryAccept(new FileRequestAccepted
        {
            RequestId = readDispatch.Dispatch.RequestId, AttemptId = readDispatch.Dispatch.AttemptId
        }).Should().BeTrue();
        var operation = await reading;
        var listings = Enumerable.Range(0, 32)
            .Select(index => registry.ListAsync(client, $"/data/{index}", 32, CancellationToken.None)).ToArray();
        var cancelling = operation.CancelAsync("operator_cancelled", CancellationToken.None);
        cancelling.IsCompleted.Should().BeFalse();
        operation.Completion.IsCanceled.Should().BeTrue();
        var frames = new List<GatewayFileFrame> { readDispatch };
        while (frames.Count < 35)
        {
            var frame = await registration.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(3));
            frames.Add(frame);
            if (frame.Dispatch is { } dispatch)
            {
                registration.TryAccept(new FileRequestAccepted { RequestId = dispatch.RequestId, AttemptId = dispatch.AttemptId }).Should().BeTrue();
                registration.TryAddPage(new FileListPage { RequestId = dispatch.RequestId, AttemptId = dispatch.AttemptId, IsLastPage = true }).Should().BeTrue();
                registration.TryComplete(new FileRequestCompleted { RequestId = dispatch.RequestId, AttemptId = dispatch.AttemptId }).Should().BeTrue();
            }
        }
        await cancelling;
        await Task.WhenAll(listings);
        frames.Select(frame => frame.Sequence).Should().Equal(Enumerable.Range(1, 35).Select(sequence => (ulong)sequence));
        frames.Count(frame => frame.Credit is not null).Should().Be(1);
        frames.Count(frame => frame.Cancel is not null).Should().Be(1);
    }

    [Fact]
    public async Task SaturatedQueue_CancellationPreservesOriginalOutcome_RetiresOwner_AndAuthorizedBrowseRecovers()
    {
        var client = new ClientKey(3, Guid.NewGuid());
        var connection = Guid.NewGuid();
        var registry = new AgentFileGatewaySessionRegistry(new CurrentPresenceRouter(client, connection, 5), FileConfiguration);
        using var registration = registry.Register(client, connection, 5, ProtectedCapabilities);
        using var operatorCancellation = new CancellationTokenSource();
        var listings = Enumerable.Range(0, 32)
            .Select(index => registry.ListAsync(client, $"/data/{index}", 32, operatorCancellation.Token)).ToArray();
        var started = System.Diagnostics.Stopwatch.StartNew();
        operatorCancellation.Cancel();
        foreach (var listing in listings)
        {
            var outcome = () => listing.WaitAsync(TimeSpan.FromSeconds(3));
            await outcome.Should().ThrowAsync<OperationCanceledException>();
        }
        started.Elapsed.Should().BeLessThan(AgentFileGatewaySession.CancellationEnqueueTimeout + TimeSpan.FromSeconds(2));
        registration.CompletionToken.IsCancellationRequested.Should().BeTrue();
        registry.GetAvailability(client).Should().BeNull();
        using var replacement = registry.Register(client, connection, 5, ProtectedCapabilities);
        registration.Dispose();
        replacement.IsCurrent.Should().BeTrue();
        var subsequent = registry.ListAsync(client, "/data", 32, CancellationToken.None);
        var dispatch = (await replacement.Reader.ReadAsync()).Dispatch;
        replacement.TryAccept(new FileRequestAccepted { RequestId = dispatch.RequestId, AttemptId = dispatch.AttemptId }).Should().BeTrue();
        replacement.TryAddPage(new FileListPage { RequestId = dispatch.RequestId, AttemptId = dispatch.AttemptId, IsLastPage = true }).Should().BeTrue();
        replacement.TryComplete(new FileRequestCompleted { RequestId = dispatch.RequestId, AttemptId = dispatch.AttemptId }).Should().BeTrue();
        (await subsequent).Should().BeEmpty();
    }

    private sealed class CurrentPresenceRouter(ClientKey expectedClient, Guid connectionId, long epoch) : IClientPresenceRouter
    {
        public Task<GatewayPresenceSessionStarted> StartSessionAsync(StartGatewayPresenceSession message, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<PresenceMessageResult> RecordHeartbeatAsync(RecordGatewayHeartbeat message, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<PresenceMessageResult> EndSessionAsync(EndGatewayPresenceSession message, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<ClientPresenceRouteStatus> ProbeAsync(CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<ClientPresenceSnapshot> GetSnapshotAsync(ClientKey client, CancellationToken cancellationToken) =>
            Task.FromResult(new ClientPresenceSnapshot(
                client,
                client == expectedClient ? ClientPresenceStatus.Online : ClientPresenceStatus.Offline,
                epoch,
                connectionId,
                0,
                DateTimeOffset.UtcNow,
                "test",
                Array.Empty<string>(),
                null,
                "akka-dev-canary",
                true));
    }

    private sealed class SwitchingPresenceRouter(ClientKey expectedClient, Guid connectionId, long epoch) : IClientPresenceRouter
    {
        private Guid _connectionId = connectionId;
        private long _epoch = epoch;

        public void SetCurrentFence(Guid connectionId, long epoch)
        {
            _connectionId = connectionId;
            _epoch = epoch;
        }

        public Task<GatewayPresenceSessionStarted> StartSessionAsync(StartGatewayPresenceSession message, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<PresenceMessageResult> RecordHeartbeatAsync(RecordGatewayHeartbeat message, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<PresenceMessageResult> EndSessionAsync(EndGatewayPresenceSession message, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<ClientPresenceRouteStatus> ProbeAsync(CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<ClientPresenceSnapshot> GetSnapshotAsync(ClientKey client, CancellationToken cancellationToken) =>
            Task.FromResult(new ClientPresenceSnapshot(
                client,
                client == expectedClient ? ClientPresenceStatus.Online : ClientPresenceStatus.Offline,
                Volatile.Read(ref _epoch),
                _connectionId,
                0,
                DateTimeOffset.UtcNow,
                "test",
                Array.Empty<string>(),
                null,
                "akka-dev-canary",
                true));
    }
}
