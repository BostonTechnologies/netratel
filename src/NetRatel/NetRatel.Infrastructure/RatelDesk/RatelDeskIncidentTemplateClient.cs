using System.Text.Json;
using AutomationTrace;
using AutomationTrace.Contracts;
using NetRatel.Application.RatelDesk;
using NetRatel.Shared.Contracts.RatelDesk;

namespace NetRatel.Infrastructure.RatelDesk;

/// <summary>Only the saved connector's bounded machine authority is used; browser clients never receive credentials.</summary>
public sealed partial class RatelDeskIncidentTemplateClient(IRatelDeskConnectorStore connectors, IRatelDeskConnectorBindingStore bindings,
    IRatelDeskConnectorAuthorization authorization, IRatelDeskOutboundBindingResolver credentials,
    IRatelDeskReceiverTransport receiver, IFlowSourceIdentityResolver identity, RatelDeskReceiverHttpPipeline http)
{
    public async Task<(RatelDeskConnectorState Connector, RatelDeskSemanticPeer Peer, RatelDeskVerifiedCapability Capability)> OpenAsync(int tenant, Guid id, CancellationToken ct)
    {
        var connector = await connectors.GetAsync(tenant, id, ct) ?? throw new KeyNotFoundException();
        if (!connector.Configuration.Enabled || !await authorization.CanExecuteAsync(connector.OwnerPrincipalId, null, tenant, ct))
            throw new UnauthorizedAccessException();
        var authentication = await bindings.GetAuthenticationAsync(tenant, id, ct);
        var peer = await credentials.CaptureAsync(connector, authentication, await identity.EnsureAsync(ct), ct);
        var bearer = await credentials.GetBearerAsync(connector, peer, "rateldesk.incident-receipts.read", ct);
        var capability = await receiver.CapabilitiesAsync(peer, bearer, ct);
        if (!ReceiverWireValidation.ValidPresentationCapability(capability.AutomationPresentation, peer))
            throw new InvalidOperationException("incident-presentation-peer-incompatible");
        return (connector, peer, capability);
    }
    public async Task<RatelDeskIncidentPresentationCatalogue> BrowseAsync(int tenant, Guid id, CancellationToken ct)
    {
        var (connector, peer, capability) = await OpenAsync(tenant, id, ct);
        var presentation = capability.AutomationPresentation!;
        string bearer;
        try { bearer = await credentials.GetBearerAsync(connector, peer, presentation.TemplateScope, ct); }
        catch (Exception error) when (error is UnauthorizedAccessException or NetRatel.Shared.SystemPairing.PairingException)
        { return new(presentation, [], "approval-required"); }
        var response = await http.ReadAsync(peer.Mode, tenant, id, peer.ApiBaseUrl, peer.SourceInstanceId, bearer,
            HttpMethod.Get, presentation.CatalogueEndpoint + ReceiverWireValidation.PrimaryTemplateCatalogueQuery, null, ct);
        RatelDeskReceiverReadException.RequireJsonSuccess(response, "template-catalogue");
        using var parsed = ReceiverWireValidation.Parse(response.Body);
        var items = parsed.Deserialize<IncidentTemplateCatalogueItem[]>(AutomationTraceValidation.Json) ?? [];
        // The receiver serves up to 250 tenant revisions, six defaults, three typed reports
        // and two additional revisions for each of its monitoring and sensor reports.
        const int maximumCatalogueSize = 250 + 6 + 3 + 2 * 2;
        if (items.Length > maximumCatalogueSize || items.Any(x => x is null ||
                x.Purpose != "netratel-internal-incident" || x.Retired || x.Revoked ||
                x.OrganizationId is not null && x.OrganizationId != peer.OrganizationId || !AutomationTraceValidation.Presentation(x.Presentation) ||
                x.Id != x.Presentation.TemplateId || !AutomationTraceValidation.Text(x.Name, 256) ||
                x.SourceKinds is not { Count: > 0 and <= 6 } || x.SourceKinds.Any(source =>
                    source is not ("job" or "request" or "script" or "alert" or "monitoring" or "generic" or "sensor"))) ||
            items.DistinctBy(item => (item.Id, item.Presentation.Revision)).Count() != items.Length)
            throw new InvalidDataException("template-catalogue-unverified");
        return new(presentation, items);
    }
    public async Task<IncidentTemplatePreview> PreviewAsync(int tenant, Guid id, IncidentTemplatePreviewRequest input, CancellationToken ct)
    {
        var (connector, peer, capability) = await OpenAsync(tenant, id, ct);
        return await CheckAsync(connector, peer, capability, input, ct);
    }
    public async Task ValidateSelectionAsync(int tenant, Guid connectorId, IncidentPresentationReference selected,
        IReadOnlyList<string> sourceKinds, CancellationToken ct)
    {
        var (connector, peer, capability) = await OpenAsync(tenant, connectorId, ct);
        if (selected.Mode == "template")
        {
            var catalogue = await BrowseAsync(tenant, connectorId, ct);
            if (catalogue.CatalogueState != "available") throw new UnauthorizedAccessException("template-approval-required");
            var item = catalogue.Templates.SingleOrDefault(x => x.Presentation == selected);
            if (item is null) throw new InvalidOperationException("incident-presentation-selection-stale");
            if (sourceKinds.Any(source => !item.SourceKinds.Contains(source)))
                throw new InvalidOperationException("incident-presentation-source-incompatible");
        }
        foreach (var source in sourceKinds.Distinct())
            _ = await CheckAsync(connector, peer, capability, new(selected, Sample(source, selected.SchemaVersion)), ct);
    }
    public async Task<IncidentTemplatePreview> CheckAsync(RatelDeskConnectorState connector, RatelDeskSemanticPeer peer,
        RatelDeskVerifiedCapability capability, IncidentTemplatePreviewRequest input, CancellationToken ct)
    {
        if (!ReceiverWireValidation.ValidPresentationCapability(capability.AutomationPresentation, peer) ||
            !AutomationTraceValidation.Context(input.Context) || !AutomationTraceValidation.Presentation(input.Presentation) ||
            input.Context.SchemaVersion != input.Presentation.SchemaVersion)
            throw new InvalidOperationException("incident-presentation-incompatible");
        if (input.Presentation.Mode == "standard")
        {
            if (input.Presentation != capability.AutomationPresentation!.Standard) throw new InvalidOperationException("standard-presentation-revision-changed");
        }
        var presentation = capability.AutomationPresentation!;
        var bearer = await credentials.GetBearerAsync(connector, peer, input.Presentation.Mode == "standard"
            ? "rateldesk.incident-receipts.read" : presentation.TemplateScope, ct);
        var body = JsonSerializer.SerializeToUtf8Bytes(input, AutomationTraceValidation.Json);
        var response = await http.ReadAsync(peer.Mode, peer.LocalTenantId, peer.ConnectorId, peer.ApiBaseUrl, peer.SourceInstanceId,
            bearer, HttpMethod.Post, presentation.PreviewEndpoint, body, ct);
        RatelDeskReceiverReadException.RequireJsonSuccess(response, "template-preview");
        using var parsed = ReceiverWireValidation.Parse(response.Body);
        var preview = parsed.Deserialize<IncidentTemplatePreview>(AutomationTraceValidation.Json);
        if (preview is null || preview.Presentation != input.Presentation || !AutomationTraceValidation.Text(preview.Subject, 200) ||
            !AutomationTraceValidation.Text(preview.Summary, 2000, multiline: true) || preview.Html is not { Length: <= 65536 } ||
            preview.PlainText is not { Length: <= 65536 } || preview.PrimaryHtml is { Length: > 16384 } ||
            preview.StaffLinks is { Count: > 6 } || preview.StaffLinks?.Any(link => !MatchesSourceLink(link, input.Context)) == true)
            throw new InvalidDataException("template-preview-unverified");
        return preview;
    }

    private static bool MatchesSourceLink(AutomationLink? link, AutomationIncidentContext context)
    {
        if (link?.Kind != "job-definition")
            return AutomationTraceValidation.SafeLink(link) &&
                (context.Links.Contains(link!) || context.Origin?.Links.Contains(link!) == true);
        var run = context.Links.FirstOrDefault(source => source.Kind == "job-run");
        var suffix = run?.Url.LastIndexOf("/runs/", StringComparison.Ordinal) ?? -1;
        return suffix > 0 && link.Url == run!.Url[..suffix] &&
            AutomationTraceValidation.SafeLink(link with { Kind = "job-run" });
    }

    public static AutomationIncidentContext Sample(string kind, string schema = AutomationTraceContract.ContextVersion, string? scenario = null)
    {
        if (kind is "monitoring" or "alert" or "sensor")
            return AlertSample(kind, schema, scenario);
        return ExecutionSample(kind);
    }

    private static AutomationIncidentContext AlertSample(string kind, string schema, string? scenario)
    {
        var observed = new DateTimeOffset(2026, 12, 8, 8, 0, 0, TimeSpan.Zero);
        var sensor = kind == "sensor";
        var name = sensor ? "Customer portal availability" : scenario switch
        {
            "cpu" => "High CPU usage",
            "service" => "Database service stopped",
            "availability" => "Monitored clients offline",
            _ => "Low disk free space"
        };
        var context = new AutomationIncidentContext(schema, kind, null, null, new("demo-rule", name), null,
            "33333333-3333-4333-8333-333333333333", "44444444-4444-4444-8444-444444444444",
            "Failed", null, null, null, [], 0, "available", []);
        if (schema == AutomationTraceContract.ContextVersion && !sensor)
            return context with { Supplement = new(name, null, null) };
        if (sensor)
            return context with { Sensor = SensorSample(scenario, name, observed) };
        var disk = new IncidentMonitoringEvidence("Demo tenant", "Fileserver", "files.example.test", name, "/data",
            "DiskFreePercent", "Warning", "Firing", 8, "8% free", "Free space below 10%", "Free space above 15%",
            observed, observed.AddMinutes(2), new(100_000_000_000, 8_000_000_000, "ext4"));
        var monitoring = scenario switch
        {
            "cpu" => disk with { Resource = "cpu", Metric = "CpuUsagePercent", MeasuredValue = 96,
                DisplayValue = "96%", BreachCondition = "CPU above 90% for 60 s", RecoveryCondition = "CPU below 85% for 30 s", Disk = null },
            "service" => disk with { Resource = "PostgreSQL", Metric = "ServiceExpectedState", MeasuredValue = null,
                DisplayValue = "Stopped", BreachCondition = "Stopped for 30 s", RecoveryCondition = "Running", Disk = null },
            "availability" => disk with { Client = "Monitored clients", Hostname = null, Resource = "Monitored fleet",
                Metric = "ClientAvailability", MeasuredValue = 3, DisplayValue = "3 clients offline", BreachCondition = "Offline for 120 s",
                RecoveryCondition = "Client connections restored", Disk = null },
            _ => disk
        };
        return context with { Monitoring = monitoring };
    }

    private static IncidentSensorEvidence SensorSample(string? scenario, string name, DateTimeOffset observed)
    {
        var http = new IncidentSensorEvidence("Demo tenant", name, "HTTP", "HTTP endpoint", "Server",
            "Down", "UnexpectedStatus", 3, 3, 60, "Availability check failed", observed, 241, HttpStatus: 503);
        return scenario switch
        {
            "TCP" => http with { Protocol = "TCP", TargetLabel = "TCP endpoint", Status = "ConnectionRefused", HttpStatus = null },
            "DNS" => http with { Protocol = "DNS", TargetLabel = "DNS endpoint", Status = "NameNotFound", HttpStatus = null, DnsAnswers = 0 },
            "ICMP" => http with { Protocol = "ICMP", TargetLabel = "ICMP endpoint", Status = "TimedOut", HttpStatus = null, ResponseMilliseconds = null },
            "TLS" => http with { Protocol = "TLS", TargetLabel = "TLS endpoint", Status = "CertificateExpired", HttpStatus = null, CertificateExpiresAtUtc = observed.AddDays(-1) },
            _ => http
        };
    }

    private static AutomationIncidentContext ExecutionSample(string kind) => new(AutomationTraceContract.ContextVersion,
        kind, null, null, new("67", kind switch
        {
            "script" => "Check directory permissions",
            "request" => "Provision shared directory",
            _ => "Multi-node directory test"
        }), "639300000000000001", "33333333-3333-4333-8333-333333333333",
        "44444444-4444-4444-8444-444444444444", "Failed", null, null, new(5, 0, 5, 0, 0, 0, 0),
        Enumerable.Range(1, 5).Select(i => new IncidentTargetEvidence("demo-node-" + i, "Demo node " + i, $"demo-{i}.example.test",
            (639300000000000001L + i).ToString(System.Globalization.CultureInfo.InvariantCulture), "Failed",
            [new("activity-" + i, 6, "List requested directory", "command", "Failed", 2, "Directory not found",
                "ls: cannot access '/demo/missing': No such file or directory", "available")], 0)).ToArray(), 0, "available", []);
}
