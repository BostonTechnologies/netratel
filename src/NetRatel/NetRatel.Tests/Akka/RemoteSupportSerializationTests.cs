using System.Runtime.Serialization;
using Akka.Configuration;
using NetRatel.Akka.RemoteSupport;
using NetRatel.Application.RemoteSupport;
using NetRatel.Shared.Contracts.RemoteSupport;
using NetRatel.Tests.Infrastructure;
using Xunit;

namespace NetRatel.Tests.Akka;

public sealed class RemoteSupportSerializationTests
{
    [Fact]
    public void Every_session_operation_keeps_its_route_and_identity_across_the_wire()
    {
        using var system = RemoteSupportTestSystem.Create("session-wire", ConfigurationFactory.Empty);
        var key = new RemoteSupportSessionKey(41, Guid.NewGuid(), Guid.NewGuid());
        var login = new RemoteSupportV3Operator("subject", "private-login");
        var agent = new RemoteSupportV3Agent(Guid.NewGuid(), (long)int.MaxValue + 1);
        var target = new RemoteSupportV3Target(3, new string('A', 64), 18);
        var owner = Guid.NewGuid();
        var id = Guid.NewGuid();
        var controller = Guid.NewGuid();
        var open = new OpenRemoteSupportV3(key.TenantId, key.AgentId, id, login, agent, target, "private-reason")
        {
            ManagedDesktopEnrollmentId = Guid.NewGuid(),
            ManagedDesktopAccountFingerprint = new string('B', 64)
        };
        RemoteSupportV3Change[] changes =
        [
            new RemoteSupportV3AgentChange(key, id, agent, target, RemoteSupportV3AgentAction.Fail, "target_lost"),
            new RemoteSupportV3RelayChange(key, id, owner, 42, RemoteSupportV3RelayAction.Renew),
            new StopRemoteSupportV3(key, id, login, "stop"),
            new TerminateRemoteSupportV3(key, id, "administrator"),
            new RequestRemoteSupportV3Control(key, id, owner, 42, login),
            new DecideRemoteSupportV3Control(key, id, owner, 42, controller, agent, target, true),
            new ReleaseRemoteSupportV3Control(key, id, owner, 42, controller),
            new RemoteSupportVoiceChange(key, id, owner, 42, login, agent, target, Guid.NewGuid(), null),
            new RemoteSupportVoiceChange(key, id, owner, 42, login, agent, target, Guid.NewGuid(), VoiceSignal.Ready)
        ];
        RemoteSupportV3Envelope[] requests =
        [
            new OpenRemoteSupportV3ByKey(key, open),
            new GetRemoteSupportV3(key, login),
            new ExpireRemoteSupportV3(key),
            .. changes.Select(change => new ChangeRemoteSupportV3(change))
        ];

        var extractor = new RemoteSupportV3MessageExtractor();
        foreach (var request in requests)
        {
            var wire = RemoteSupportWire.From(request);
            var serializer = Assert.IsType<RemoteSupportSerializer>(system.Serialization.FindSerializerFor(wire));
            var copy = Assert.IsAssignableFrom<RemoteSupportWire.IRequest>(
                system.Serialization.Deserialize(system.Serialization.Serialize(wire), serializer.Identifier, serializer.Manifest(wire)));
            Assert.Equal(request, copy.ToDomain());
            Assert.Equal($"41:{key.AgentId:N}:{key.RemoteSupportSessionId:N}", extractor.EntityId(copy));
            Assert.DoesNotContain("private-", copy.ToString()!);
        }
    }

    [Fact]
    public void Replies_keep_deadlines_fences_and_optional_state_and_reject_unknown_contracts()
    {
        using var system = RemoteSupportTestSystem.Create("reply-wire", ConfigurationFactory.Empty);
        var now = DateTimeOffset.UnixEpoch.AddDays(1).AddTicks(17);
        var session = new RemoteSupportV3Session(new(7, Guid.NewGuid(), Guid.NewGuid()), Guid.NewGuid(),
            new("operator", "private-login"), new(Guid.NewGuid(), 31), new(5, new string('C', 64), 9),
            "private-reason", RemoteSupportV3State.Viewing, 19, now, now.AddSeconds(1), now.AddMinutes(5),
            now.AddMinutes(1), 42, new(Guid.NewGuid(), 42, now.AddSeconds(10)), now.AddSeconds(20),
            "test", new(Guid.NewGuid(), true, now.AddSeconds(12))) { ManagedDesktopEnrollmentId = Guid.NewGuid() };

        RemoteSupportV3Result[] results =
        [
            new(RemoteSupportV3Disposition.Missing),
            new(RemoteSupportV3Disposition.Applied, session),
            new(RemoteSupportV3Disposition.Duplicate, session with { Controller = null, Route = null, FailureCode = null })
        ];
        foreach (var result in results)
        {
            var reply = RemoteSupportWire.Reply.From(result);
            var serializer = Assert.IsType<RemoteSupportSerializer>(system.Serialization.FindSerializerFor(reply));
            var bytes = system.Serialization.Serialize(reply);
            var copy = Assert.IsType<RemoteSupportWire.Reply>(
                system.Serialization.Deserialize(bytes, serializer.Identifier, serializer.Manifest(reply)));
            Assert.Equal(result, copy.ToDomain());
            Assert.DoesNotContain("private-", copy.ToString());
            Assert.Throws<SerializationException>(() => serializer.FromBinary(bytes, "unknown"));
        }

        // Domain types must never fall back to unrestricted JSON.
        Assert.Throws<SerializationException>(() => system.Serialization.Serialize(session));
    }
}
