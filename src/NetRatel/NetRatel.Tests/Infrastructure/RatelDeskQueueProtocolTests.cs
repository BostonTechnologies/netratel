using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using AutomationTrace;
using AutomationTrace.Contracts;
using NetRatel.Application.Flows;
using NetRatel.Application.RatelDesk;
using NetRatel.Shared.Contracts.RatelDesk;
using NetRatel.Infrastructure.RatelDesk;
using Xunit;

namespace NetRatel.Tests.Infrastructure;

public sealed class RatelDeskQueueProtocolTests
{
    [Fact]
    public void Published_v3_fingerprint_preserves_the_nested_v2_fixture()
    {
        DirectoryInfo? directory = new(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "docs/contracts/rateldesk-incident-create.v2.fixtures.json")))
            directory = directory.Parent;
        Assert.NotNull(directory);
        var fixture = File.ReadAllText(Path.Combine(directory.FullName, "docs/contracts/rateldesk-incident-create.v2.fixtures.json"));
        using var document = JsonDocument.Parse(fixture);
        var incident = document.RootElement.GetProperty("create").Deserialize<AutomationIncidentCreate>(AutomationTraceValidation.Json);
        Assert.NotNull(incident);
        Assert.Equal("bcfab6e3eb8b9e5a3a5f20d258bb2098e8af3e471c02cdd299ae5715ca4300b9",
            ReceiverWireValidation.QueueFingerprint(incident, "app-vendor"));
        Assert.NotEqual(ReceiverWireValidation.QueueFingerprint(incident, "App-Vendor"),
            ReceiverWireValidation.QueueFingerprint(incident, "app-vendor"));
    }

    [Fact]
    public void Prepared_queue_and_accepted_receipt_bind_the_exact_destination()
    {
        var (draft, action, prepared) = Prepare();
        Assert.True(ReceiverPreparedBinding.Valid(prepared, action, draft, RatelDeskReceiverFixture.Now, new RatelDeskReceiverFingerprint()));
        using var document = JsonDocument.Parse(prepared.ExactCreateBodyJson);
        Assert.Equal(3, document.RootElement.EnumerateObject().Count());
        Assert.Equal(ReceiverWireValidation.QueueContract, document.RootElement.GetProperty("contractVersion").GetString());
        Assert.Equal("app-vendor", document.RootElement.GetProperty("assignedSupportGroupId").GetString());
        Assert.Equal(AutomationTraceContract.IncidentVersion, document.RootElement.GetProperty("incident").GetProperty("contractVersion").GetString());
        var accepted = Receipt(prepared, action.PresentationPayload!, "app-vendor");
        var receipt = ReceiverWireValidation.Receipt(accepted, RatelDeskReceiverFixture.Location, prepared);
        Assert.Equal("app-vendor", receipt.AssignedSupportGroupId);
        Assert.Throws<InvalidDataException>(() => ReceiverWireValidation.Receipt(
            Receipt(prepared, action.PresentationPayload!, "other-vendor"), RatelDeskReceiverFixture.Location, prepared));
        Assert.False(ReceiverPreparedBinding.Valid(prepared with { AssignedSupportGroupId = "other-vendor" },
            action, draft, RatelDeskReceiverFixture.Now, new RatelDeskReceiverFingerprint()));
    }

    [Fact]
    public void An_older_receiver_cannot_silently_downgrade_a_named_action_to_main()
    {
        var (draft, action, prepared) = Prepare();
        var builder = new ReceiverPreparationBuilder(new RatelDeskReceiverFingerprint());
        var v2 = prepared.Capability;
        var v1 = v2 with { AutomationPresentation = null };
        Assert.Equal("incident-presentation-unverified", Assert.Throws<InvalidOperationException>(() =>
            builder.Build(draft, action, prepared.Peer, v1, RatelDeskReceiverFixture.Now, null)).Message);
        Assert.Equal("incident-queue-unverified", Assert.Throws<InvalidOperationException>(() =>
            builder.Build(draft, action, prepared.Peer, v2, RatelDeskReceiverFixture.Now, null)).Message);
        var unsupported = RatelDeskSupportGroupService.LookupFailure(
            new RatelDeskReceiverReadException("receiver-queue-capability-unsupported", 404, null));
        Assert.Equal(RatelDeskSupportGroupStatus.Unsupported, unsupported.Status);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("different-group")]
    public async Task A_missing_or_different_queue_id_stops_dispatch_even_when_the_name_matches(string? returnedId)
    {
        var (_, action, prepared) = Prepare();
        var transport = new QueueLookup(prepared.QueueCapability!, returnedId);
        var error = await Assert.ThrowsAsync<RatelDeskReceiverReadException>(() =>
            RatelDeskSupportGroupService.RequireRouteAsync(transport, prepared.Peer, "fixture",
                action.AssignedSupportGroupId!, TestContext.Current.CancellationToken));
        Assert.Equal("queue-not-authorized", error.Code);
        Assert.Equal(1, transport.Lookups);
    }

    private sealed class QueueLookup(RatelDeskQueueCapability capability, string? returnedId) : IRatelDeskQueueTransport
    {
        public int Lookups { get; private set; }
        public Task<RatelDeskQueueCapability> QueueCapabilitiesAsync(RatelDeskSemanticPeer peer, string bearer, CancellationToken ct) =>
            Task.FromResult(capability);

        public Task<IReadOnlyList<RatelDeskSupportGroup>> SearchQueuesAsync(RatelDeskSemanticPeer peer,
            RatelDeskQueueCapability current, string bearer, string? query, string? id, int take, CancellationToken ct)
        {
            Lookups++;
            Assert.Same(capability, current);
            Assert.Equal("app-vendor", id);
            Assert.Null(query);
            Assert.Equal(1, take);
            return Task.FromResult<IReadOnlyList<RatelDeskSupportGroup>>(
                returnedId is null ? [] : [new(returnedId, "Application support")]);
        }
    }

    [Fact]
    public void Queue_capability_rejects_an_alternate_source_or_endpoint()
    {
        var peer = RatelDeskReceiverFixture.Peer();
        var good = QueueCapabilityDocument();
        var capability = ReceiverWireValidation.QueueCapability(Encoding.UTF8.GetBytes(good.ToJsonString()), peer);
        Assert.Equal(peer.ApiBaseUrl + ReceiverWireValidation.QueueSearchPath, capability.QueueEndpoint);
        good["receiptPath"] = "https://foreign.example.test" + ReceiverWireValidation.QueueReceiptPath;
        Assert.Throws<InvalidDataException>(() => ReceiverWireValidation.QueueCapability(Encoding.UTF8.GetBytes(good.ToJsonString()), peer));
        good = QueueCapabilityDocument();
        good["sourceNamespaceId"] = Guid.NewGuid();
        Assert.Throws<InvalidDataException>(() => ReceiverWireValidation.QueueCapability(Encoding.UTF8.GetBytes(good.ToJsonString()), peer));
    }

    internal static JsonObject QueueCapabilityDocument()
    {
        var peer = RatelDeskReceiverFixture.Peer();
        return JsonSerializer.SerializeToNode(new
        {
            contractVersion = ReceiverWireValidation.QueueContract,
            receiverInstanceId = peer.ReceiverInstanceId,
            sourceInstanceId = peer.SourceInstanceId,
            sourceNamespaceId = peer.SourceNamespaceId,
            organizationId = peer.OrganizationId,
            customerId = peer.CustomerId,
            queuePath = "/help" + ReceiverWireValidation.QueueSearchPath,
            createPath = "/help" + ReceiverWireValidation.QueueCreatePath,
            receiptPath = "/help" + ReceiverWireValidation.QueueReceiptPath,
            keyHeader = "Idempotency-Key",
            sourceHeader = "X-NetRatel-Source-Instance"
        })!.AsObject();
    }

    internal static (FlowIncidentActionDraft Draft, FlowIncidentActionRequest Action,
        NetRatel.Application.RatelDesk.RatelDeskReceiverPreparationV2 Evidence) Prepare()
    {
        var peer = RatelDeskReceiverFixture.Peer();
        var draft = RatelDeskReceiverFixture.Draft() with { SupportGroup = new("app-vendor", "Application support") };
        var action = RatelDeskReceiverFixture.Action();
        var standard = new IncidentPresentationReference("standard", "standard", "1", AutomationTraceContract.ContextVersion,
            new string('a', 64), new string('b', 64));
        var context = RatelDeskIncidentTemplateClient.Sample("monitoring") with
        {
            FlowRunId = draft.RunId.ToString("D"), ActionId = draft.ActionNodeId.ToString("D")
        };
        action = action with
        {
            AssignedSupportGroupId = draft.SupportGroup.Id,
            PresentationPayload = new(AutomationTraceContract.IncidentVersion,
                new(peer.OrganizationId, peer.CustomerId, null, [], 1), standard, context)
        };
        action = action with { SemanticFingerprint = FlowContractValidation.Fingerprint(action) };
        var capability = ReceiverWireValidation.Capability(RatelDeskReceiverFixture.Capability(peer), peer, RatelDeskReceiverFixture.Now) with
        {
            AutomationPresentation = new(AutomationTraceContract.IncidentVersion, AutomationTraceContract.ContextVersion, standard,
                peer.ApiBaseUrl + ReceiverWireValidation.PresentationCreatePath, peer.ApiBaseUrl + ReceiverWireValidation.TemplateCataloguePath,
                peer.ApiBaseUrl + ReceiverWireValidation.TemplatePreviewPath, "rateldesk.incident-templates.read", "https://desk.example.test")
        };
        var queue = ReceiverWireValidation.QueueCapability(Encoding.UTF8.GetBytes(QueueCapabilityDocument().ToJsonString()), peer);
        var evidence = new ReceiverPreparationBuilder(new RatelDeskReceiverFingerprint())
            .Build(draft, action, peer, capability, RatelDeskReceiverFixture.Now, null, queue);
        return (draft, action, evidence);
    }

    internal static byte[] Receipt(NetRatel.Application.RatelDesk.RatelDeskReceiverPreparationV2 prepared,
        AutomationIncidentCreate payload, string groupId)
    {
        var peer = prepared.Peer;
        var body = new AutomationIncidentReceipt(ReceiverWireValidation.QueueContract, peer.ReceiverInstanceId,
            peer.SourceNamespaceId.ToString("D"), peer.SourceInstanceId.ToString("D"), prepared.ReceiverIdempotencyKey,
            prepared.ReceiverFingerprint, "committed", "incident-1", "INC-0001", peer.OrganizationId, peer.CustomerId,
            RatelDeskReceiverFixture.Now, RatelDeskReceiverFixture.Location, "https://desk.example.test/incidents/incident-1",
            payload.Context.FlowRunId, payload.Context.ActionId, new("not-applicable", null, null, null), payload.Presentation);
        var receipt = JsonSerializer.SerializeToNode(body, AutomationTraceValidation.Json)!.AsObject();
        receipt["assignedSupportGroupId"] = groupId;
        return JsonSerializer.SerializeToUtf8Bytes(new
        {
            id = body.IncidentId, trackingId = body.TrackingId, organizationId = body.OrganizationId, customerId = body.CustomerId,
            integrationReceipt = receipt
        }, AutomationTraceValidation.Json);
    }
}
