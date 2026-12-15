using System.Collections.Immutable;
using System.Reflection;
using System.Text.Json;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using NetRatel.API.Services.Monitoring;
using NetRatel.Application.Flows;
using NetRatel.Application.Monitoring;
using NetRatel.Application.Presence;
using NetRatel.Infrastructure.Persistence;
using NetRatel.Shared.Contracts.Flows;
using NetRatel.Shared.Contracts.Monitoring;
using NetRatel.Tests.Flows;
using Xunit;

namespace NetRatel.Tests.API;

public sealed class MonitoringFlowBridgeTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void New_disk_presentation_pins_human_identity_exact_percent_and_supported_public_routes(bool includeBytes)
    {
        var rig = new Rig();
        var key = rig.Intent.Series with { ResourceKey = "disk:/data" };
        var rule = rig.Rule with { Name = "Disk free space", Condition = new(MonitoringMetricKind.DiskFreePercent,
            MonitoringNumericUnit.Percent, 10, 12, null, null, []), BreachHold = TimeSpan.FromSeconds(60), RecoveryHold = TimeSpan.FromSeconds(30) };
        var evidence = rig.Intent.PinnedEvidence with { NumericValue = 0.01220703125,
            DiskFacts = includeBytes ? new(1024UL * 1024 * 1024, 131072, new("zfs", "pool/data", "/", "quota:data", false)) : null };
        var occurrence = rig.State.Occurrence! with { PinnedRule = rule, RaisedEvidence = evidence };
        var snapshot = MonitoringIncidentPresentation.Create(key, occurrence, "Example tenant",
            new(key.AgentId, "Backup appliance", "backup-01"), "https://monitor.example.test/ops/netratel/");
        snapshot.Title.Should().Contain("backup-01").And.Contain("/data").And.Contain("0.01% free");
        snapshot.Details.Should().Contain("99.99% used").And.Contain("below 10% for 60 seconds")
            .And.Contain("above 12% for 30 seconds").And.Contain("UTC").And.NotContain("Service: Unknown");
        snapshot.ClientUrl.Should().Be($"https://monitor.example.test/ops/netratel/clients?tenantId={key.TenantId}&clientId={key.AgentId:D}");
        snapshot.AlertUrl.Should().Be($"https://monitor.example.test/ops/netratel/monitoring?tenantId={key.TenantId}&alert={occurrence.OccurrenceId:D}");
        if (includeBytes) snapshot.Details.Should().Contain("128 KiB free / 1 GiB total").And.Contain("Filesystem: zfs");
        else { snapshot.Disk.Should().BeNull(); snapshot.Details.Should().NotContain("Capacity:"); }
        var intent = rig.Intent with { Series = key, PinnedRule = rule, PinnedEvidence = evidence, Presentation = snapshot };
        var input = MonitoringFlowEventFactory.Create(intent)!;
        FlowContractValidation.ValidEnvelope(input).Should().BeTrue();
        input.Data!.ClientName.Should().Be("Backup appliance"); input.Data.NumericValue.Should().Be(0.01220703125);
        input.Data.Presentation.Should().Be(snapshot);
        var oldStock = new FlowIncidentMappingDto(FlowMonitoringMappingFields.HistoricalTitle, FlowMonitoringMappingFields.HistoricalDescription);
        var upgraded = FlowPureEvaluation.Map(oldStock, input.Data);
        upgraded.Title.Should().Be(snapshot.Title); upgraded.Description.Should().Be(snapshot.Details);
        FlowPureEvaluation.Map(new("Custom {clientName}", "Raw {value}"), input.Data).Description.Should().Be("Raw 0.01220703125");
        FlowPureEvaluation.FieldValue("diskFree", input.Data).Should().Be(includeBytes ? "128 KiB" : "");
        FlowPureEvaluation.FieldValue("hostname", input.Data).Should().Be("backup-01");
        MonitoringFlowEventFactory.Create(intent with { Presentation = snapshot with { TenantId = key.TenantId + 1 } }).Should().BeNull();
        FlowContractValidation.ValidEnvelope(input with { TenantId = key.TenantId + 1 }).Should().BeFalse();
        MonitoringFlowEventFactory.Create(intent with { Presentation = snapshot with { OccurrenceId = Guid.NewGuid() } }).Should().BeNull();
    }

    [Fact]
    public void Missing_deleted_identity_and_missing_public_base_have_readable_explicit_fallbacks()
    {
        var rig = new Rig();
        var snapshot = MonitoringIncidentPresentation.Create(rig.Intent.Series, rig.State.Occurrence!, null, null, null);
        snapshot.ClientName.Should().Be("Client details unavailable");
        snapshot.Title.Should().NotContain(rig.Client.AgentId.ToString("D"));
        snapshot.ClientUrl.Should().BeNull(); snapshot.AlertUrl.Should().BeNull();
        snapshot.Details.Should().Contain("Links unavailable");
        var deleted = MonitoringIncidentPresentation.Create(rig.Intent.Series, rig.State.Occurrence!, "Example tenant",
            new(rig.Client.AgentId, "Archived computer", Deleted: true), "https://monitor.example.test");
        deleted.ClientName.Should().Be("Archived computer (deleted)");
        snapshot.Should().NotBe(deleted);
    }

    [Fact]
    public void Availability_presentation_ignores_parent_disk_name_and_service_presentation_retains_actual_state()
    {
        var rig = new Rig();
        var occurrence = rig.State.Occurrence!;
        var offline = occurrence with { PinnedRule = rig.Rule with { Name = "Disk free space", AlertIfOffline = true },
            RaisedEvidence = occurrence.RaisedEvidence with { NumericValue = 2, OfflineSummary = new(2, 4, "backup-01, worker-02", false) } };
        var grouped = MonitoringIncidentPresentation.Create(MonitoringOfflinePresentation.Series(rig.Rule.TenantId, rig.Rule.RuleId), offline,
            "Example tenant", null, "https://monitor.example.test");
        grouped.Title.Should().Contain("Client availability").And.Contain("2 offline").And.NotContain("Disk free space");
        grouped.Details.Should().Contain("backup-01, worker-02").And.NotContain("Service:");
        grouped.ClientUrl.Should().BeNull(); grouped.AlertUrl.Should().NotBeNull();
        var service = occurrence with { PinnedRule = rig.Rule with { Name = "Database service", Condition = new(MonitoringMetricKind.ServiceExpectedState,
            null, null, null, "example.service", NetRatel.Shared.Contracts.Services.ClientServicePlatform.LinuxSystemd,
            [NetRatel.Shared.Contracts.Services.ClientServiceState.Running]) },
            RaisedEvidence = occurrence.RaisedEvidence with { NumericValue = null, ServiceState = NetRatel.Shared.Contracts.Services.ClientServiceState.Failed } };
        var detail = MonitoringIncidentPresentation.Create(rig.Intent.Series with { ResourceKey = "service:example.service" }, service,
            "Example tenant", new(rig.Client.AgentId, "worker-02"), null);
        detail.Details.Should().Contain("Failed").And.Contain("Running").And.NotContain("free space");
    }

    [Fact]
    public void Presentation_budgets_preserve_valid_Unicode_and_do_not_invent_links_for_an_oversized_public_prefix()
    {
        var rig = new Rig();
        var key = rig.Intent.Series with { ResourceKey = "disk:/" + new string('界', 506) };
        var snapshot = MonitoringIncidentPresentation.Create(key, rig.State.Occurrence!, new string('界', 128),
            new(key.AgentId, new string('界', 256), new string('界', 256)),
            "https://monitor.example.test/" + new string('x', 1500));
        MonitoringPresentationSnapshot.IsValid(snapshot).Should().BeTrue();
        JsonSerializer.SerializeToUtf8Bytes(snapshot).Length.Should().BeLessThanOrEqualTo(MonitoringPresentationSnapshot.MaximumBytes);
        snapshot.ClientUrl.Should().BeNull(); snapshot.AlertUrl.Should().BeNull();
        snapshot.Details.Should().Contain("Links unavailable");
        MonitoringFlowEventFactory.Create(rig.Intent with { Series = key, Presentation = snapshot }).Should().NotBeNull();
    }

    [Fact]
    public void Absent_presentation_keeps_legacy_canonical_serialization_and_stock_mapping()
    {
        var rig = new Rig();
        var input = MonitoringFlowEventFactory.Create(rig.Intent)!;
        JsonSerializer.Serialize(input).Should().NotContain("Presentation");
        JsonSerializer.Serialize(rig.Intent).Should().NotContain("Presentation").And.NotContain("DiskFacts");
        var mapping = new FlowIncidentMappingDto(FlowMonitoringMappingFields.HistoricalTitle, FlowMonitoringMappingFields.HistoricalDescription);
        FlowPureEvaluation.Map(mapping, input.Data!).Should().Be(FlowPureEvaluation.Map(new(FlowMonitoringMappingFields.Title, FlowMonitoringMappingFields.Description), input.Data!));
    }

    [Fact]
    public void Admitted_escaped_keys_and_authority_keep_existing_envelope_budget_with_explicit_bounded_presentation()
    {
        var rig = new Rig();
        var key = rig.Intent.Series with { ResourceKey = new string('界', 512) };
        var rule = rig.Rule with { Name = new string('界', 128), ExecutionPrincipalId = new string('界', 256),
            ExecutionCredentialId = new string('界', 256) };
        var original = rig.Intent with { Series = key, PinnedRule = rule };
        MonitoringFlowEventFactory.Create(original).Should().NotBeNull();
        var snapshot = MonitoringIncidentPresentation.Create(key, rig.State.Occurrence! with { PinnedRule = rule },
            "Example tenant", new(key.AgentId, "backup-01"), "https://monitor.example.test/ops");
        var intent = original with { Presentation = snapshot };
        var bounded = MonitoringFlowEventFactory.Create(intent)!;
        bounded.Should().NotBeNull(); FlowContractValidation.ValidEnvelope(bounded).Should().BeTrue();
        JsonSerializer.SerializeToUtf8Bytes(bounded).Length.Should().BeLessThanOrEqualTo(FlowLimits.MaximumEventBytes);
        bounded.Data!.NumericValue.Should().Be(original.PinnedEvidence.NumericValue);
        bounded.Data.Resource.Should().Be(key.ResourceKey);
        if (bounded.Data.Presentation is null) bounded.Data.ClientName.Should().Contain("omitted");
        else Assert.True(bounded.Data.Presentation.Details.Contains("truncated", StringComparison.Ordinal) ||
            bounded.Data.Presentation.Details.Contains("transport limit", StringComparison.Ordinal));
        JsonSerializer.Serialize(MonitoringFlowEventFactory.Create(intent)).Should().Be(JsonSerializer.Serialize(bounded));
        intent.Presentation.Should().Be(snapshot);
    }

    [Theory]
    [InlineData("tenant")]
    [InlineData("authority")]
    [InlineData("resource")]
    [InlineData("time")]
    [InlineData("client")]
    public void CanonicalEnvelopeRetainsImmutableIntentAndRejectsAlteration(string field)
    {
        var rig = new Rig();
        var canonical = MonitoringFlowEventFactory.Create(rig.Intent)!;
        canonical.Should().Be(MonitoringCanonicalFlowEvent.Create(rig.Intent));
        rig.Clock.Now = rig.Clock.Now.AddHours(1);
        MonitoringFlowEventFactory.Create(rig.Intent).Should().Be(canonical);
        canonical.Data.ClientName.Should().Be(rig.Client.AgentId.ToString("D"));
        canonical.OccurredAtUtc.Should().Be(rig.Intent.AtUtc);
        var altered = field switch
        {
            "tenant" => canonical with { TenantId = canonical.TenantId + 1 },
            "authority" => canonical with { Authority = canonical.Authority with { PrincipalId = "other" } },
            "resource" => canonical with { Data = canonical.Data with { Resource = "other" } },
            "time" => canonical with { OccurredAtUtc = canonical.OccurredAtUtc.AddSeconds(1) },
            _ => canonical with { Data = canonical.Data with { ClientName = "un-pinned friendly name" } }
        };
        MonitoringFlowEventFactory.Matches(altered, rig.Intent).Should().BeFalse();
    }

    [Fact]
    public void GroupedOfflineIntentUsesTheSameValidEnvelopeAtTheBridgeAndPersistenceBoundary()
    {
        var rig = new Rig();
        var summary = new MonitoringOfflineSnapshotDto(11, 11, "", true);
        var intent = rig.Intent with
        {
            Series = MonitoringOfflinePresentation.Series(rig.Client.TenantId, rig.Rule.RuleId),
            PinnedRule = rig.Rule with { AlertIfOffline = true, Targets = new(MonitoringTargetMode.Selected, [], [Guid.NewGuid()]) },
            PinnedEvidence = rig.Intent.PinnedEvidence with { NumericValue = 11, OfflineSummary = summary },
            OfflineSummary = summary
        };
        var input = MonitoringFlowEventFactory.Create(intent);
        input.Should().NotBeNull();
        input.Should().Be(MonitoringCanonicalFlowEvent.Create(intent));
        FlowContractValidation.ValidEnvelope(input!).Should().BeTrue();
        input!.Data.AgentId.Should().Be(Guid.Empty);
        input.Data.ClientName.Should().Be("Monitored clients");
        input.Data.Resource.Should().Be(MonitoringOfflinePresentation.ResourceKey);
        input.Data.Metric.Should().Be("ClientOffline");
        input.Data.OfflineSummary.Should().Be(summary);
        MonitoringOfflinePresentation.IsValid(input.Data.OfflineSummary).Should().BeTrue();
    }

    [Fact]
    public async Task NewLeasePersistsRealHandoffBeforePendingAndStopsWhenLeaseIsLost()
    {
        var rig = new Rig();
        (await rig.Processor.ProcessLeaseAsync(rig.Lease, default)).Should().BeTrue();
        rig.Operations.Should().Equal("enqueue", "handoff", "complete:Pending");
        rig.CapturedEnvelope.Should().Be(MonitoringFlowEventFactory.Create(rig.Intent));
        rig.Completion!.Lease.FlowRunId.Should().Be(rig.Run.Id);
        rig.Completion.Outcome.Should().BeNull();

        var lost = new Rig { HandoffAccepted = false };
        (await lost.Processor.ProcessLeaseAsync(lost.Lease, default)).Should().BeFalse();
        lost.Operations.Should().Equal("enqueue", "handoff");
        lost.Completion.Should().BeNull();
    }

    [Theory]
    [InlineData(FlowRunStatus.Queued)]
    [InlineData(FlowRunStatus.Running)]
    [InlineData(FlowRunStatus.RetryWaiting)]
    public async Task KnownRunClaimsOnlyPollAndNeverFabricateACompletedOutcome(FlowRunStatus status)
    {
        var rig = new Rig();
        rig.Run = rig.Run with { Status = status };
        (await rig.Processor.ProcessLeaseAsync(rig.Lease with { FlowRunId = rig.Run.Id }, default)).Should().BeTrue();
        rig.Operations.Should().Equal("complete:Pending");
        rig.Completion!.Outcome.Should().BeNull();
    }

    [Fact]
    public async Task LostMarkerFindsAlreadyCompletedRunWithoutEnqueueAndUsesMonotonicReceiptTime()
    {
        var rig = new Rig();
        rig.SetSuccessfulRun(rig.Clock.Now.AddSeconds(-10));
        var unknownAt = rig.Clock.Now.AddSeconds(-5);
        rig.State = rig.Evaluator.RecordFlowOutcome(rig.State, rig.Intent.OccurrenceId, rig.Intent.EventId,
            new(null, MonitoringFlowOutcomeKind.DeliveryUnknown, unknownAt, "lost_handoff_marker")).State;
        rig.Clock.Now = rig.Clock.Now.AddSeconds(5);
        (await rig.Processor.ReconcileReceiptAsync(new(rig.Lease.OutboxId, rig.Intent, null), default)).Should().BeTrue();
        rig.FindCalls.Should().Be(1);
        rig.Operations.Should().Equal("reconcile");
        rig.Reconciled!.OccurredAtUtc.Should().Be(rig.Clock.Now).And.BeAfter(unknownAt);
        rig.Reconciled.Receipt!.IncidentId.Should().Be("incident-123");
        rig.State.Occurrence!.FlowOutcome.Should().Be(rig.Reconciled);
        rig.Run.CompletedAtUtc.Should().BeBefore(unknownAt);
    }

    [Fact]
    public async Task UnknownWithoutAnExactExistingRunRemainsLookupOnly()
    {
        var rig = new Rig { ReturnRun = false };
        (await rig.Processor.ReconcileReceiptAsync(new(rig.Lease.OutboxId, rig.Intent, null), default)).Should().BeFalse();
        rig.FindCalls.Should().Be(1);
        rig.Operations.Should().BeEmpty();
    }

    [Theory]
    [InlineData("event")]
    [InlineData("occurrence")]
    [InlineData("version")]
    public async Task ForeignFlowReceiptCannotCompleteMonitoringEpisode(string field)
    {
        var rig = new Rig();
        rig.SetSuccessfulRun(rig.Clock.Now);
        rig.Run = field switch
        {
            "event" => rig.Run with { EventId = Guid.NewGuid() },
            "occurrence" => rig.Run with { OccurrenceId = Guid.NewGuid() },
            _ => rig.Run with { FlowVersionId = Guid.NewGuid() }
        };
        (await rig.Processor.ReconcileReceiptAsync(new(rig.Lease.OutboxId, rig.Intent, null), default)).Should().BeFalse();
        rig.Operations.Should().BeEmpty();
    }

    [Fact]
    public async Task SuccessfulPersistedReceiptCannotBeDiscardedByContradictoryFailureMetadata()
    {
        var rig = new Rig();
        rig.SetSuccessfulRun(rig.Clock.Now);
        rig.Run = rig.Run with { Status = FlowRunStatus.Failed };
        (await rig.Processor.ProcessLeaseAsync(rig.Lease with { FlowRunId = rig.Run.Id }, default)).Should().BeTrue();
        rig.Completion!.Status.Should().Be(MonitoringOutboxStatus.Pending);
        rig.Completion.Outcome.Should().BeNull();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Notification_only_and_partial_group_runs_settle_with_real_action_counts_and_preserve_incident_receipts(bool notificationOnly)
    {
        var rig = new Rig(); var graph = NetRatel.Tests.Flows.FlowTestData.GroupGraph();
        if (notificationOnly) graph = graph with { Nodes = graph.Nodes.Select(node => node.Kind == FlowNodeKind.ActionGroup
            ? node with { Actions = node.Actions!.Where(action => action.Kind == FlowActionKind.Discord).ToArray() } : node).ToArray() };
        rig.Version = rig.Version with { Graph = graph,
            ConfigurationHash = FlowContractValidation.Hash(JsonSerializer.SerializeToUtf8Bytes(graph, new JsonSerializerOptions(JsonSerializerDefaults.Web))) };
        rig.Run = rig.Run with { Status = notificationOnly ? FlowRunStatus.Succeeded : FlowRunStatus.PartiallySucceeded,
            CompletedAtUtc = rig.Clock.Now, Code = notificationOnly ? "execution-completed" : "actions-partially-succeeded" };
        rig.ActionResults = FlowGraphValidator.ActionTargets(graph).Select(action => new FlowActionSummaryDto(action.Id, "persisted-key-" + action.Id,
            !notificationOnly && action.Kind == FlowActionKind.Discord ? FlowActionStatus.Failed : FlowActionStatus.Succeeded, 1, 1,
            "target-result", !notificationOnly && action.Kind == FlowActionKind.Discord ? null : new("accepted-" + action.Kind)) { Kind = action.Kind }).ToArray();
        (await rig.Processor.ReconcileReceiptAsync(new(rig.Lease.OutboxId, rig.Intent, rig.Run.Id), default)).Should().BeTrue();
        var outcome = rig.Reconciled!;
        outcome.Outcome.Should().Be(notificationOnly ? MonitoringFlowOutcomeKind.Succeeded : MonitoringFlowOutcomeKind.PartiallySucceeded);
        outcome.ActionResults.Should().Be(notificationOnly ? new MonitoringFlowActionCountsDto(1, 1, 0, 0) : new(3, 2, 1, 0));
        if (notificationOnly) outcome.Receipt.Should().BeNull();
        else outcome.Receipt!.IncidentId.Should().Be("accepted-RatelDeskIncident");
        rig.State.Occurrence!.FlowDispatchDisposition.Should().Be(notificationOnly
            ? MonitoringFlowDispatchDisposition.Completed : MonitoringFlowDispatchDisposition.PartiallySucceeded);
        (await rig.Processor.ProcessLeaseAsync(rig.Lease with { FlowRunId = rig.Run.Id }, default)).Should().BeTrue();
        rig.Completion!.Status.Should().Be(MonitoringOutboxStatus.Completed);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Active_picker_and_historical_pin_use_exact_version_name_source_and_revision(bool sensor)
    {
        var rig = new Rig();
        var provider = new PublishedMonitoringFlowProvider(rig.Flows);
        var original = rig.Version.Graph;
        var graph = original with { Nodes = original.Nodes.Select(node => node.Kind == FlowNodeKind.CreateIncident
            ? node with { IncidentPresentation = FlowAlertRouteTests.Report(sensor) } : node).ToArray() };
        rig.Version = rig.Version with { Graph = graph, ConfigurationHash = FlowGraphSerialization.Hash(graph) };
        var id = rig.Version.Id;
        var tenant = rig.Client.TenantId;
        var option = (await provider.ListPublishedAsync(tenant, 200, default)).Single();
        (sensor ? option.SensorIssue : option.InfrastructureIssue).Should().BeNull();
        var issue = sensor ? option.InfrastructureIssue : option.SensorIssue;
        issue!.Code.Should().Be("incident_template_source_incompatible");
        issue.ActionId.Should().Be(graph.Nodes.Single(node => node.Kind == FlowNodeKind.CreateIncident).Id);
        issue.ReportRevision.Should().Be("2");
        (await provider.IsSourceCompatibleAsync(tenant, id, sensor, default)).Should().BeTrue();
        (await provider.IsSourceCompatibleAsync(tenant, id, !sensor, default)).Should().BeFalse();
        rig.ActiveVersionId = Guid.NewGuid();
        var pinned = await provider.ReadVersionAsync(tenant, id, default);
        pinned!.Name.Should().Be("Real published flow");
        pinned.Version.Should().Be(1);
        pinned.ActiveVersion.Should().Be(2);
        pinned.PublishedFlowVersionId.Should().Be(id);
        (await provider.ReadVersionAsync(tenant + 1, id, default)).Should().BeNull();
        rig.DefinitionEnabled = false;
        (await provider.ReadVersionAsync(tenant, id, default))!.Disabled.Should().BeTrue();
    }

    [Fact]
    public async Task ImmutablePublishedVersionRemainsValidWhenDefinitionIsDisabledAndHashCorruptionFails()
    {
        var rig = new Rig { DefinitionEnabled = false };
        var provider = new PublishedMonitoringFlowProvider(rig.Flows);
        (await provider.IsPublishedAsync(rig.Client.TenantId, rig.Version.Id, default)).Should().BeTrue();
        rig.DefinitionDeletedAt = rig.Clock.Now;
        (await provider.IsPublishedAsync(rig.Client.TenantId, rig.Version.Id, default)).Should().BeFalse();
        rig.DefinitionDeletedAt = null;
        (await provider.ListPublishedAsync(rig.Client.TenantId, 200, default)).Should().BeEmpty();
        rig.Version = rig.Version with { ConfigurationHash = new string('0', 64) };
        (await provider.IsPublishedAsync(rig.Client.TenantId, rig.Version.Id, default)).Should().BeFalse();
    }

    [Fact]
    public async Task UnsupportedProviderCannotGrantPhysicalAuthorityAndCanonicalIntentDeniesForeignEnvelope()
    {
        var rig = new Rig();
        await using var db = new OrchestratorDbContext(new DbContextOptionsBuilder<OrchestratorDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString("N")).Options);
        var verifier = Proxy<IFlowExecutionAuthorityVerifier>((_, _) => Task.FromResult(true));
        var guard = new MonitoringFlowDispatchGuard(db, verifier, rig.Clock);
        var input = MonitoringFlowEventFactory.Create(rig.Intent)!;
        // An in-memory provider has no committed owner/acceptance guard and must not grant physical authority.
        (await guard.CanDispatchAsync(input)).Allowed.Should().BeFalse();
        MonitoringFlowEventFactory.Matches(input with { TenantId = input.TenantId + 1 }, rig.Intent).Should().BeFalse();
        MonitoringFlowEventFactory.Matches(input with { Authority = input.Authority with { PrincipalId = "forged" } }, rig.Intent).Should().BeFalse();
        (await guard.CanDispatchAsync(input with { TenantId = input.TenantId + 1 })).Allowed.Should().BeFalse();
        (await guard.CanDispatchAsync(input with { Authority = input.Authority with { PrincipalId = "forged" } })).Allowed.Should().BeFalse();
    }

    private sealed class Rig
    {
        public Clock Clock { get; } = new();
        public ClientKey Client { get; } = new(12, Guid.NewGuid());
        public MonitoringSeriesEvaluator Evaluator { get; }
        public MonitoringRuleDto Rule { get; }
        public MonitoringSeriesState State { get; set; }
        public MonitoringOutboxIntent Intent { get; }
        public MonitoringEvidenceFence Fence { get; }
        public MonitoringOutboxLease Lease { get; }
        public FlowVersionDto Version { get; set; }
        public FlowRunSummaryDto Run { get; set; }
        public Guid? ActiveVersionId { get; set; }
        public bool DefinitionEnabled { get; set; } = true;
        public DateTimeOffset? DefinitionDeletedAt { get; set; }
        public bool ReturnRun { get; set; } = true;
        public bool HandoffAccepted { get; set; } = true;
        public int FindCalls { get; private set; }
        public List<string> Operations { get; } = [];
        public MonitoringOutboxCompletion? Completion { get; private set; }
        public MonitoringFlowOutcomeDto? Reconciled { get; private set; }
        public FlowEventEnvelope? CapturedEnvelope { get; private set; }
        public FlowActionReceiptDto? Receipt { get; private set; }
        public IReadOnlyList<FlowActionSummaryDto>? ActionResults { get; set; }
        public IMonitoringStore Store { get; }
        public IFlowDefinitionService Flows { get; }
        public MonitoringFlowOutboxProcessor Processor { get; }

        public Rig()
        {
            var template = FlowGraphTemplates.IncidentFromAlert();
            var graph = template with { Nodes = template.Nodes.Select(node => node.Kind == FlowNodeKind.CreateIncident
                ? node with { ConnectorId = Guid.NewGuid(), ConnectorRevision = 1 } : node).ToArray() };
            Version = new(Guid.NewGuid(), Guid.NewGuid(), Client.TenantId, 1, graph,
                FlowContractValidation.Hash(JsonSerializer.SerializeToUtf8Bytes(graph, new JsonSerializerOptions(JsonSerializerDefaults.Web))),
                Guid.NewGuid().ToString("D"), Clock.Now);
            Rule = new(Client.TenantId, Guid.NewGuid(), 1, 1, "CPU high", true, MonitoringSeverity.Critical,
                new(MonitoringTargetMode.Selected, [Client.AgentId], []),
                new(MonitoringMetricKind.CpuUsagePercent, MonitoringNumericUnit.Percent, 90, 75, null, null, []),
                TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(60), Version.Id, Version.PublishedBy);
            var key = new MonitoringSeriesKey(Client.TenantId, Rule.RuleId, Client.AgentId, "cpu");
            Fence = new(Client, Guid.NewGuid(), 1, Guid.NewGuid());
            Evaluator = new(Clock);
            var initial = Evaluator.CreateInitial(key, Rule);
            Clock.Now = Clock.Now.AddSeconds(1);
            MonitoringObservationDto Observation(ulong sequence) => new(key, new(1, sequence), Fence.EvidenceStreamId,
                Clock.Now, Clock.Now, true, true, NumericValue: 95);
            var pending = Evaluator.Evaluate(initial, Rule, Observation(1), 1, Fence.EvidenceStreamId, []);
            Clock.Now = Clock.Now.AddSeconds(1);
            var raised = Evaluator.Evaluate(pending.State, Rule, Observation(2), 1, Fence.EvidenceStreamId, []);
            State = raised.State;
            Intent = raised.Outbox.Single();
            Clock.Now = Clock.Now.AddSeconds(20);
            Lease = new(Guid.NewGuid(), Intent, Guid.NewGuid(), Guid.NewGuid(), 1, Clock.Now.AddSeconds(60), 1);
            Run = new(Guid.NewGuid(), Version.FlowId, Version.Id, Intent.EventId, Intent.OccurrenceId,
                FlowRunStatus.Queued, Intent.AtUtc, null);
            Store = Proxy<IMonitoringStore>((method, arguments) => method.Name switch
            {
                nameof(IMonitoringStore.LoadSeriesAsync) => Task.FromResult<MonitoringSeriesState?>(State),
                nameof(IMonitoringStore.MarkOutboxHandedOffAsync) => Mark(),
                nameof(IMonitoringStore.CompleteOutboxAsync) => Complete((MonitoringOutboxCompletion)arguments![0]!),
                nameof(IMonitoringStore.ReconcileOutboxOutcomeAsync) => Reconcile((MonitoringFlowOutcomeDto)arguments![1]!),
                _ => throw new NotSupportedException(method.Name)
            });
            Flows = Proxy<IFlowDefinitionService>((method, _) => method.Name switch
            {
                nameof(IFlowDefinitionService.GetVersionAsync) => Task.FromResult<FlowVersionDto?>(Version),
                nameof(IFlowDefinitionService.GetRunByIdAsync) => Task.FromResult<FlowRunDetailDto?>(new(Run,
                    MonitoringFlowEventFactory.Create(Intent)!.Data, ActionResults ?? (Receipt is null ? [] :
                    [new(Version.Graph.Nodes.Single(node => node.Kind == FlowNodeKind.CreateIncident).Id, "persisted-action-key", FlowActionStatus.Succeeded, 1, 1, "incident-created", Receipt)]))),
                nameof(IFlowDefinitionService.ListAsync) => Task.FromResult<IReadOnlyList<FlowDefinitionDto>>([Definition()]),
                nameof(IFlowDefinitionService.GetMetadataAsync) => Task.FromResult<FlowSummaryDto?>(new(Definition().Id, Definition().TenantId,
                    Definition().Name, Definition().Revision, Definition().Enabled, Definition().PublishedVersionId,
                    Definition().PublishedVersionNumber, Definition().UpdatedAtUtc, DeletedAtUtc: DefinitionDeletedAt)),
                nameof(IFlowDefinitionService.GetAsync) => Task.FromResult<FlowDefinitionDto?>(Definition()),
                _ => throw new NotSupportedException(method.Name)
            });
            var ingress = Proxy<IFlowEventIngress>((method, arguments) => method.Name switch
            {
                nameof(IFlowEventIngress.EnqueueAsync) => Enqueue((FlowEventEnvelope)arguments![0]!),
                nameof(IFlowEventIngress.GetOutcomeAsync) => Task.FromResult<FlowRunSummaryDto?>(ReturnRun ? Run : null),
                nameof(IFlowEventIngress.FindOutcomeAsync) => Find(),
                _ => throw new NotSupportedException(method.Name)
            });
            Processor = new(Store, ingress, Flows, Clock);
        }

        public void SetSuccessfulRun(DateTimeOffset completed)
        {
            Run = Run with { Status = FlowRunStatus.Succeeded, CompletedAtUtc = completed, Code = "execution-completed" };
            Receipt = new("incident-123", "tracking-9", "https://desk.example/incidents/123");
        }
        private FlowDefinitionDto Definition() => new(Version.FlowId, Client.TenantId, "Real published flow", 1,
            DefinitionEnabled, Version.Graph, ActiveVersionId ?? Version.Id, ActiveVersionId is null ? Version.VersionNumber : 2, Clock.Now);
        private Task<FlowIngressResult> Enqueue(FlowEventEnvelope input)
        {
            Operations.Add("enqueue"); CapturedEnvelope = input;
            return Task.FromResult(new FlowIngressResult(FlowIngressDisposition.Enqueued, Run.Id));
        }
        private Task<bool> Mark() { Operations.Add("handoff"); return Task.FromResult(HandoffAccepted); }
        private Task<bool> Complete(MonitoringOutboxCompletion completion)
        {
            Operations.Add($"complete:{completion.Status}"); Completion = completion; return Task.FromResult(true);
        }
        private Task<bool> Reconcile(MonitoringFlowOutcomeDto outcome)
        {
            Operations.Add("reconcile");
            State = Evaluator.RecordFlowOutcome(State, Intent.OccurrenceId, Intent.EventId, outcome).State;
            Reconciled = outcome; return Task.FromResult(true);
        }
        private Task<FlowRunSummaryDto?> Find() { FindCalls++; return Task.FromResult<FlowRunSummaryDto?>(ReturnRun ? Run : null); }
    }

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = new(2026, 10, 2, 0, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
    }

    public class InterfaceProxy : DispatchProxy
    {
        public Func<MethodInfo, object?[]?, object?> Handler { get; set; } = null!;
        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) => Handler(targetMethod!, args);
    }
    private static T Proxy<T>(Func<MethodInfo, object?[]?, object?> handler) where T : class
    {
        var value = DispatchProxy.Create<T, InterfaceProxy>();
        ((InterfaceProxy)(object)value).Handler = handler;
        return value;
    }
}
