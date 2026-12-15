using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using NetRatel.Application.Monitoring;
using NetRatel.Application.Operations;
using NetRatel.Infrastructure;
using NetRatel.Infrastructure.Identity.Authorization;
using NetRatel.Infrastructure.Persistence;
using NetRatel.Shared.Contracts.Monitoring;
using NetRatel.Shared.Contracts.Sensors;
using NetRatel.Shared.Sensors;
using Xunit;

[Trait("category", "integration")]
[Collection(ApiIntegrationCollection.Name)]
public sealed class SensorAuthorityHttpTests(ApiFactory factory)
{
    [Fact]
    public async Task Instance_administrator_cannot_select_an_invalid_or_absent_sensor_tenant()
    {
        var ct = TestContext.Current.CancellationToken;
        using var administrator = await factory.CreateLocalAdministratorClientAsync();
        foreach (var tenant in new[] { -1, 0, int.MaxValue })
        {
            using var result = await administrator.GetAsync($"/api/v2/tenants/{tenant}/sensors/target-policies", ct);
            Assert.Equal(HttpStatusCode.Forbidden, result.StatusCode);
        }
    }

    [Fact]
    public async Task Api_backed_MCP_preserves_the_owner_across_edit_and_resume_and_explicitly_repairs_revocation()
    {
        var ct = TestContext.Current.CancellationToken;
        string[] grants = [NetRatelPermissions.SensorRead, NetRatelPermissions.SensorManage, NetRatelPermissions.SensorRun];
        await using var authority = await CurrentPermissionApiFixture.CreateAsync(factory, grants, grants, ct: ct);
        using var credential = authority.CredentialClient();
        using var administrator = await authority.Host.CreateLocalAdministratorClientAsync();
        var tenant = authority.TenantId;
        var route = $"/api/v2/tenants/{tenant}/sensors";
        const string host = "health.example.test";
        var source = new SensorSource(SensorSourceKind.Server);
        var settings = new SensorSettings("Synthetic check", source, new HttpSensorTarget($"https://{host}/status"))
            { Conditions = [] };
        using var approved = await administrator.PutAsJsonAsync($"{route}/target-policies/{Guid.NewGuid():D}",
            new SensorTargetPolicyWrite(0, new(source, SensorProtocol.Https, host, 443)), ct);
        approved.EnsureSuccessStatusCode();
        await using (var scope = authority.Host.Services.CreateAsyncScope())
        {
            var policies = scope.ServiceProvider.GetRequiredService<IMcpOperatorPolicyAdministration>();
            foreach (var name in new[] { "create", "update", "rebind_authority", "execution_authority" })
            {
                var family = McpOperatorOperationCatalog.Find("netratel_sensors", name)!.OperationFamily;
                await policies.CreateAsync(new($"Synthetic sensor {name}", McpOperatorEnvironment.Production,
                    McpOperatorPolicyEffect.Allow, 0, new(McpOperatorPrincipalSelectorKind.OAuthClientId, authority.CredentialId),
                    new(McpOperatorTargetSelectorKind.Tenant, tenant), null, family, $"netratel_sensors/{name}",
                    new McpOperatorConstraints(), DateTimeOffset.UtcNow.AddHours(1), null), "fixture-reviewer", ct);
            }
        }
        Task<HttpResponseMessage> Managed(string operation, object request, bool confirm = true) =>
            credential.PostAsJsonAsync($"/api/v2/mcp/operator/application/netratel_sensors/{operation}",
                new { request, confirm }, ct);
        async Task<SensorDefinition> Definition(HttpResponseMessage response)
        {
            Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync(ct));
            return Assert.IsType<SensorDefinition>(await response.Content.ReadFromJsonAsync<SensorDefinition>(ct));
        }
        using var web = await administrator.PostAsJsonAsync(route, settings with { Name = "Web check" }, ct);
        var browser = await Definition(web);
        using var remoteEdit = await Managed("update", new { tenantId = tenant, sensorId = browser.SensorId,
            data = new SensorWrite(browser.Revision, browser.Settings with { Name = "Reviewed by MCP" }) });
        var retained = await Definition(remoteEdit);
        var browserItem = $"{route}/{retained.SensorId:D}";
        var webStatus = await administrator.GetFromJsonAsync<SensorAuthorityStatus>(browserItem + "/execution-authority", ct);
        Assert.True(webStatus is { Delegated: false, Ready: true, CredentialBound: false, CurrentAccount: true });
        using var pausedBrowser = await administrator.PostAsJsonAsync(browserItem + "/pause", new SensorRevision(retained.Revision), ct);
        pausedBrowser.EnsureSuccessStatusCode();
        using var created = await Managed("create", new { tenantId = tenant, data = settings });
        var sensor = await Definition(created);
        var sensorId = sensor.SensorId;
        var item = $"{route}/{sensorId:D}";
        var check = item + "/execution-authority";
        async Task<SensorAuthorityStatus> Inspect() =>
            Assert.IsType<SensorAuthorityStatus>(await administrator.GetFromJsonAsync<SensorAuthorityStatus>(check, ct));
        using var inspection = await Managed("execution_authority", new { tenantId = tenant, sensorId }, false);
        inspection.EnsureSuccessStatusCode();
        Assert.DoesNotContain(authority.CredentialId, await inspection.Content.ReadAsStringAsync(ct));
        Assert.True((await Inspect()) is { Delegated: true, Ready: true, CredentialBound: true, CurrentAccount: false });
        using var redirect = await administrator.PutAsJsonAsync(item, new SensorWrite(sensor.Revision, settings with
            { Target = new HttpSensorTarget($"https://{host}/alternate") }), ct);
        Assert.Equal(HttpStatusCode.Forbidden, redirect.StatusCode);
        using var edited = await administrator.PutAsJsonAsync(item, new SensorWrite(sensor.Revision,
            settings with { Name = "Renamed", PollIntervalSeconds = 120 }), ct);
        var updated = await Definition(edited);
        Assert.True((await Inspect()) is { Delegated: true, Ready: true, CredentialBound: true, CurrentAccount: false });
        using var paused = await administrator.PostAsJsonAsync(item + "/pause", new SensorRevision(updated.Revision), ct);
        var draft = await Definition(paused);
        using var resumed = await administrator.PostAsJsonAsync(item + "/resume", new SensorRevision(draft.Revision), ct);
        var running = await Definition(resumed);
        Assert.True((await Inspect()) is { Delegated: true, Ready: true, CredentialBound: true, CurrentAccount: false });

        await authority.ChangeCurrentAuthorityAsync("grant", NetRatelPermissions.SensorRun, ct);
        Assert.Equal("sensor_tenant_permission_required", (await Inspect()).Reason);
        using var denied = await administrator.PutAsJsonAsync(item, new SensorWrite(running.Revision, running.Settings), ct);
        Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
        using var forbidden = await Managed("rebind_authority", new { tenantId = tenant, sensorId,
            data = new SensorRebindRequest(running.Revision) });
        Assert.Equal(HttpStatusCode.Forbidden, forbidden.StatusCode);
        await authority.ChangeCurrentAuthorityAsync("revoked", "", ct);
        Assert.Equal("sensor_delegated_credential_unavailable", (await Inspect()).Reason);
        using var repaired = await administrator.PostAsJsonAsync(check + "/rebind", new SensorRebindRequest(running.Revision), ct);
        var current = await Definition(repaired);
        Assert.True((await Inspect()) is { Delegated: false, Ready: true, CredentialBound: false, CurrentAccount: true });
        using var stale = await administrator.PostAsJsonAsync(check + "/rebind", new SensorRebindRequest(running.Revision), ct);
        Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);
        Assert.Equal(current.Revision, (await Inspect()).Revision);
        using var stop = await administrator.PostAsJsonAsync(item + "/pause", new SensorRevision(current.Revision), ct);
        stop.EnsureSuccessStatusCode();
    }

    [Fact]
    public async Task Alert_references_follow_the_pinned_occurrence_and_both_read_permissions()
    {
        string[] grants = [NetRatelPermissions.SensorRead, NetRatelPermissions.MonitoringRead, NetRatelPermissions.FlowRead];
        await using var authority = await CurrentPermissionApiFixture.CreateAsync(factory, grants, grants);
        using var credential = authority.CredentialClient();
        var now = DateTimeOffset.UtcNow;
        var renamed = new SensorCondition(Guid.NewGuid(), "Current name");
        var removed = new SensorCondition(Guid.NewGuid(), "Current name");
        var legacy = new SensorCondition(Guid.NewGuid(), "Legacy URL");
        var invalid = new SensorCondition(Guid.NewGuid(), "Invalid receipt");
        var failed = new SensorCondition(Guid.NewGuid(), "Failed delivery");
        var uncertain = new SensorCondition(Guid.NewGuid(), "Uncertain delivery");
        SensorDefinition sensor;
        await using (var scope = authority.Host.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<OrchestratorDbContext>();
            sensor = await new SensorStore(db, TimeProvider.System).CreateAsync(authority.TenantId,
                new("Fixture health", new(SensorSourceKind.Server), new HttpSensorTarget("https://health.example.test/status"), Enabled: false)
                { Conditions = [renamed, legacy, invalid, failed, uncertain] }, new("fixture-operator", null), default);

            MonitoringSeriesRecord Active(SensorCondition condition, MonitoringFlowOutcomeKind outcome, MonitoringIncidentReceiptDto? receipt)
            {
                var rule = SensorMonitoringRule.Create(sensor, condition, "fixture-operator", null);
                var key = SensorMonitoringRule.Key(sensor.TenantId, rule.Sensor!.Origin);
                var evidence = new MonitoringEvidenceDto(new(1, 1), Guid.NewGuid(), now, now, MonitoringEvidenceQuality.Fresh,
                    MonitoringClassification.Breach, null, 0, null);
                var occurrence = new MonitoringOccurrenceDto(Guid.NewGuid(), Guid.NewGuid(), now, now, rule, evidence,
                    MonitoringFlowDispatchDisposition.Completed, FlowOutcome: new(Guid.NewGuid(), outcome, now, Receipt: receipt));
                var state = new MonitoringSeriesState(key, 1, 1, MonitoringPhase.Firing, MonitoringEvidenceQuality.Fresh,
                    Occurrence: occurrence, ApplicableBypassIds: []);
                return new()
                {
                    TenantId = sensor.TenantId, RuleId = sensor.SensorId, AgentId = key.AgentId, ResourceKey = key.ResourceKey, StateRevision = 1,
                    Phase = state.Phase, EvidenceQuality = state.EvidenceQuality, ActiveOccurrenceId = occurrence.OccurrenceId,
                    LatestOccurrenceId = occurrence.OccurrenceId, StateJson = JsonSerializer.Serialize(state), UpdatedAtUtc = now
                };
            }

            db.MonitoringSeries.AddRange(
                Active(renamed with { Name = "Pinned original" }, MonitoringFlowOutcomeKind.Succeeded, new("fixture-a", "INC-AAA-BBB-CCC", "https://support.example.test/incidents/a")),
                Active(removed, MonitoringFlowOutcomeKind.Succeeded, new("fixture-b", "INC-DDD-EEE-FFF")),
                Active(legacy, MonitoringFlowOutcomeKind.Succeeded, new("fixture-c", IncidentUrl: "https://support.example.test/incidents/c")),
                Active(invalid, MonitoringFlowOutcomeKind.Succeeded, new("fixture-d", "INC-JJJ-KKK-LLL", "http://support.example.test/incidents/d")),
                Active(failed, MonitoringFlowOutcomeKind.Failed, null),
                Active(uncertain, MonitoringFlowOutcomeKind.DeliveryUnknown, null));
            await db.SaveChangesAsync();
        }

        var route = $"/api/v2/tenants/{sensor.TenantId}/sensors/{sensor.SensorId:D}/alerts";
        var alerts = (await credential.GetFromJsonAsync<SensorAlertLink[]>(route))!.ToDictionary(alert => alert.ConditionId!.Value);
        Assert.Equal("Pinned original", alerts[renamed.ConditionId].Condition);
        Assert.Equal("INC-AAA-BBB-CCC", alerts[renamed.ConditionId].TrackingNumber);
        Assert.Equal("https://support.example.test/incidents/a", alerts[renamed.ConditionId].IncidentUrl);
        Assert.Equal("INC-DDD-EEE-FFF", alerts[removed.ConditionId].TrackingNumber);
        Assert.Null(alerts[removed.ConditionId].IncidentUrl);
        Assert.NotEqual(alerts[renamed.ConditionId].OccurrenceId, alerts[removed.ConditionId].OccurrenceId);
        Assert.Null(alerts[legacy.ConditionId].TrackingNumber);
        Assert.Equal("https://support.example.test/incidents/c", alerts[legacy.ConditionId].IncidentUrl);
        Assert.Null(alerts[invalid.ConditionId].TrackingNumber);
        Assert.Null(alerts[invalid.ConditionId].IncidentUrl);
        Assert.Null(alerts[failed.ConditionId].TrackingNumber);
        Assert.Null(alerts[failed.ConditionId].IncidentUrl);
        Assert.Null(alerts[uncertain.ConditionId].TrackingNumber);
        Assert.Null(alerts[uncertain.ConditionId].IncidentUrl);
        using var foreign = await credential.GetAsync($"/api/v2/tenants/{authority.ForeignTenantId}/sensors/{sensor.SensorId:D}/alerts");
        Assert.Equal(HttpStatusCode.Forbidden, foreign.StatusCode);

        await authority.ChangeCurrentAuthorityAsync("grant", NetRatelPermissions.FlowRead);
        var redacted = (await credential.GetFromJsonAsync<SensorAlertLink[]>(route))!;
        Assert.Equal(alerts.Count, redacted.Length);
        Assert.All(redacted, alert =>
        {
            Assert.Null(alert.TrackingNumber);
            Assert.Null(alert.IncidentUrl);
            Assert.Null(alert.FlowRunId);
        });
        await authority.ChangeCurrentAuthorityAsync("grant", NetRatelPermissions.MonitoringRead);
        Assert.Empty((await credential.GetFromJsonAsync<SensorAlertLink[]>(route))!);
        await authority.ChangeCurrentAuthorityAsync("grant", NetRatelPermissions.SensorRead);
        using var denied = await credential.GetAsync(route);
        Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
    }

    [Theory]
    [InlineData(SensorKind.Http, SensorProtocol.Http, 80)]
    [InlineData(SensorKind.Http, SensorProtocol.Https, 443)]
    [InlineData(SensorKind.Tcp, SensorProtocol.Tcp, 8443)]
    [InlineData(SensorKind.Dns, SensorProtocol.Dns, 53)]
    [InlineData(SensorKind.Icmp, SensorProtocol.Icmp, 0)]
    [InlineData(SensorKind.Tls, SensorProtocol.Tls, 443)]
    public async Task Fresh_target_review_suggests_exact_approval(SensorKind kind, SensorProtocol protocol, int port)
    {
        string[] grants = [NetRatelPermissions.SensorRead];
        await using var authority = await CurrentPermissionApiFixture.CreateAsync(factory, grants, grants);
        using var administrator = await authority.Host.CreateLocalAdministratorClientAsync();
        const string host = "first-use.example.test";
        SensorTarget target = kind switch
        {
            SensorKind.Http => new HttpSensorTarget($"{protocol.ToString().ToLowerInvariant()}://{host}/health"),
            SensorKind.Tcp => new TcpSensorTarget(host, port),
            SensorKind.Dns => new DnsSensorTarget(host, SensorDnsRecordType.A) { Resolver = "8.8.8.8" },
            SensorKind.Icmp => new IcmpSensorTarget(host),
            SensorKind.Tls => new TlsSensorTarget(host, port),
            _ => throw new ArgumentOutOfRangeException(nameof(kind))
        };
        var route = $"/api/v2/tenants/{authority.TenantId}/sensors";
        var settings = new SensorSettings("Fresh target", new(SensorSourceKind.Server), target) { Conditions = [] };
        Assert.Empty((await administrator.GetFromJsonAsync<SensorTargetPolicyDefinition[]>(route + "/target-policies"))!);
        using var response = await administrator.PostAsJsonAsync(route + "/target-approval", settings);
        response.EnsureSuccessStatusCode();
        var review = Assert.IsType<SensorTargetReview>(await response.Content.ReadFromJsonAsync<SensorTargetReview>());
        Assert.False(review.Approved);
        var capability = kind == SensorKind.Icmp ? SensorProbeRunner.IcmpCapability() : SensorFailure.None;
        if (capability == SensorFailure.None)
        {
            var approval = Assert.IsType<SensorTargetApproval>(review.SuggestedApproval);
            Assert.Equal(settings.Source, approval.Source);
            Assert.Equal(protocol, approval.Protocol);
            Assert.Equal(host, approval.Host);
            Assert.Equal(port, approval.Port);
            Assert.Equal((target as DnsSensorTarget)?.Resolver, approval.DnsResolver);
        }
        else
        {
            Assert.Null(review.SuggestedApproval);
            Assert.Equal(capability == SensorFailure.ExecutorPermissionDenied ? "sensor_server_icmp_permission_required" :
                "sensor_server_icmp_unsupported", review.Reason);
        }
        Assert.Empty((await administrator.GetFromJsonAsync<SensorTargetPolicyDefinition[]>(route + "/target-policies"))!);
    }

    [Fact]
    public async Task Tenant_authority_and_target_approval_gate_sensor_configuration()
    {
        string[] grants = [NetRatelPermissions.SensorRead, NetRatelPermissions.SensorManage,
            NetRatelPermissions.SensorTargetPolicyManage];
        await using var authority = await CurrentPermissionApiFixture.CreateAsync(factory, grants, grants,
            includeForeignCredentialGrants: true);
        using var credential = authority.CredentialClient();
        var route = $"/api/v2/tenants/{authority.TenantId}/sensors";
        var foreign = $"/api/v2/tenants/{authority.ForeignTenantId}/sensors";
        var source = new SensorSource(SensorSourceKind.Server);
        var settings = new SensorSettings("Synthetic endpoint", source,
            new HttpSensorTarget("https://health.example.test/status"), Enabled: false) { Conditions = [] };
        var reviewRoute = route + "/target-approval";
        using var reviewResponse = await credential.PostAsJsonAsync(reviewRoute, settings);
        reviewResponse.EnsureSuccessStatusCode();
        var review = Assert.IsType<SensorTargetReview>(await reviewResponse.Content.ReadFromJsonAsync<SensorTargetReview>());
        Assert.False(review.Approved);
        var suggestion = Assert.IsType<SensorTargetApproval>(review.SuggestedApproval);
        Assert.Equal(source, suggestion.Source);
        Assert.Equal("health.example.test", suggestion.Host);
        Assert.Equal(443, suggestion.Port);
        Assert.Equal(SensorProtocol.Https, suggestion.Protocol);
        Assert.Empty(suggestion.PrivateNetworks);
        Assert.Empty(suggestion.HttpSecrets);
        Assert.Null(suggestion.RepeatSafePostPath);
        Assert.Empty((await credential.GetFromJsonAsync<SensorTargetPolicyDefinition[]>(route + "/target-policies"))!);
        var policy = new SensorTargetPolicyWrite(0, suggestion);
        var policyId = Guid.NewGuid();
        var policyRoute = $"{route}/target-policies/{policyId:D}";

        using var unauthorisedTarget = await credential.PostAsJsonAsync(route, settings);
        Assert.Equal(HttpStatusCode.Forbidden, unauthorisedTarget.StatusCode);
        var problem = await unauthorisedTarget.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("sensor_target_policy_required", problem.GetProperty("code").GetString());
        using var foreignReview = await credential.PostAsJsonAsync(foreign + "/target-approval", settings);
        Assert.Equal(HttpStatusCode.Forbidden, foreignReview.StatusCode);
        using var approved = await credential.PutAsJsonAsync(policyRoute, policy);
        Assert.Equal(HttpStatusCode.OK, approved.StatusCode);
        using var approvedReview = await credential.PostAsJsonAsync(reviewRoute, settings);
        approvedReview.EnsureSuccessStatusCode();
        Assert.Equal(new SensorTargetReview(true), await approvedReview.Content.ReadFromJsonAsync<SensorTargetReview>());
        using var enabled = await credential.PostAsJsonAsync(route, settings with { Enabled = true });
        Assert.Equal(HttpStatusCode.Forbidden, enabled.StatusCode);

        using var created = await credential.PostAsJsonAsync(route, settings);
        Assert.Equal(HttpStatusCode.OK, created.StatusCode);
        var definition = Assert.IsType<SensorDefinition>(await created.Content.ReadFromJsonAsync<SensorDefinition>());
        Assert.Empty(definition.Settings.Conditions);
        var item = $"{route}/{definition.SensorId:D}";
        Assert.Equal("https://health.example.test:443", definition.TargetLabel);
        using var foreignRead = await credential.GetAsync($"{foreign}/{definition.SensorId:D}");
        Assert.Equal(HttpStatusCode.Forbidden, foreignRead.StatusCode);
        using var foreignApproval = await credential.PutAsJsonAsync($"{foreign}/target-policies/{policyId:D}", policy);
        Assert.Equal(HttpStatusCode.Forbidden, foreignApproval.StatusCode);

        var page = Assert.IsType<SensorListPage>(await credential.GetFromJsonAsync<SensorListPage>(route + "?pageSize=20"));
        Assert.Equal(definition.SensorId, Assert.Single(page.Items).SensorId);
        var tenants = Assert.IsType<SensorTenant[]>(await credential.GetFromJsonAsync<SensorTenant[]>("/api/v2/sensors/tenants"));
        Assert.Equal(authority.TenantId, Assert.Single(tenants).TenantId);
        using var stale = await credential.PutAsJsonAsync(item, new SensorWrite(definition.Revision + 1, settings));
        Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);

        foreach (var host in new[] { "169.254.169.254", "127.0.0.1" })
        {
            var prohibited = policy with { Approval = policy.Approval with { Host = host } };
            using var blocked = await credential.PutAsJsonAsync($"{route}/target-policies/{Guid.NewGuid():D}", prohibited);
            Assert.Equal(HttpStatusCode.Forbidden, blocked.StatusCode);
        }
        using var test = await credential.PostAsJsonAsync(route + "/test", settings);
        Assert.Equal(HttpStatusCode.Forbidden, test.StatusCode);
        await authority.ChangeCurrentAuthorityAsync("grant", NetRatelPermissions.SensorTargetPolicyManage);
        var differentPort = settings with { Target = new HttpSensorTarget("https://health.example.test:444/status") };
        using var restrictedReview = await credential.PostAsJsonAsync(reviewRoute, differentPort);
        restrictedReview.EnsureSuccessStatusCode();
        Assert.Equal(new SensorTargetReview(false) { Reason = "sensor_target_approval_permission_required" },
            await restrictedReview.Content.ReadFromJsonAsync<SensorTargetReview>());
        await authority.ChangeCurrentAuthorityAsync("grant", NetRatelPermissions.SensorRead);
        using var revoked = await credential.GetAsync(item);
        Assert.Equal(HttpStatusCode.Forbidden, revoked.StatusCode);
    }

    [Fact]
    public async Task Dns_resolver_changes_require_an_explicit_current_policy_revision()
    {
        string[] grants = [NetRatelPermissions.SensorRead, NetRatelPermissions.SensorManage, NetRatelPermissions.SensorTargetPolicyManage];
        await using var authority = await CurrentPermissionApiFixture.CreateAsync(factory, grants, grants);
        using var credential = authority.CredentialClient();
        var route = $"/api/v2/tenants/{authority.TenantId}/sensors";
        var target = new DnsSensorTarget("first-use.example.net", SensorDnsRecordType.A);
        var settings = new SensorSettings("DNS fixture", new(SensorSourceKind.Server), target, Enabled: false) { Conditions = [] };

        async Task<SensorTargetReview> Review(SensorSettings draft)
        {
            using var response = await credential.PostAsJsonAsync(route + "/target-approval", draft);
            response.EnsureSuccessStatusCode();
            return Assert.IsType<SensorTargetReview>(await response.Content.ReadFromJsonAsync<SensorTargetReview>());
        }

        var initial = await Review(settings);
        Assert.Equal("sensor_dns_resolver_required", initial.Reason);
        Assert.False(initial.Approved);
        Assert.Null(initial.SuggestedApproval);
        Assert.Null(initial.DnsResolver);
        var choices = Assert.IsAssignableFrom<IReadOnlyList<SensorDnsResolverOption>>(initial.DnsResolverOptions);
        Assert.Equal(["1.1.1.1", "8.8.8.8", "9.9.9.9"], choices.Select(option => option.Address));
        Assert.Empty((await credential.GetFromJsonAsync<SensorTargetPolicyDefinition[]>(route + "/target-policies"))!);
        using var unapproved = await credential.PostAsJsonAsync(route, settings);
        Assert.Equal(HttpStatusCode.Forbidden, unapproved.StatusCode);

        var original = settings with { Target = target with { Resolver = choices.Single(option => option.Name == "Google").Address } };
        var first = Assert.IsType<SensorTargetApproval>((await Review(original)).SuggestedApproval);
        const string operation = "netratel_sensors/review_target";
        const string managedRoute = "/api/v2/mcp/operator/application/" + operation;
        var request = new { request = new { tenantId = authority.TenantId, data = new SensorTargetReviewRequest(original) } };
        using var unreviewed = await credential.PostAsJsonAsync(managedRoute, request);
        Assert.Equal(HttpStatusCode.Forbidden, unreviewed.StatusCode);
        await using (var scope = authority.Host.Services.CreateAsyncScope())
        {
            var operations = scope.ServiceProvider.GetRequiredService<IMcpOperatorPolicyAdministration>();
            var family = McpOperatorOperationCatalog.Find("netratel_sensors", "review_target")!.OperationFamily;
            await operations.CreateAsync(new("Synthetic sensor tooling policy", McpOperatorEnvironment.Production,
                McpOperatorPolicyEffect.Allow, 0, new(McpOperatorPrincipalSelectorKind.OAuthClientId, authority.CredentialId),
                new(McpOperatorTargetSelectorKind.Tenant, authority.TenantId), null, family, operation,
                new McpOperatorConstraints(), DateTimeOffset.UtcNow.AddHours(1), null), "fixture-reviewer", default);
        }
        using var managed = await credential.PostAsJsonAsync(managedRoute, request);
        Assert.True(managed.IsSuccessStatusCode, await managed.Content.ReadAsStringAsync());
        var managedReview = Assert.IsType<SensorTargetReview>(await managed.Content.ReadFromJsonAsync<SensorTargetReview>());
        var managedApproval = Assert.IsType<SensorTargetApproval>(managedReview.SuggestedApproval);
        Assert.Equal((first.Source, first.Protocol, first.Host, first.DnsResolver),
            (managedApproval.Source, managedApproval.Protocol, managedApproval.Host, managedApproval.DnsResolver));
        var id = Guid.NewGuid();
        var policyRoute = $"{route}/target-policies/{id:D}";
        using var approved = await credential.PutAsJsonAsync(policyRoute, new SensorTargetPolicyWrite(0, first));
        approved.EnsureSuccessStatusCode();
        using var saved = await credential.PostAsJsonAsync(route, settings);
        saved.EnsureSuccessStatusCode();
        var definition = Assert.IsType<SensorDefinition>(await saved.Content.ReadFromJsonAsync<SensorDefinition>());
        Assert.Equal("8.8.8.8", Assert.IsType<DnsSensorTarget>(definition.Settings.Target).Resolver);
        var reused = await Review(settings);
        Assert.True(reused.Approved);
        Assert.Equal("8.8.8.8", reused.DnsResolver);

        var changed = settings with { Target = target with { Resolver = "1.1.1.1" } };
        var review = await Review(changed);
        Assert.False(review.Approved);
        Assert.Equal(new SensorPolicyRevision(id, 1), review.PolicyToUpdate);
        var replacement = new SensorTargetPolicyWrite(1, Assert.IsType<SensorTargetApproval>(review.SuggestedApproval));
        Assert.Equal("1.1.1.1", replacement.Approval.DnsResolver);
        using var early = await credential.PostAsJsonAsync(route, changed);
        Assert.Equal(HttpStatusCode.Forbidden, early.StatusCode);
        using var update = await credential.PutAsJsonAsync(policyRoute, replacement);
        update.EnsureSuccessStatusCode();
        using var stale = await credential.PutAsJsonAsync(policyRoute, replacement);
        Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);
        Assert.False((await Review(definition.Settings)).Approved);
        Assert.True((await Review(changed)).Approved);
        using var revoked = await credential.SendAsync(new HttpRequestMessage(HttpMethod.Delete, policyRoute)
        { Content = JsonContent.Create(new SensorRevision(2)) });
        revoked.EnsureSuccessStatusCode();
        using var afterRevocation = await credential.PostAsJsonAsync(route, changed);
        Assert.Equal(HttpStatusCode.Forbidden, afterRevocation.StatusCode);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Dns_preset_choices_respect_deployment_networks_private_names_and_approval_permission(bool enabled)
    {
        await using var configured = factory.CreateRuntimeSibling(new Dictionary<string, string?>
        {
            ["Sensors:EnablePublicDnsResolverPresets"] = enabled.ToString(),
            ["Sensors:PrivateDnsSuffixes:0"] = "Split.Example.NET.",
            ["Sensors:ProtectedNetworks:0"] = "1.1.1.1/32"
        });
        string[] grants = [NetRatelPermissions.SensorManage];
        await using var authority = await CurrentPermissionApiFixture.CreateAsync(configured, grants, grants);
        using var administrator = await authority.Host.CreateLocalAdministratorClientAsync();
        using var restricted = authority.CredentialClient();
        var route = $"/api/v2/tenants/{authority.TenantId}/sensors/target-approval";

        async Task<SensorTargetReview> Review(HttpClient actor, string name, string? resolver = null, string? scope = null)
        {
            var target = new DnsSensorTarget(name, SensorDnsRecordType.A) { Resolver = resolver };
            using var response = await actor.PostAsJsonAsync(scope is null ? route : route + "?privateNetworks=" + Uri.EscapeDataString(scope),
                new SensorSettings("DNS policy fixture", new(SensorSourceKind.Server), target) { Conditions = [] });
            response.EnsureSuccessStatusCode();
            return Assert.IsType<SensorTargetReview>(await response.Content.ReadFromJsonAsync<SensorTargetReview>());
        }

        var publicReview = await Review(administrator, "public.example.net");
        if (enabled)
            Assert.Equal(["8.8.8.8", "9.9.9.9"], publicReview.DnsResolverOptions!.Select(option => option.Address));
        else
            Assert.Null(publicReview.DnsResolverOptions);
        Assert.Null((await Review(restricted, "public.example.net")).DnsResolverOptions);
        Assert.Null((await Review(administrator, "dc.split.example.net")).DnsResolverOptions);
        Assert.Null((await Review(administrator, "dc.office.internal")).DnsResolverOptions);
        Assert.Equal("sensor_destination_prohibited", (await Review(administrator, "public.example.net", "1.1.1.1")).Reason);
        Assert.Equal("sensor_destination_prohibited", (await Review(administrator, "dc.office.internal", "127.0.0.11")).Reason);
        var scoped = await Review(administrator, "dc.split.example.net", "fd12:3456::53", "fd12:3456::53/128");
        var approval = Assert.IsType<SensorTargetApproval>(scoped.SuggestedApproval);
        Assert.Equal("fd12:3456::53", approval.DnsResolver);
        Assert.Equal("fd12:3456::53/128", Assert.Single(approval.PrivateNetworks));
    }

    [Fact]
    public async Task Instance_monitoring_grants_only_the_public_listener_and_keeps_control_plane_destinations_protected()
    {
        const string site = "site.example.test";
        const string gateway = "gateway.example.test";
        await using var branded = factory.CreateRuntimeSibling(new Dictionary<string, string?>
        {
            ["Branding:SiteUrl"] = $"https://{site}",
            ["Branding:GatewayUrl"] = $"https://{gateway}",
            ["Sensors:ProtectedHosts:0"] = "protected.example.test",
            ["Sensors:ProtectedHosts:1"] = "8.8.4.4"
        });
        string[] grants = [NetRatelPermissions.SensorManage, NetRatelPermissions.SensorTargetPolicyManage];
        await using var authority = await CurrentPermissionApiFixture.CreateAsync(branded, grants, grants);
        using var administrator = await authority.Host.CreateLocalAdministratorClientAsync();
        using var credential = authority.CredentialClient();
        var route = $"/api/v2/tenants/{authority.TenantId}/sensors";
        var source = new SensorSource(SensorSourceKind.Server);

        async Task<SensorTargetReview> Review(HttpClient actor, SensorTarget target, SensorSource? location = null)
        {
            using var response = await actor.PostAsJsonAsync(route + "/target-approval",
                new SensorSettings("Public fixture", location ?? source, target) { Conditions = [] });
            response.EnsureSuccessStatusCode();
            return Assert.IsType<SensorTargetReview>(await response.Content.ReadFromJsonAsync<SensorTargetReview>());
        }

        foreach (var target in new SensorTarget[] { new TcpSensorTarget(site, 443), new TlsSensorTarget(site, 443) })
        {
            var suggestion = Assert.IsType<SensorTargetApproval>((await Review(administrator, target)).SuggestedApproval);
            Assert.True(suggestion.PublicInstanceCheck);
            Assert.Empty(suggestion.PrivateNetworks);
            Assert.Equal("sensor_instance_approval_permission_required", (await Review(credential, target)).Reason);
            var policyRoute = $"{route}/target-policies/{Guid.NewGuid():D}";
            using var tenantApproval = await credential.PutAsJsonAsync(policyRoute, new SensorTargetPolicyWrite(0, suggestion));
            Assert.Equal(HttpStatusCode.Forbidden, tenantApproval.StatusCode);
            using var implicitApproval = await administrator.PutAsJsonAsync(policyRoute,
                new SensorTargetPolicyWrite(0, suggestion with { PublicInstanceCheck = false }));
            Assert.Equal(HttpStatusCode.Forbidden, implicitApproval.StatusCode);
            using var explicitApproval = await administrator.PutAsJsonAsync(policyRoute, new SensorTargetPolicyWrite(0, suggestion));
            explicitApproval.EnsureSuccessStatusCode();
        }

        foreach (var target in new SensorTarget[]
        {
            new HttpSensorTarget($"https://{site}/health"),
            new TcpSensorTarget(site, 8444),
            new TlsSensorTarget($"sub.{site}", 443),
            new TlsSensorTarget(gateway, 443),
            new TcpSensorTarget("protected.example.test", 443),
            new TcpSensorTarget("169.254.169.254", 80),
            new DnsSensorTarget(site, SensorDnsRecordType.A) { Resolver = "8.8.4.4" }
        })
            Assert.Equal("sensor_destination_prohibited", (await Review(administrator, target)).Reason);

        var dns = new DnsSensorTarget(site, SensorDnsRecordType.A) { Resolver = "8.8.8.8" };
        var dnsApproval = Assert.IsType<SensorTargetApproval>((await Review(administrator, dns)).SuggestedApproval);
        Assert.False(dnsApproval.PublicInstanceCheck);
        Assert.Equal("8.8.8.8", dnsApproval.DnsResolver);
        Assert.Equal("sensor_private_network_approval_required",
            (await Review(administrator, new TcpSensorTarget("10.20.8.5", 443))).Reason);

        var clientId = Guid.NewGuid();
        await using (var scope = authority.Host.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<OrchestratorDbContext>();
            db.Agents.Add(new() { TenantId = authority.TenantId, Id = clientId, IsEnabled = true, Name = "Unsupported fixture" });
            await db.SaveChangesAsync();
        }
        Assert.Equal("sensor_client_capability_required",
            (await Review(administrator, new IcmpSensorTarget(site), new(SensorSourceKind.Client, clientId))).Reason);
    }

    [Fact]
    public async Task Sensor_client_search_uses_reported_hostnames_and_respects_the_tenant()
    {
        string[] grants = [NetRatelPermissions.SensorRead];
        await using var authority = await CurrentPermissionApiFixture.CreateAsync(factory, grants, grants);
        using var credential = authority.CredentialClient();
        var picked = Guid.NewGuid();
        Guid sensorId;
        await using (var scope = authority.Host.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<OrchestratorDbContext>();
            db.Agents.AddRange(
                new Agent { Id = picked, TenantId = authority.TenantId, Name = picked.ToString("D"),
                    DeviceInfoJson = """{"hostName":"APP-01"}""", IsEnabled = true },
                new Agent { Id = Guid.NewGuid(), TenantId = authority.TenantId, Name = "Fixture directory",
                    DeviceInfoJson = """{"otherField":"app"}""", IsEnabled = true },
                new Agent { Id = Guid.NewGuid(), TenantId = authority.ForeignTenantId,
                    DeviceInfoJson = """{"hostName":"APP-02"}""", IsEnabled = true });
            await db.SaveChangesAsync();
            var sensor = await new SensorStore(db, TimeProvider.System).CreateAsync(authority.TenantId,
                new("Fixture health", new(SensorSourceKind.Client, picked), new HttpSensorTarget("https://health.example.test/status"), Enabled: false)
                { Conditions = [] }, new("fixture-operator", null), default);
            sensorId = sensor.SensorId;
        }
        var route = $"/api/v2/tenants/{authority.TenantId}/sensors/clients";
        var match = Assert.Single((await credential.GetFromJsonAsync<SensorClientOption[]>(route + "?search=app"))!);
        Assert.Equal(picked, match.AgentId);
        Assert.Equal("APP-01", match.Name);
        Assert.Equal("APP-01", match.HostName);
        Assert.Equal(match, Assert.Single((await credential.GetFromJsonAsync<SensorClientOption[]>($"{route}?search={picked:D}"))!));
        var details = await credential.GetFromJsonAsync<SensorDefinition>($"/api/v2/tenants/{authority.TenantId}/sensors/{sensorId:D}");
        Assert.Equal("APP-01", details?.ClientName);
    }
}
