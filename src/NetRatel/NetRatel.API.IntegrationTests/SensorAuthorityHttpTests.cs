using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using NetRatel.Application.Monitoring;
using NetRatel.Infrastructure;
using NetRatel.Infrastructure.Identity.Authorization;
using NetRatel.Infrastructure.Persistence;
using NetRatel.Shared.Contracts.Monitoring;
using NetRatel.Shared.Contracts.Sensors;
using Xunit;

[Trait("category", "integration")]
[Collection(ApiIntegrationCollection.Name)]
public sealed class SensorAuthorityHttpTests(ApiFactory factory)
{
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
        Assert.Equal(new SensorTargetReview(false), await restrictedReview.Content.ReadFromJsonAsync<SensorTargetReview>());
        await authority.ChangeCurrentAuthorityAsync("grant", NetRatelPermissions.SensorRead);
        using var revoked = await credential.GetAsync(item);
        Assert.Equal(HttpStatusCode.Forbidden, revoked.StatusCode);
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
