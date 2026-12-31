using System.Collections.Immutable;
using Akka.Actor;
using Akka.Configuration;
using Akka.Serialization;
using NetRatel.Akka.RemoteSupport;

namespace NetRatel.Tests.Infrastructure;

internal static class RemoteSupportTestSystem
{
    internal static ActorSystem Create(string name, Config config)
    {
        var serializers = SerializationSetup.Create(system =>
            ImmutableHashSet.Create(RemoteSupportSerializer.CreateSerializerDetails(system)));
        return ActorSystem.Create(name, BootstrapSetup.Create().WithConfig(config).And(serializers));
    }
}
