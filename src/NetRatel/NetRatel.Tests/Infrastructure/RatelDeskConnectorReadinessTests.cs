using System.Net;
using System.Security.Claims;
using AutomationTrace;
using AutomationTrace.Contracts;
using NetRatel.Tests.Flows;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using AwesomeAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using NetRatel.Application.RatelDesk;
using NetRatel.Infrastructure.Persistence;
using NetRatel.Infrastructure.RatelDesk;
using NetRatel.Infrastructure.ServiceIdentity;
using NetRatel.Shared.Contracts.RatelDesk;
using NetRatel.Shared.Operations;
using NetRatel.Tests.API;
using Xunit;
using NetRatel.Application.Events;
using NetRatel.Shared.SystemPairing;
using Microsoft.EntityFrameworkCore;

namespace NetRatel.Tests.Infrastructure;

public sealed class RatelDeskConnectorReadinessTests
{
    [Fact]
    public async Task Renaming_a_connector_preserves_its_approved_revision_and_readiness()
    {
        var fixture = new Fixture();
        var before = fixture.Store.Current;
        var service = new RatelDeskConnectorService(fixture.Store, new Authority(), fixture.Receiver);
        var saved = await service.SaveAsync(before.TenantId, before.Id,
            new(before.Revision, before.Configuration with { Name = "Renamed connector" }), new(), default);

        saved.Configuration.Name.Should().Be("Renamed connector");
        saved.Revision.Should().Be(before.Revision);
        saved.AutomaticDeliveryAvailable.Should().BeTrue();
        fixture.Store.Current.Readiness.Should().Be(before.Readiness);
        fixture.Store.Current.RowVersion.Should().Be(before.RowVersion + 1);
    }

    [Fact]
    public void Equivalent_credential_rotation_preserves_only_the_proven_route()
    {
        var legacy = RatelDeskReceiverFixture.Peer();
        var approved = legacy with { SemanticGrantHash = new string('b', 64) };
        var rotated = approved with { LinkRevision = 2, GrantHash = new string('c', 64), ClientId = "rotated-client" };

        PairingRatelDeskBindingResolver.SameApprovedRoute(approved, rotated).Should().BeTrue();
        PairingRatelDeskBindingResolver.SameApprovedRoute(legacy, approved).Should().BeTrue();
        PairingRatelDeskBindingResolver.SameApprovedRoute(legacy, rotated).Should().BeFalse();
        PairingRatelDeskBindingResolver.SameApprovedRoute(approved, rotated with { SemanticGrantHash = new string('d', 64) }).Should().BeFalse();
        PairingRatelDeskBindingResolver.SameApprovedRoute(approved, rotated with { SourceNamespaceId = Guid.NewGuid() }).Should().BeFalse();
        PairingRatelDeskBindingResolver.SameApprovedRoute(approved, rotated with { LocalTenantId = approved.LocalTenantId + 1 }).Should().BeFalse();
    }

    [Theory]
    [InlineData("capability-endpoint", "receiver-capabilities", "receiver-endpoint-mismatch")]
    [InlineData("receipt-token", "receipt-token", "business-access-rejected")]
    [InlineData("target-json", "receiver-targets", "receiver-json-unverified")]
    [InlineData("wrapped-endpoint", "receiver-capabilities", "receiver-endpoint-outside-approved-api-base")]
    [InlineData("wrapped-private", "receiver-capabilities", "receiver-transport-unavailable")]
    [InlineData("cleanup-failure", "receiver-capabilities", "receiver-endpoint-outside-approved-api-base")]
    [InlineData("deployment-origin", "paired-binding", "receiver-deployment-origin-denied")]
    [InlineData("deployment-policy", "paired-binding", "receiver-deployment-policy-invalid")]
    [InlineData("address-blocked", "receiver-capabilities", "receiver-address-blocked")]
    [InlineData("persistence", "readiness-persistence", "receiver-persistence-unavailable")]
    public async Task Readiness_failures_identify_the_original_stage_without_exposing_peer_or_exception_text(string fault, string stage, string reason)
    {
        const string privateValue = "synthetic-private-token-must-not-appear";
        var fixture = new Fixture(); var before = fixture.Store.Current; var peer = before.Readiness!.Peer;
        fixture.Bindings.OnCapture = (_, _) => Task.FromResult(peer);
        fixture.Bindings.Bearer = privateValue;
        fixture.Transport.OnCapabilities = current =>
        {
            if (fault is "wrapped-endpoint" or "cleanup-failure")
                throw new HttpRequestException(privateValue, new InvalidDataException("receiver-endpoint-outside-approved-api-base"));
            if (fault == "wrapped-private") throw new HttpRequestException(privateValue, new InvalidDataException(privateValue));
            if (fault == "address-blocked")
            {
                var blocked = new ArgumentException(privateValue); blocked.Data["Pairing.NetworkPolicyRejected"] = true;
                throw new HttpRequestException(privateValue, blocked);
            }
            var body = JsonNode.Parse(RatelDeskReceiverFixture.Capability(current))!;
            if (fault == "capability-endpoint") body["createEndpoint"] = "https://different-api.example.test/api/v1/incidents/";
            return ReceiverWireValidation.Capability(Encoding.UTF8.GetBytes(body.ToJsonString()), current, RatelDeskReceiverFixture.Now);
        };
        if (fault == "receipt-token") fixture.Bindings.OnBearer = () => throw new NetRatel.Shared.SystemPairing.PairingException(401, "business-access-rejected", privateValue);
        if (fault == "deployment-origin") fixture.Bindings.OnCapture = (_, _) => throw new UnauthorizedAccessException("receiver-deployment-origin-denied");
        if (fault == "deployment-policy") fixture.Bindings.OnCapture = (_, _) => throw new InvalidOperationException("receiver-deployment-policy-invalid");
        if (fault == "cleanup-failure") fixture.Store.BeforeComplete = observation =>
        {
            if (observation is null) throw new DbUpdateException(privateValue);
        };
        fixture.Transport.OnTargets = fault == "persistence" ? () => { } : () => throw new JsonException(privateValue);
        if (fault == "persistence") fixture.Store.BeforeComplete = observation =>
        {
            if (observation is not null) throw new DbUpdateException(privateValue);
        };
        var result = await fixture.Receiver.TestAsync(before, default);
        result.Code.Should().Be(reason);
        result.AutomaticDeliveryAvailable.Should().BeFalse();
        var json = JsonSerializer.Serialize(result, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        json.Should().NotContain(privateValue).And.NotContain("different-api.example.test");
        using var document = JsonDocument.Parse(json);
        var diagnostic = document.RootElement.GetProperty("diagnostic");
        diagnostic.GetProperty("stage").GetString().Should().Be(stage);
        diagnostic.GetProperty("code").GetString().Should().Be(reason);
        Guid.TryParseExact(diagnostic.GetProperty("reference").GetString(), "N", out _).Should().BeTrue();
        diagnostic.GetProperty("reference").GetString().Should().Be(Correlation.Reference);
        if (fault != "receipt-token") diagnostic.GetProperty("httpStatus").ValueKind.Should().Be(JsonValueKind.Null);
        else diagnostic.GetProperty("httpStatus").GetInt32().Should().Be(401);
        fixture.Store.Current.Readiness.Should().Be(before.Readiness);
        fixture.Store.Current.LastReadinessCode.Should().Be(fault == "cleanup-failure"
            ? RatelDeskConnectorStore.ReadinessVerificationInProgress : reason);
        fixture.Store.Current.Authentication.Should().Be(before.Authentication);
        fixture.Store.Current.Configuration.Should().Be(before.Configuration);
        if (fault == "receipt-token") { result.Status.Should().Be(RatelDeskConnectionTestStatus.AuthenticationRejected); fixture.Transport.Calls.Should().Be(0); }
    }
    [Fact]
    public async Task A_different_canonical_receiver_identity_has_a_specific_safe_result_without_authorizing_delivery()
    {
        var fixture = new Fixture(RatelDeskAuthenticationMode.PairedSystem);
        var before = fixture.Store.Current;
        fixture.Bindings.OnCapture = (_, _) => Task.FromResult(before.Readiness!.Peer);
        fixture.Bindings.Bearer = "synthetic-receiver-bearer";
        fixture.Transport.OnCapabilities = peer => ReceiverWireValidation.Capability(
            RatelDeskReceiverFixture.Capability(peer with { ReceiverInstanceId = "99999999-9999-4999-8999-999999999999" }),
            peer, RatelDeskReceiverFixture.Now);

        var result = await fixture.Receiver.TestAsync(before, default);

        (result with { Diagnostic = null }).Should().Be(new RatelDeskConnectionTestResult(RatelDeskConnectionTestStatus.Unavailable,
            "receiver-identity-mismatch"));
        fixture.Store.Current.Readiness.Should().Be(before.Readiness);
        (await fixture.Readiness.CurrentAsync(fixture.Store.Current, default)).Should().Be((false, "receiver-identity-mismatch"));
        fixture.Store.Current.Revision.Should().Be(before.Revision);
        fixture.Store.Current.CredentialRevision.Should().Be(before.CredentialRevision);
        fixture.Store.Current.Authentication.Should().Be(before.Authentication);
        fixture.Store.Current.Configuration.Should().Be(before.Configuration);
        fixture.Transport.Calls.Should().Be(1);
    }

    [Theory]
    [InlineData("invalid-json")]
    [InlineData("incomplete-response")]
    public async Task A_failed_receiver_response_retains_last_success_and_blocks_current_readiness(string failure)
    {
        var fixture = new Fixture();
        var before = fixture.Store.Current;
        fixture.Bindings.OnCapture = (_, _) => Task.FromResult(before.Readiness!.Peer);
        fixture.Bindings.Bearer = "synthetic-receiver-bearer";
        fixture.Transport.OnCapabilities = peer => failure == "invalid-json"
            ? ReceiverWireValidation.Capability("invalid receiver JSON"u8.ToArray(), peer, RatelDeskReceiverFixture.Now)
            : throw new IOException("synthetic private response detail");

        var result = await fixture.Receiver.TestAsync(before, default);

        (result with { Diagnostic = null }).Should().Be(new RatelDeskConnectionTestResult(RatelDeskConnectionTestStatus.Unavailable,
            failure == "invalid-json" ? "receiver-json-unverified" : "receiver-response-interrupted"));
        result.Diagnostic!.Stage.Should().Be("receiver-capabilities");
        PairingReadinessDiagnostics.IsValid(result.Diagnostic).Should().BeTrue();
        fixture.Store.Current.Readiness.Should().Be(before.Readiness);
        fixture.Store.Current.LastReadinessSuccessAtUtc.Should().Be(before.Readiness!.TargetValidatedAtUtc);
        (await fixture.Readiness.CurrentAsync(fixture.Store.Current, default)).Should().Be((false, result.Code));
        fixture.Store.Current.Revision.Should().Be(before.Revision);
        fixture.Store.Current.CredentialRevision.Should().Be(before.CredentialRevision);
        fixture.Store.Current.Authentication.Should().Be(before.Authentication);
        fixture.Store.Current.Configuration.Should().Be(before.Configuration);
        fixture.Transport.Calls.Should().Be(1);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_canceled_manual_verification_cannot_present_previous_success_as_current(bool callerCancellation)
    {
        var fixture = new Fixture();
        var before = fixture.Store.Current;
        (await fixture.Readiness.CurrentAsync(before, default)).Available.Should().BeTrue();
        using var caller = new CancellationTokenSource();
        fixture.Bindings.OnCapture = (working, _) =>
        {
            fixture.Store.Current.Readiness.Should().Be(before.Readiness);
            working.LastReadinessCode.Should().Be(RatelDeskConnectorStore.ReadinessVerificationInProgress);
            working.RowVersion.Should().Be(before.RowVersion + 1);
            if (callerCancellation) caller.Cancel();
            throw new OperationCanceledException(new CancellationToken(canceled: true));
        };
        if (callerCancellation)
        {
            Func<Task> operation = () => fixture.Receiver.TestAsync(before, caller.Token);
            await operation.Should().ThrowAsync<OperationCanceledException>();
        }
        else
        {
            var result = await fixture.Receiver.TestAsync(before, caller.Token);
            result.Status.Should().Be(RatelDeskConnectionTestStatus.Unavailable);
            result.Code.Should().Be("receiver-readiness-timeout");
            result.AutomaticDeliveryAvailable.Should().BeFalse();
        }
        var after = fixture.Store.Current;
        after.Readiness.Should().Be(before.Readiness);
        after.Revision.Should().Be(before.Revision);
        after.CredentialRevision.Should().Be(before.CredentialRevision);
        after.ProtectedCredential.Should().Be(before.ProtectedCredential);
        after.Authentication.Should().Be(before.Authentication);
        after.Configuration.Should().Be(before.Configuration);
        (await fixture.Readiness.CurrentAsync(after, default)).Should().Be((false, callerCancellation
            ? RatelDeskConnectorStore.ReadinessVerificationInProgress : "receiver-readiness-timeout"));
        fixture.Transport.Calls.Should().Be(0);
    }

    [Fact]
    public async Task A_compatible_readiness_write_can_race_a_read_only_probe()
    {
        var fixture = new Fixture();
        var before = fixture.Store.Current;
        fixture.Bindings.Bearer = "synthetic";
        fixture.Transport.OnCapabilities = _ => before.Readiness!.Capability;
        fixture.Transport.OnTargets = () => fixture.Store.Current = before with
        {
            RowVersion = before.RowVersion + 1,
            LastReadinessCode = "receiver-ready"
        };
        var result = await fixture.Receiver.ProbeAsync(before, default);
        result.Status.Should().Be(RatelDeskConnectionTestStatus.MappingValidated);
        result.Code.Should().Be("receiver-mapping-verified");
        result.PersistedReadinessCode.Should().Be("receiver-ready");
        result.AutomaticDeliveryAvailable.Should().BeTrue();
        fixture.Store.Current.Readiness.Should().BeSameAs(before.Readiness);
        fixture.Store.Current.RowVersion.Should().Be(before.RowVersion + 1);
        fixture.Transport.Calls.Should().Be(2);
    }

    [Fact]
    public async Task Managed_connector_verification_persists_only_after_confirmation_and_can_be_read_back()
    {
        var fixture = new Fixture();
        var before = fixture.Store.Current;
        var observation = before.Readiness!;
        before = before with { Readiness = observation with { TargetValidatedAtUtc = observation.TargetValidatedAtUtc.AddMinutes(-2) } };
        fixture.Store.Current = before;
        fixture.Bindings.Bearer = "synthetic";
        fixture.Transport.OnCapabilities = _ => observation.Capability;
        fixture.Transport.OnTargets = () => { };
        var authority = new Authority();
        void Configure(IServiceCollection services) => services
            .AddSingleton<IRatelDeskConnectorStore>(fixture.Store)
            .AddSingleton<IRatelDeskConnectorReadiness>(fixture.Readiness)
            .AddSingleton<IRatelDeskConnectorAuthorization>(authority)
            .AddSingleton<IRatelDeskConnectorService>(new RatelDeskConnectorService(fixture.Store, authority, fixture.Receiver));
        var tenantId = before.TenantId;
        var connectorId = before.Id;
        await using var verify = await ManagedOperationAdmissionTests.Scenario.CreateAsync("netratel_flows", "verify_incident_connector", tenantId, Configure);
        await using var readiness = await ManagedOperationAdmissionTests.Scenario.CreateAsync("netratel_flows", "connector_readiness", tenantId, Configure);
        var read = JsonSerializer.SerializeToElement(new { tenantId, connectorId });
        var previous = Assert.IsType<RatelDeskReadinessStatusDto>(((IValueHttpResult)await readiness.InvokeAsync(read, false)).Value);
        JsonElement Request(long expectedRevision) => JsonSerializer.SerializeToElement(new
        {
            tenantId, connectorId, data = new RatelDeskReadinessVerificationRequest(expectedRevision)
        }, ManagedOperationCatalog.JsonOptions);

        var preview = await verify.InvokeAsync(Request(before.Revision), false);
        Assert.True(JsonSerializer.SerializeToElement(((IValueHttpResult)preview).Value).GetProperty("requiresConfirm").GetBoolean());
        Assert.Equal(409, ((IStatusCodeHttpResult)await verify.InvokeAsync(Request(before.Revision + 1), true)).StatusCode);
        Assert.Same(before, fixture.Store.Current);
        Assert.Equal(0, fixture.Transport.Calls);
        var verified = Assert.IsType<RatelDeskConnectionTestResult>(((IValueHttpResult)await verify.InvokeAsync(Request(before.Revision), true)).Value);
        Assert.Equal(RatelDeskConnectionTestStatus.MappingValidated, verified.Status);
        Assert.Equal("receiver-ready", verified.PersistedReadinessCode);
        var current = Assert.IsType<RatelDeskReadinessStatusDto>(((IValueHttpResult)await readiness.InvokeAsync(read, false)).Value);
        Assert.True(current.AutomaticDeliveryAvailable);
        Assert.Equal("receiver-ready", current.Code);
        Assert.Equal(before.Revision, current.Revision);
        Assert.Equal(observation.TargetValidatedAtUtc, current.LastSuccessfulAtUtc);
        Assert.True(current.LastSuccessfulAtUtc > previous.LastSuccessfulAtUtc);
    }

    [Theory]
    [InlineData(true, "receiver-current-grant-rejected")]
    [InlineData(false, "connector-changed-during-readiness")]
    public async Task A_probe_rejects_credential_or_connector_changes(bool credential, string code)
    {
        var fixture = new Fixture();
        var before = fixture.Store.Current;
        fixture.Bindings.Bearer = "synthetic";
        fixture.Transport.OnCapabilities = _ => before.Readiness!.Capability;
        fixture.Transport.OnTargets = () => fixture.Store.Current = credential
            ? before with { RowVersion = before.RowVersion + 1, CredentialRevision = before.CredentialRevision + 1 }
            : before with { RowVersion = before.RowVersion + 1, Revision = before.Revision + 1 };
        var result = await fixture.Receiver.ProbeAsync(before, default);
        result.Code.Should().Be(code);
        result.AutomaticDeliveryAvailable.Should().BeFalse();
        fixture.Store.Current.RowVersion.Should().Be(before.RowVersion + 1);
    }

    [Fact]
    public async Task A_just_completed_verification_can_satisfy_the_manual_request_for_the_same_route()
    {
        var fixture = new Fixture();
        var ready = fixture.Store.Current;
        var observation = ready.Readiness!;
        var before = ready with { Readiness = observation with { TargetValidatedAtUtc = observation.TargetValidatedAtUtc.AddSeconds(-1) } };
        fixture.Store.Current = before;
        fixture.Bindings.OnCapture = (_, _) => Task.FromResult(observation.Peer);
        fixture.Store.BeforeManualClaim = () => fixture.Store.Current = ready with { RowVersion = ready.RowVersion + 1 };

        var result = await fixture.Receiver.TestAsync(before, default);

        result.AutomaticDeliveryAvailable.Should().BeTrue();
        result.Code.Should().Be("receiver-ready");
        fixture.Transport.Calls.Should().Be(0);
        fixture.Store.Current.Readiness.Should().Be(ready.Readiness);
    }

    [Theory]
    [InlineData("peer")]
    [InlineData("capability")]
    [InlineData("endpoints")]
    [InlineData("categories")]
    public async Task Malformed_cached_observation_shape_is_unavailable_before_binding_or_profile_reads(string field)
    {
        var fixture = new Fixture();
        var observation = fixture.Store.Current.Readiness!;
        observation = field switch
        {
            "peer" => observation with { Peer = null! },
            "capability" => observation with { Capability = null! },
            "endpoints" => observation with { Capability = observation.Capability with { Endpoints = null! } },
            "categories" => observation with { Peer = observation.Peer with { CategoryIds = null! } },
            _ => throw new ArgumentException("unexpected-test-field")
        };
        var result = await fixture.Readiness.CurrentAsync(fixture.Store.Current with { Readiness = observation }, default);
        result.Should().Be((false, "receiver-readiness-required"));
        fixture.Store.AuthenticationReads.Should().Be(0);
        fixture.Continuity.Calls.Should().Be(0);
        fixture.Transport.Calls.Should().Be(0);
    }

    [Fact]
    public async Task Older_validation_does_not_require_another_Test_while_current_pairing_authority_remains_valid()
    {
        var fixture = new Fixture();
        var observed = fixture.Store.Current.Readiness!;
        var expired = observed.TargetValidatedAtUtc - TimeSpan.FromDays(1);
        var historical = observed with
        {
            TargetValidatedAtUtc = expired,
            Capability = observed.Capability with { ObservedAtUtc = expired }
        };
        var result = await fixture.Readiness.CurrentAsync(fixture.Store.Current with { Readiness = historical }, default);
        result.Should().Be((true, "receiver-ready"));
        historical.TargetValidatedAtUtc.Should().Be(expired);
        fixture.Store.AuthenticationReads.Should().Be(1);
        fixture.Continuity.Calls.Should().Be(1);
        fixture.Bindings.CaptureCalls.Should().Be(1);
        fixture.Transport.Calls.Should().Be(0);
    }

    // Exercise the saved connector, capability, bearer, wire validation and preview code paths.
    // The disposable peer accepts only catalogue reads and synthetic previews.
    internal static void AddAlertReports(IServiceCollection services, int tenantId)
    {
        var fixture = new Fixture();
        var store = fixture.Store;
        var peer = store.Current.Readiness!.Peer with { LocalTenantId = tenantId, ConnectorId = FlowTestData.ConnectorId };
        store.Current = store.Current with { TenantId = tenantId, Id = peer.ConnectorId };
        fixture.Bindings.OnCapture = (_, _) => Task.FromResult(peer);
        fixture.Bindings.Bearer = "synthetic-report-read";
        fixture.Transport.OnCapabilities = _ => RatelDeskQueueProtocolTests.Prepare().Evidence.Capability;
        var network = new RatelDeskReceiverNetworkPolicy(new Options<RatelDeskReceiverOptions>(new()));
        var http = new RatelDeskReceiverHttpPipeline(new ReportHttp(), network, TimeProvider.System, new());
        var authorization = new Authority();
        services.AddSingleton<IRatelDeskConnectorAuthorization>(authorization);
        services.AddSingleton(new RatelDeskIncidentTemplateClient(store, store, authorization, fixture.Bindings,
            fixture.Transport, new Source(), http));
    }

    private sealed class ReportHttp : HttpMessageHandler, IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(this, disposeHandler: false);
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Assert.Equal("synthetic-report-read", request.Headers.Authorization?.Parameter);
            Assert.False(request.Headers.Contains("Idempotency-Key"));
            object payload;
            if (request.Method == HttpMethod.Get)
            {
                Assert.EndsWith(ReceiverWireValidation.TemplateCataloguePath, request.RequestUri!.AbsolutePath, StringComparison.Ordinal);
                payload = new[] { false, true }.Select(sensor =>
                {
                    var pin = FlowAlertRouteTests.Report(sensor);
                    return new IncidentTemplateCatalogueItem(pin.TemplateId, sensor ? "Sensor report" : "Monitoring report", null,
                        "netratel-internal-incident", [sensor ? "sensor" : "monitoring"], pin, false, false);
                }).ToArray();
            }
            else
            {
                Assert.Equal(HttpMethod.Post, request.Method);
                Assert.EndsWith(ReceiverWireValidation.TemplatePreviewPath, request.RequestUri!.AbsolutePath, StringComparison.Ordinal);
                var body = await request.Content!.ReadAsByteArrayAsync(cancellationToken);
                var input = JsonSerializer.Deserialize<IncidentTemplatePreviewRequest>(body, AutomationTraceValidation.Json)!;
                var sensor = input.Context.SourceKind == "sensor";
                Assert.Equal(FlowAlertRouteTests.Report(sensor), input.Presentation);
                var summary = sensor ? "HTTP 503" : "CPU";
                payload = new IncidentTemplatePreview("Synthetic sample", summary, "<p>Receiver markup</p>", summary, input.Presentation);
            }
            var response = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(JsonSerializer.Serialize(payload, AutomationTraceValidation.Json), Encoding.UTF8, "application/json")
            };
            response.Headers.CacheControl = new() { NoStore = true };
            return response;
        }
    }

    private sealed class Fixture
    {
        internal Store Store { get; }
        internal Binding Bindings { get; } = new();
        internal Continuity Continuity { get; } = new();
        internal Transport Transport { get; } = new();
        internal RatelDeskConnectorReadiness Readiness { get; }
        internal RatelDeskConnectorReceiver Receiver { get; }
        internal Fixture(RatelDeskAuthenticationMode mode = RatelDeskAuthenticationMode.PairedSystem)
        {
            var peer = RatelDeskReceiverFixture.Peer(mode);
            var capability = ReceiverWireValidation.Capability(RatelDeskReceiverFixture.Capability(peer), peer, RatelDeskReceiverFixture.Now);
            Store = new(new(peer.ConnectorId, peer.LocalTenantId, 1, 7, "human-owner",
                new("receiver", peer.ApiBaseUrl, peer.OrganizationId, peer.CustomerId, peer.AssignedToId,
                    Array.Empty<Guid>(), new(), true), "synthetic-protected-credential", 2,
                new(mode, peer.LinkId), new(1, peer, capability, RatelDeskReceiverFixture.Now)));
            var network = new RatelDeskReceiverNetworkPolicy(new Options<RatelDeskReceiverOptions>(new()));
            var clock = new Clock();
            // Owning fixture compares current scoped pairing authority without a network request.
            Bindings.OnCapture = (_, _) => Task.FromResult(Store.Current.Readiness!.Peer);
            Readiness = new(new Authority(), Store, Continuity, Bindings, network, clock);
            Receiver = new(Store, Store, Store, Readiness, Bindings, Transport, new Source(), network, clock, new Correlation());
        }
    }

    private sealed class Store(RatelDeskConnectorState initial) : IRatelDeskConnectorStore,
        IRatelDeskConnectorBindingStore, IRatelDeskConnectorReadinessStore
    {
        internal RatelDeskConnectorState Current { get; set; } = initial;
        internal Action? BeforeManualClaim { get; set; }
        internal Action<RatelDeskReadinessObservation?>? BeforeComplete { get; set; }
        internal int AuthenticationReads { get; private set; }
        public Task<RatelDeskConnectorState?> GetAsync(int tenantId, Guid id, CancellationToken ct) =>
            Task.FromResult<RatelDeskConnectorState?>(Current.TenantId == tenantId && Current.Id == id ? Current : null);
        public Task<IReadOnlyList<RatelDeskConnectorState>> ListAsync(int tenantId, CancellationToken ct) => throw new NotSupportedException();
        public Task<bool> SaveAsync(RatelDeskConnectorState state, long expectedRowVersion, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            if (Current.RowVersion != expectedRowVersion || Current.TenantId != state.TenantId || Current.Id != state.Id)
                return Task.FromResult(false);
            Current = state;
            return Task.FromResult(true);
        }
        public Task<RatelDeskConnectorAuthentication> GetAuthenticationAsync(int tenantId, Guid connectorId, CancellationToken ct)
        {
            AuthenticationReads++;
            return Task.FromResult(Current.Authentication!);
        }
        public async Task<RatelDeskConnectorState?> BeginManualReadinessCheckAsync(RatelDeskConnectorState current, CancellationToken ct)
        {
            BeforeManualClaim?.Invoke();
            var claim = current with { RowVersion = current.RowVersion + 1,
                LastReadinessSuccessAtUtc = current.Readiness?.TargetValidatedAtUtc,
                LastReadinessCode = RatelDeskConnectorStore.ReadinessVerificationInProgress,
                NextReadinessCheckAtUtc = RatelDeskReceiverFixture.Now + TimeSpan.FromMinutes(1) };
            return await SaveAsync(claim, current.RowVersion, ct) ? claim : null;
        }
        public Task<bool> CompleteReadinessCheckAsync(RatelDeskConnectorState claim, RatelDeskReadinessObservation? observation,
            RatelDeskConnectionTestResult result, CancellationToken ct)
        {
            BeforeComplete?.Invoke(observation);
            return SaveAsync(claim with { RowVersion = claim.RowVersion + 1, Readiness = observation ?? claim.Readiness,
                LastReadinessSuccessAtUtc = observation?.TargetValidatedAtUtc ?? claim.LastReadinessSuccessAtUtc,
                LastReadinessCode = result.Code }, claim.RowVersion, ct);
        }
    }

    private sealed class Binding : IRatelDeskOutboundBindingResolver
    {
        internal int CaptureCalls { get; private set; }
        internal string? Bearer { get; set; }
        internal Func<string>? OnBearer { get; set; }
        internal Func<RatelDeskConnectorState, CancellationToken, Task<RatelDeskSemanticPeer>>? OnCapture { get; set; }
        public Task<RatelDeskSemanticPeer> CaptureAsync(RatelDeskConnectorState connector,
            RatelDeskConnectorAuthentication authentication, Guid source, CancellationToken ct)
        {
            CaptureCalls++;
            return OnCapture?.Invoke(connector, ct) ?? throw new InvalidOperationException("unexpected-capture");
        }
        public Task<string> GetBearerAsync(RatelDeskConnectorState current, RatelDeskSemanticPeer captured,
            string scope, CancellationToken ct) => Task.FromResult(OnBearer?.Invoke() ?? Bearer ?? throw new InvalidOperationException("unexpected-token-read"));
    }
    private sealed class Transport : IRatelDeskReceiverTransport
    {
        internal int Calls { get; private set; }
        internal Func<RatelDeskSemanticPeer, RatelDeskVerifiedCapability>? OnCapabilities { get; set; }
        internal Action? OnTargets { get; set; }
        public Task<RatelDeskVerifiedCapability> CapabilitiesAsync(RatelDeskSemanticPeer peer, string bearer, CancellationToken ct)
        { Calls++; return Task.FromResult(OnCapabilities?.Invoke(peer) ?? throw new InvalidOperationException("unexpected-capability-HTTP")); }
        public Task ValidateTargetsAsync(RatelDeskSemanticPeer peer, RatelDeskVerifiedCapability capability, string bearer, CancellationToken ct)
        { Calls++; if (OnTargets is null) throw new InvalidOperationException("unexpected-target-validation"); OnTargets(); return Task.CompletedTask; }
        public Task<RatelDeskReceiverObservation> LookupAsync(RatelDeskReceiverPreparationV2 prepared, string bearer, CancellationToken ct)
        { Calls++; throw new InvalidOperationException("unexpected-receipt-HTTP"); }
        public Task<RatelDeskReceiverObservation> CreateAsync(RatelDeskReceiverPreparationV2 prepared, string bearer, CancellationToken ct)
        { Calls++; throw new InvalidOperationException("unexpected-create-HTTP"); }
    }
    private sealed class Source : IFlowSourceIdentityResolver
    {
        public Task<Guid> EnsureAsync(CancellationToken ct) => Task.FromResult(RatelDeskReceiverFixture.Peer().SourceInstanceId);
    }
    private sealed class Continuity : IRatelDeskProducerContinuity
    {
        internal int Calls { get; private set; }
        public Task RequireCurrentAsync(Guid expectedFlowSource, CancellationToken ct) { Calls++; return Task.CompletedTask; }
    }
    private sealed class Authority : IRatelDeskConnectorAuthorization
    {
        public Task<bool> CanManageAsync(ClaimsPrincipal principal, int tenantId, CancellationToken ct) => Task.FromResult(true);
        public Task<bool> CanExecuteAsync(string principalId, string? integrationCredentialId, int tenantId, CancellationToken ct) => Task.FromResult(true);
    }
    private sealed class Clock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => RatelDeskReceiverFixture.Now;
    }
    private sealed class Correlation : ICorrelationContext
    {
        internal const string Reference = "67f452da36d541b892c21f50dd7d8f83";
        public string? Current => "corr-" + Reference;
        public string GetOrCreate() => Current!;
    }
    private sealed class Options<T>(T value) : IOptionsMonitor<T>
    {
        public T CurrentValue => value;
        public T Get(string? name) => value;
        public IDisposable? OnChange(Action<T, string?> listener) => null;
    }
}
