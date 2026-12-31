using Akka.Actor;

namespace NetRatel.Akka.RemoteSupport;

/// <summary>Routes V3 session metadata to the shard region or the single-node authority.</summary>
public sealed class RemoteSupportSessionRouterActor : ReceiveActor
{
    public RemoteSupportSessionRouterActor(IActorRef? shardRegion, Props entity)
    {
        Receive<RemoteSupportWire.IRequest>(message =>
        {
            if (shardRegion is not null)
            {
                shardRegion.Forward(message);
                return;
            }

            var session = message.Session;
            var name = $"remote-support-{session.TenantId}-{session.AgentId:N}-{session.RemoteSupportSessionId:N}";
            var child = Context.Child(name);
            if (child.IsNobody())
                child = Context.ActorOf(entity, name);
            child.Forward(message);
        });
    }

    internal static Props V3Props(IActorRef? shardRegion, Props entity) =>
        Props.Create(() => new RemoteSupportSessionRouterActor(shardRegion, entity));
}
