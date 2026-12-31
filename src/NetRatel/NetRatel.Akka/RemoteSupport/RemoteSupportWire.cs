using System.Runtime.Serialization;
using Akka.Actor;
using Akka.Serialization.V2;
using NetRatel.Application.RemoteSupport;
using NetRatel.Shared.Contracts.RemoteSupport;

namespace NetRatel.Akka.RemoteSupport;

[AkkaSerializer<IRemoteSupportMessage>("netratel-remote-support", 16001)]
internal sealed partial class RemoteSupportSerializer : AkkaSerializer;

internal interface IRemoteSupportMessage;

/// <summary>
/// Only session metadata crosses the shard boundary. Keep Akka dependencies out of
/// shared client contracts and map each operation to a closed, independently versioned message.
/// </summary>
internal static class RemoteSupportWire
{
    internal interface IRequest : IRemoteSupportMessage
    {
        Key Session { get; }
        RemoteSupportV3Envelope ToDomain();
    }

    // Akka can log a message when delivery fails. Never print session data.
    internal abstract record Metadata
    {
        public sealed override string ToString() => GetType().Name;
    }

    [AkkaSerializable]
    internal sealed record Key(
        [property: AkkaField(0)] int TenantId,
        [property: AkkaField(1)] Guid AgentId,
        [property: AkkaField(2)] Guid RemoteSupportSessionId) : Metadata
    {
        internal static Key From(RemoteSupportSessionKey key) => new(key.TenantId, key.AgentId, key.RemoteSupportSessionId);
        internal RemoteSupportSessionKey ToDomain() => new(TenantId, AgentId, RemoteSupportSessionId);
    }

    [AkkaSerializable]
    internal sealed record Operator(
        [property: AkkaField(0)] string Subject,
        [property: AkkaField(1)] string LoginSession) : Metadata
    {
        internal static Operator From(RemoteSupportV3Operator op) => new(op.Subject, op.LoginSession);
        internal RemoteSupportV3Operator ToDomain() => new(Subject, LoginSession);
    }

    [AkkaSerializable]
    internal sealed record Agent(
        [property: AkkaField(0)] Guid ConnectionId,
        [property: AkkaField(1)] long ConnectionEpoch) : Metadata
    {
        internal static Agent From(RemoteSupportV3Agent agent) => new(agent.ConnectionId, agent.ConnectionEpoch);
        internal RemoteSupportV3Agent ToDomain() => new(ConnectionId, ConnectionEpoch);
    }

    [AkkaSerializable]
    internal sealed record Target(
        [property: AkkaField(0)] int WindowsSessionId,
        [property: AkkaField(1)] string LogonFingerprint,
        [property: AkkaField(2)] long InventoryGeneration) : Metadata
    {
        internal static Target From(RemoteSupportV3Target target) =>
            new(target.WindowsSessionId, target.LogonFingerprint, target.InventoryGeneration);
        internal RemoteSupportV3Target ToDomain() => new(WindowsSessionId, LogonFingerprint, InventoryGeneration);
    }

    [AkkaSerializable(Manifest = "open")]
    internal sealed record Open(
        [property: AkkaField(0)] Key Session,
        [property: AkkaField(1)] int TenantId,
        [property: AkkaField(2)] Guid AgentId,
        [property: AkkaField(3)] Guid RequestId,
        [property: AkkaField(4)] Operator Operator,
        [property: AkkaField(5)] Agent Agent,
        [property: AkkaField(6)] Target Target,
        [property: AkkaField(7)] string Reason,
        [property: AkkaField(8)] Guid? ManagedDesktopEnrollmentId,
        [property: AkkaField(9)] string? ManagedDesktopAccountFingerprint) : Metadata, IRequest
    {
        public RemoteSupportV3Envelope ToDomain() => new OpenRemoteSupportV3ByKey(Session.ToDomain(),
            new(TenantId, AgentId, RequestId, Operator.ToDomain(), Agent.ToDomain(), Target.ToDomain(), Reason)
            {
                ManagedDesktopEnrollmentId = ManagedDesktopEnrollmentId,
                ManagedDesktopAccountFingerprint = ManagedDesktopAccountFingerprint
            });
    }

    [AkkaSerializable(Manifest = "get")]
    internal sealed record Get([property: AkkaField(0)] Key Session,
        [property: AkkaField(1)] Operator Operator) : Metadata, IRequest
    {
        public RemoteSupportV3Envelope ToDomain() => new GetRemoteSupportV3(Session.ToDomain(), Operator.ToDomain());
    }

    [AkkaSerializable(Manifest = "expire")]
    internal sealed record Expire([property: AkkaField(0)] Key Session) : Metadata, IRequest
    {
        public RemoteSupportV3Envelope ToDomain() => new ExpireRemoteSupportV3(Session.ToDomain());
    }

    [AkkaSerializable(Manifest = "agent")]
    internal sealed record AgentChange(
        [property: AkkaField(0)] Key Session,
        [property: AkkaField(1)] Guid RequestId,
        [property: AkkaField(2)] Agent Agent,
        [property: AkkaField(3)] Target Target,
        [property: AkkaField(4)] RemoteSupportV3AgentAction Action,
        [property: AkkaField(5)] string? FailureCode) : Metadata, IRequest
    {
        public RemoteSupportV3Envelope ToDomain() => new ChangeRemoteSupportV3(
            new RemoteSupportV3AgentChange(Session.ToDomain(), RequestId, Agent.ToDomain(), Target.ToDomain(), Action, FailureCode));
    }

    [AkkaSerializable(Manifest = "relay")]
    internal sealed record Relay(
        [property: AkkaField(0)] Key Session,
        [property: AkkaField(1)] Guid RequestId,
        [property: AkkaField(2)] Guid Owner,
        [property: AkkaField(3)] long Epoch,
        [property: AkkaField(4)] RemoteSupportV3RelayAction Action) : Metadata, IRequest
    {
        public RemoteSupportV3Envelope ToDomain() => new ChangeRemoteSupportV3(
            new RemoteSupportV3RelayChange(Session.ToDomain(), RequestId, Owner, Epoch, Action));
    }

    [AkkaSerializable(Manifest = "stop")]
    internal sealed record Stop(
        [property: AkkaField(0)] Key Session,
        [property: AkkaField(1)] Guid RequestId,
        [property: AkkaField(2)] Operator Operator,
        [property: AkkaField(3)] string? ReasonCode) : Metadata, IRequest
    {
        public RemoteSupportV3Envelope ToDomain() => new ChangeRemoteSupportV3(
            new StopRemoteSupportV3(Session.ToDomain(), RequestId, Operator.ToDomain(), ReasonCode));
    }

    [AkkaSerializable(Manifest = "terminate")]
    internal sealed record Terminate(
        [property: AkkaField(0)] Key Session,
        [property: AkkaField(1)] Guid RequestId,
        [property: AkkaField(2)] string AdministratorId) : Metadata, IRequest
    {
        public RemoteSupportV3Envelope ToDomain() => new ChangeRemoteSupportV3(
            new TerminateRemoteSupportV3(Session.ToDomain(), RequestId, AdministratorId));
    }

    [AkkaSerializable(Manifest = "control-request")]
    internal sealed record RequestControl(
        [property: AkkaField(0)] Key Session,
        [property: AkkaField(1)] Guid RequestId,
        [property: AkkaField(2)] Guid Owner,
        [property: AkkaField(3)] long Epoch,
        [property: AkkaField(4)] Operator Operator) : Metadata, IRequest
    {
        public RemoteSupportV3Envelope ToDomain() => new ChangeRemoteSupportV3(
            new RequestRemoteSupportV3Control(Session.ToDomain(), RequestId, Owner, Epoch, Operator.ToDomain()));
    }

    [AkkaSerializable(Manifest = "control-decide")]
    internal sealed record DecideControl(
        [property: AkkaField(0)] Key Session,
        [property: AkkaField(1)] Guid RequestId,
        [property: AkkaField(2)] Guid Owner,
        [property: AkkaField(3)] long Epoch,
        [property: AkkaField(4)] Guid ControllerId,
        [property: AkkaField(5)] Agent Agent,
        [property: AkkaField(6)] Target Target,
        [property: AkkaField(7)] bool Allowed) : Metadata, IRequest
    {
        public RemoteSupportV3Envelope ToDomain() => new ChangeRemoteSupportV3(
            new DecideRemoteSupportV3Control(Session.ToDomain(), RequestId, Owner, Epoch, ControllerId,
                Agent.ToDomain(), Target.ToDomain(), Allowed));
    }

    [AkkaSerializable(Manifest = "control-release")]
    internal sealed record ReleaseControl(
        [property: AkkaField(0)] Key Session,
        [property: AkkaField(1)] Guid RequestId,
        [property: AkkaField(2)] Guid Owner,
        [property: AkkaField(3)] long Epoch,
        [property: AkkaField(4)] Guid ControllerId) : Metadata, IRequest
    {
        public RemoteSupportV3Envelope ToDomain() => new ChangeRemoteSupportV3(
            new ReleaseRemoteSupportV3Control(Session.ToDomain(), RequestId, Owner, Epoch, ControllerId));
    }

    [AkkaSerializable(Manifest = "voice")]
    internal sealed record Voice(
        [property: AkkaField(0)] Key Session,
        [property: AkkaField(1)] Guid RequestId,
        [property: AkkaField(2)] Guid Owner,
        [property: AkkaField(3)] long Epoch,
        [property: AkkaField(4)] Operator Operator,
        [property: AkkaField(5)] Agent Agent,
        [property: AkkaField(6)] Target Target,
        [property: AkkaField(7)] Guid Generation,
        [property: AkkaField(8)] VoiceSignal? Signal) : Metadata, IRequest
    {
        public RemoteSupportV3Envelope ToDomain() => new ChangeRemoteSupportV3(
            new RemoteSupportVoiceChange(Session.ToDomain(), RequestId, Owner, Epoch,
                Operator.ToDomain(), Agent.ToDomain(), Target.ToDomain(), Generation, Signal));
    }

    internal static IRequest From(RemoteSupportV3Envelope message)
    {
        var key = Key.From(message.Session);
        return message switch
        {
            OpenRemoteSupportV3ByKey { Request: var r } => new Open(key, r.TenantId, r.AgentId, r.RequestId,
                Operator.From(r.Operator), Agent.From(r.Agent), Target.From(r.Target), r.Reason,
                r.ManagedDesktopEnrollmentId, r.ManagedDesktopAccountFingerprint),
            GetRemoteSupportV3 get => new Get(key, Operator.From(get.Operator)),
            ExpireRemoteSupportV3 => new Expire(key),
            ChangeRemoteSupportV3 c => c.Change switch
            {
                RemoteSupportV3AgentChange a => new AgentChange(key, a.RequestId, Agent.From(a.Agent),
                    Target.From(a.Target), a.Action, a.FailureCode),
                RemoteSupportV3RelayChange r => new Relay(key, r.RequestId, r.Owner, r.Epoch, r.Action),
                StopRemoteSupportV3 s => new Stop(key, s.RequestId, Operator.From(s.Operator), s.ReasonCode),
                TerminateRemoteSupportV3 t => new Terminate(key, t.RequestId, t.AdministratorId),
                RequestRemoteSupportV3Control r => new RequestControl(key, r.RequestId, r.Owner, r.Epoch, Operator.From(r.Operator)),
                DecideRemoteSupportV3Control d => new DecideControl(key, d.RequestId, d.Owner, d.Epoch,
                    d.ControllerId, Agent.From(d.Agent), Target.From(d.Target), d.Allowed),
                ReleaseRemoteSupportV3Control r => new ReleaseControl(key, r.RequestId, r.Owner, r.Epoch, r.ControllerId),
                RemoteSupportVoiceChange v => new Voice(key, v.RequestId, v.Owner, v.Epoch, Operator.From(v.Operator),
                    Agent.From(v.Agent), Target.From(v.Target), v.Generation, v.Signal),
                _ => throw new SerializationException("Unsupported Remote Support change.")
            },
            _ => throw new SerializationException("Unsupported Remote Support request.")
        };
    }

    [AkkaSerializable]
    internal sealed record Route([property: AkkaField(0)] Guid Owner,
        [property: AkkaField(1)] long Epoch, [property: AkkaField(2)] DateTimeOffset ExpiresAtUtc) : Metadata;

    [AkkaSerializable]
    internal sealed record Controller([property: AkkaField(0)] Guid Id,
        [property: AkkaField(1)] bool Granted, [property: AkkaField(2)] DateTimeOffset ExpiresAtUtc) : Metadata;

    [AkkaSerializable]
    internal sealed record SessionSnapshot(
        [property: AkkaField(0)] Key Key,
        [property: AkkaField(1)] Guid OpenRequestId,
        [property: AkkaField(2)] Operator Operator,
        [property: AkkaField(3)] Agent Agent,
        [property: AkkaField(4)] Target Target,
        [property: AkkaField(5)] string Reason,
        [property: AkkaField(6)] RemoteSupportV3State State,
        [property: AkkaField(7)] long Revision,
        [property: AkkaField(8)] DateTimeOffset CreatedAtUtc,
        [property: AkkaField(9)] DateTimeOffset UpdatedAtUtc,
        [property: AkkaField(10)] DateTimeOffset ExpiresAtUtc,
        [property: AkkaField(11)] DateTimeOffset ConsentDeadlineUtc,
        [property: AkkaField(12)] long RouteEpoch,
        [property: AkkaField(13)] Route? Route,
        [property: AkkaField(14)] DateTimeOffset? ReconnectDeadlineUtc,
        [property: AkkaField(15)] string? FailureCode,
        [property: AkkaField(16)] Controller? Controller,
        [property: AkkaField(17)] Guid? ManagedDesktopEnrollmentId) : Metadata
    {
        internal static SessionSnapshot From(RemoteSupportV3Session s) =>
            new(Key.From(s.Key), s.OpenRequestId, Operator.From(s.Operator), Agent.From(s.Agent), Target.From(s.Target),
                s.Reason, s.State, s.Revision, s.CreatedAtUtc, s.UpdatedAtUtc, s.ExpiresAtUtc, s.ConsentDeadlineUtc,
                s.RouteEpoch, s.Route is { } r ? new(r.Owner, r.Epoch, r.ExpiresAtUtc) : null, s.ReconnectDeadlineUtc,
                s.FailureCode, s.Controller is { } c ? new(c.Id, c.Granted, c.ExpiresAtUtc) : null, s.ManagedDesktopEnrollmentId);

        internal RemoteSupportV3Session ToDomain() =>
            new(Key.ToDomain(), OpenRequestId, Operator.ToDomain(), Agent.ToDomain(), Target.ToDomain(),
                Reason, State, Revision, CreatedAtUtc, UpdatedAtUtc, ExpiresAtUtc, ConsentDeadlineUtc, RouteEpoch,
                Route is { } r ? new(r.Owner, r.Epoch, r.ExpiresAtUtc) : null, ReconnectDeadlineUtc, FailureCode,
                Controller is { } c ? new(c.Id, c.Granted, c.ExpiresAtUtc) : null)
                { ManagedDesktopEnrollmentId = ManagedDesktopEnrollmentId };
    }

    [AkkaSerializable(Manifest = "result")]
    internal sealed record Reply(
        [property: AkkaField(0)] RemoteSupportV3Disposition Disposition,
        [property: AkkaField(1)] SessionSnapshot? Session) : Metadata, IRemoteSupportMessage
    {
        internal static Reply From(RemoteSupportV3Result result) =>
            new(result.Disposition, result.Session is { } s ? SessionSnapshot.From(s) : null);
        internal RemoteSupportV3Result ToDomain() => new(Disposition, Session?.ToDomain());
    }

    internal static async Task<RemoteSupportV3Result> AskAsync(IActorRef router, RemoteSupportV3Envelope message,
        TimeSpan timeout, CancellationToken cancellationToken) =>
        (await router.Ask<Reply>(From(message), timeout, cancellationToken).ConfigureAwait(false)).ToDomain();
}
