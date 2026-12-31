using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using Akka.Actor;
using Akka.Cluster.Sharding;
using Akka.Hosting;
using NetRatel.Application.RemoteSupport;
using NetRatel.Shared.Contracts.RemoteSupport;

namespace NetRatel.Akka.RemoteSupport;

internal sealed class RemoteSupportV3Region;

internal abstract record RemoteSupportV3Envelope(RemoteSupportSessionKey Session);

internal sealed record OpenRemoteSupportV3ByKey(RemoteSupportSessionKey Session, OpenRemoteSupportV3 Request)
    : RemoteSupportV3Envelope(Session);

internal sealed record GetRemoteSupportV3(RemoteSupportSessionKey Session, RemoteSupportV3Operator Operator)
    : RemoteSupportV3Envelope(Session);

internal sealed record ChangeRemoteSupportV3(RemoteSupportV3Change Change)
    : RemoteSupportV3Envelope(Change.Session);

internal sealed record ExpireRemoteSupportV3(RemoteSupportSessionKey Session) : RemoteSupportV3Envelope(Session);

internal sealed class RemoteSupportV3MessageExtractor : IMessageExtractor
{
    internal const string RegionName = "remote-support-v3-session";

    internal static IActorRef StartRegion(ActorSystem system, Props props)
    {
        // Loading the extension installs the sharding fallback configuration used by Create.
        var sharding = ClusterSharding.Get(system);
        var settings = ClusterShardingSettings.Create(system)
            .WithStateStoreMode(StateStoreMode.DData)
            .WithRememberEntities(false);
        return sharding.Start(RegionName, props, settings, new RemoteSupportV3MessageExtractor());
    }

    public string EntityId(object message) => message is RemoteSupportWire.IRequest envelope
        ? $"{envelope.Session.TenantId}:{envelope.Session.AgentId:N}:{envelope.Session.RemoteSupportSessionId:N}"
        : string.Empty;

    public string ShardId(string entityId, object? message) =>
        (SHA256.HashData(Encoding.UTF8.GetBytes(entityId))[0] & 127).ToString(System.Globalization.CultureInfo.InvariantCulture);

    public string ShardId(object message) => ShardId(EntityId(message), message);
    public object EntityMessage(object message) => message;
}

internal sealed class AkkaRemoteSupportV3Authority(
    IRequiredActor<RemoteSupportV3Region> router, IRemoteSupportV3LifecycleStore store,
    TimeSpan timeout) : IRemoteSupportV3Authority
{
    public async Task<RemoteSupportV3Result> OpenAsync(OpenRemoteSupportV3 request, CancellationToken cancellationToken)
    {
        if (!RemoteSupportV3Transitions.IsValid(request))
            return new(RemoteSupportV3Disposition.Rejected);

        var session = new RemoteSupportSessionKey(request.TenantId, request.AgentId, SessionId(request));
        var message = new OpenRemoteSupportV3ByKey(session, request);
        var result = await AskAsync(message, cancellationToken).ConfigureAwait(false);
        if (result.Disposition != RemoteSupportV3Disposition.TargetBusy)
            return result;

        // A previous entity may have been relocated while its expiry timer was outstanding.
        // Ask its current authority to apply expiry before retrying the reservation.
        var now = await store.GetTimeAsync(cancellationToken).ConfigureAwait(false);
        var expired = await store.FindExpiredReservationAsync(request.TenantId, request.AgentId,
            request.Target.WindowsSessionId, now, cancellationToken).ConfigureAwait(false);
        if (expired is null)
            return result;

        var released = await AskAsync(new ExpireRemoteSupportV3(expired), cancellationToken).ConfigureAwait(false);
        return released.Session is { IsTerminal: true }
            ? await AskAsync(message, cancellationToken).ConfigureAwait(false)
            : result;
    }

    public async Task<RemoteSupportV3Session?> GetAsync(
        RemoteSupportSessionKey session, RemoteSupportV3Operator actor, CancellationToken cancellationToken)
    {
        var result = await AskAsync(new GetRemoteSupportV3(session, actor), cancellationToken).ConfigureAwait(false);
        return result.Session;
    }

    public Task<RemoteSupportV3Result> ChangeAsync(RemoteSupportV3Change change, CancellationToken cancellationToken) =>
        AskAsync(new ChangeRemoteSupportV3(change), cancellationToken);

    private async Task<RemoteSupportV3Result> AskAsync(RemoteSupportV3Envelope message, CancellationToken cancellationToken)
    {
        if (message.Session is not { TenantId: > 0 } key || key.AgentId == Guid.Empty || key.RemoteSupportSessionId == Guid.Empty)
            return new(RemoteSupportV3Disposition.Rejected);

        var actor = await router.GetAsync(cancellationToken).ConfigureAwait(false);
        return await RemoteSupportWire.AskAsync(actor, message, timeout, cancellationToken).ConfigureAwait(false);
    }

    internal static Guid SessionId(OpenRemoteSupportV3 request)
    {
        Span<byte> identity = stackalloc byte[36];
        BinaryPrimitives.WriteInt32BigEndian(identity, request.TenantId);
        request.AgentId.TryWriteBytes(identity[4..20], bigEndian: true, out _);
        request.RequestId.TryWriteBytes(identity[20..], bigEndian: true, out _);
        Span<byte> digest = stackalloc byte[32];
        SHA256.HashData(identity, digest);
        // RFC 9562 custom deterministic UUID, scoped by the tenant and agent in the hash.
        digest[6] = (byte)((digest[6] & 0x0F) | 0x80);
        digest[8] = (byte)((digest[8] & 0x3F) | 0x80);
        return new Guid(digest[..16], bigEndian: true);
    }
}
