using System.Text.Json;
using System.Text.Json.Nodes;
using AutomationTrace;
using AutomationTrace.Contracts;
using Microsoft.EntityFrameworkCore;
using NetRatel.Application.Flows;
using NetRatel.Infrastructure.Persistence;
using NetRatel.Infrastructure.RatelDesk;
using NetRatel.Shared.Contracts.RatelDesk;
using NetRatel.Tests.Flows;
using Xunit;

namespace NetRatel.Tests.Infrastructure;

[Collection(FlowPostgreSqlPersistenceCollection.Name)]
public sealed class IncidentReportLibraryTests(PostgreSqlPersistenceFixture postgres)
{
    [Fact]
    public async Task Concurrent_edits_retirement_and_cross_tenant_reads_cannot_change_prepared_content()
    {
        var options = new DbContextOptionsBuilder<OrchestratorDbContext>()
            .UseNpgsql(await postgres.CreateOrchestratorDatabaseAsync()).Options;
        await using var db = new OrchestratorDbContext(options);
        var library = new IncidentReportLibrary(db, TimeProvider.System);
        var definition = IncidentReportRenderer.Starter("sensor");
        var draft = await library.SaveAsync(7, new(null, "Checkout", 0, definition), "editor", default);
        var id = draft.Summary.Id;
        Assert.Null(draft.Summary.Published);
        var published = await library.ChangeAsync(7, id, draft.Summary.Version, false, "publisher", default);
        var pin = Assert.IsType<IncidentPresentationReference>(published.Summary.Published);
        Assert.Equal("sensor:" + id.ToString("D"), pin.TemplateId);
        Assert.Equal(definition, await library.ResolveAsync(7, pin, true, default));
        Assert.Empty(await library.ListAsync(8, default));
        await Assert.ThrowsAsync<KeyNotFoundException>(() => library.ResolveAsync(8, pin, false, default));
        await Assert.ThrowsAsync<InvalidOperationException>(() => library.ResolveAsync(7, pin with { ContentDigest = new('b', 64) }, false, default));
        var changed = definition with { Subject = "Service update" };
        var saved = await library.SaveAsync(7, new(id, "Commerce", published.Summary.Version, changed), "editor", default);
        await using var concurrent = new OrchestratorDbContext(options);
        var second = new IncidentReportLibrary(concurrent, TimeProvider.System);
        await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() =>
            second.ChangeAsync(7, id, published.Summary.Version, false, "stale", default));
        var latest = await library.ChangeAsync(7, id, saved.Summary.Version, false, "publisher", default);
        Assert.NotEqual(pin.ContentDigest, latest.Summary.Published!.ContentDigest);
        Assert.Equal("Checkout", (await library.GetAsync(7, id, 1, default)).Summary.Name);
        Assert.Equal(changed, await library.ResolveAsync(7, latest.Summary.Published, true, default));
        await library.ChangeAsync(7, id, latest.Summary.Version, true, "publisher", default);
        await Assert.ThrowsAsync<InvalidOperationException>(() => second.ResolveAsync(7, pin, true, default));
        Assert.Equal(definition, await second.ResolveAsync(7, pin, false, default));
        await Assert.ThrowsAsync<ArgumentException>(() => library.SaveAsync(7,
            new(null, "Blocked", 0, definition with { PrimaryHtml = "<p>{{alert.sensorLocation}}</p><script/>" }), "editor", default));
    }
}

public sealed class AuthoredIncidentProtocolTests
{
    [Fact]
    public void Producer_matches_the_receiver_fixture_and_rejects_unsafe_or_mismatched_content()
    {
        const string file = "docs/contracts/rateldesk-incident-create.v4.fixtures.json";
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, file))) root = root.Parent;
        Assert.NotNull(root);
        using var fixture = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(root.FullName, file)));
        var body = fixture.RootElement.GetProperty("create").Deserialize<AuthoredIncidentCreate>(AutomationTraceValidation.Json)!;
        var trace = new AutomationIncidentCreate(body.ContractVersion, body.Target, body.Presentation, body.Context);
        Assert.Equal(fixture.RootElement.GetProperty("fingerprint").GetString(), ReceiverWireValidation.AuthoredFingerprint(body));
        Assert.True(ReceiverWireValidation.ValidPresentation(trace, body.Report));
        Assert.False(ReceiverWireValidation.ValidPresentation(trace, null));
        Assert.False(ReceiverWireValidation.ValidPresentation(trace, body.Report with { PrimaryHtml = "<p>ok<img src='https://example.test'/></p>" }));
        Assert.False(ReceiverWireValidation.ValidPresentation(trace, body.Report with { StaffText = "Different text" }));
        Assert.False(ReceiverWireValidation.ValidPresentation(trace, body.Report with { Subject = "token=demo" }));
        Assert.False(ReceiverWireValidation.ValidPresentation(trace with { Context = body.Context with { AlertSource = null } }, body.Report));
        Assert.False(ReceiverWireValidation.ValidPresentation(trace with
        { Presentation = body.Presentation with { TemplateId = "monitoring:" + Guid.NewGuid().ToString("D") } }, body.Report));
    }

    [Theory]
    [InlineData("sensor", true)]
    [InlineData("monitoring", false)]
    public void Prepared_report_and_receipt_bind_queue_snapshot_and_version(string kind, bool queued)
    {
        var (draft, action, previous) = RatelDeskQueueProtocolTests.Prepare();
        var peer = previous.Peer;
        var data = FlowAlertRouteTests.Alert(kind == "sensor");
        draft = draft with { Event = draft.Event with { Data = data } };
        action = action with { Event = draft.Event };
        var pin = new IncidentPresentationReference("netratel", kind + ":" + Guid.NewGuid().ToString("D"), "1",
            AutomationTraceContract.AlertContextVersion, new('a', 64), new('b', 64));
        var context = RatelDeskIncidentTemplateClient.Sample(kind, pin.SchemaVersion) with
        {
            FlowRunId = draft.RunId.ToString("D"), ActionId = draft.ActionNodeId.ToString("D"),
            AlertSource = new(draft.Event.OccurrenceId.ToString("D"),
                data.Sensor is null && data.AgentId != Guid.Empty ? data.AgentId.ToString("D") : null),
            Definition = new((data.Sensor?.Origin.SensorId ?? data.RuleId).ToString("D"), "Demo")
        };
        var rendered = IncidentReportRenderer.Render(IncidentReportRenderer.Starter(kind), context);
        var report = new AuthoredIncidentReport(rendered.Subject, rendered.PrimaryHtml, rendered.PrimaryText,
            rendered.StaffHtml, rendered.StaffText, ReceiverWireValidation.EvidenceDigest(context));
        draft = draft with { IncidentPresentation = pin, SupportGroup = queued ? draft.SupportGroup : null };
        action = action with
        {
            AssignedSupportGroupId = draft.SupportGroup?.Id, AuthoredReport = report,
            PresentationPayload = new(AuthoredIncidentContract.Version, action.PresentationPayload!.Target, pin, context)
        };
        action = action with { SemanticFingerprint = FlowContractValidation.Fingerprint(action) };
        var redirected = action with { PresentationPayload = action.PresentationPayload with
            { Target = action.PresentationPayload.Target with { CustomerId = "other-customer" } } };
        redirected = redirected with { SemanticFingerprint = FlowContractValidation.Fingerprint(redirected) };
        Assert.False(FlowContractValidation.ValidPrepared(redirected, draft));
        var rebound = action with { PresentationPayload = action.PresentationPayload with
            { Context = context with { AlertSource = new(Guid.NewGuid().ToString("D"), null) } } };
        rebound = rebound with { SemanticFingerprint = FlowContractValidation.Fingerprint(rebound) };
        Assert.False(FlowContractValidation.ValidPrepared(rebound, draft));
        var hash = new RatelDeskReceiverFingerprint();
        var builder = new ReceiverPreparationBuilder(hash);
        var evidence = builder.Build(draft, action, peer, previous.Capability, RatelDeskReceiverFixture.Now,
            null, queued ? previous.QueueCapability : null);
        Assert.True(ReceiverPreparedBinding.Valid(evidence, action, draft, RatelDeskReceiverFixture.Now, hash));
        var mutated = action with { AuthoredReport = report with { Subject = "A different title" } };
        mutated = mutated with { SemanticFingerprint = FlowContractValidation.Fingerprint(mutated) };
        Assert.False(ReceiverPreparedBinding.Valid(evidence, mutated, draft, RatelDeskReceiverFixture.Now, hash));
        Assert.Equal(AuthoredIncidentContract.Version, evidence.PresentationContract);
        var accepted = JsonNode.Parse(RatelDeskQueueProtocolTests.Receipt(evidence, action.PresentationPayload!, "app-vendor"))!;
        var receipt = accepted["integrationReceipt"]!.AsObject();
        receipt["contractVersion"] = AuthoredIncidentContract.Version;
        if (!queued) receipt.Remove("assignedSupportGroupId");
        var result = ReceiverWireValidation.Receipt(JsonSerializer.SerializeToUtf8Bytes(accepted), RatelDeskReceiverFixture.Location, evidence);
        Assert.Equal(pin, result.PresentationReceipt!.Presentation);
        receipt["contractVersion"] = ReceiverWireValidation.QueueContract;
        Assert.Throws<InvalidDataException>(() =>
            ReceiverWireValidation.Receipt(JsonSerializer.SerializeToUtf8Bytes(accepted), RatelDeskReceiverFixture.Location, evidence));
    }
}
