using System.Security.Claims;
using System.Text.Json;
using System.Text.Json.Nodes;
using AwesomeAssertions;
using NetRatel.AgentClient;
using NetRatel.Mcp.Core;
using NetRatel.Mcp.Tools;
using NetRatel.Shared.Contracts.Flows;
using NetRatel.Shared.Contracts.Monitoring;
using NetRatel.Shared.Contracts.Services;
using NetRatel.Shared.Operations;
using Xunit;

namespace NetRatel.Tests.Mcp;

public sealed partial class ManagedOperationsMcpTests
{
    [Theory]
    [InlineData("{}", null)]
    [InlineData("""{"page":5000,"pageSize":"20"}""", null)]
    [InlineData("""{"page":"1","pageSize":50}""", null)]
    [InlineData("""{"page":0,"pageSize":100}""", null)]
    [InlineData("""{"page":-1}""", "page")]
    [InlineData("""{"page":"5001"}""", "page")]
    [InlineData("""{"pageSize":21}""", "pageSize")]
    public void Incident_worklist_checks_each_paging_field(string data, string? invalidField)
    {
        var operation = ManagedOperationCatalog.Find("netratel_flows", "incident_deliveries")!;
        var payload = JsonSerializer.SerializeToElement(new { tenantId = 7, data = JsonNode.Parse(data) });
        Assert.Equal(invalidField is null, ManagedOperationCatalog.TryValidate(operation, payload, out var message));
        if (invalidField is not null) Assert.Contains(invalidField, message);
    }

    [Theory]
    [InlineData(NetRatelMcpTransport.Stdio)]
    [InlineData(NetRatelMcpTransport.StreamableHttp)]
    public async Task Source_diagnostic_reports_only_the_selected_action_and_allowlisted_source(NetRatelMcpTransport transport)
    {
        const string code = "incident_template_source_incompatible";
        var actionId = Guid.NewGuid();
        var nodeId = Guid.NewGuid();
        string Body(string label) => JsonSerializer.Serialize(new
        {
            code, token = "hidden", issue = new { code, nodeId, actionId, report = label, alertSource = "Sensors", reportRevision = "2", privateText = "hidden" }
        });
        var remote = new AgentClientRemoteException("remote_request_failed", "Rejected", 400, Body("Infrastructure monitoring report"), code);
        var client = new RecordingClient
        {
            Error = new NetRatelMcpApiException(remote.Code, remote.Message, remote.StatusCode, false, remote.RemoteCode)
                { FlowIssue = remote.FlowIssue }
        };
        var request = JsonSerializer.SerializeToElement(new { tenantId = 17, flowId = Guid.NewGuid(), data = new { expectedRevision = 3 } });
        var response = await Tools(client, transport).netratel_flows("publish_v2", request, true);
        response.Error!.Code.Should().Be(code);
        response.Data!["nodeId"]!.GetValue<Guid>().Should().Be(nodeId);
        response.Data!["actionId"]!.GetValue<Guid>().Should().Be(actionId);
        response.Data.ToJsonString().Should().NotContain("hidden");
        response.Failure!.Remediation.Should().Contain("Alert source");
        new AgentClientRemoteException("remote_request_failed", "Rejected", 400, Body("hidden"), code).FlowIssue.Should().BeNull();
    }

    [Theory]
    [InlineData(NetRatelMcpTransport.Stdio)]
    [InlineData(NetRatelMcpTransport.StreamableHttp)]
    public async Task Delete_requires_a_committed_minimal_result_and_preserves_the_exact_intent_on_uncertainty(NetRatelMcpTransport transport)
    {
        var client = new RecordingClient { Reply = JsonNode.Parse("{\"accepted\":true,\"privateGraph\":\"never echo\"}") };
        var tools = Tools(client, transport); var id = Guid.NewGuid();
        var request = JsonSerializer.SerializeToElement(new { tenantId = 17, flowId = id, data = new { expectedRevision = 4 } });
        var unknown = await tools.netratel_flows("delete", request, true);
        unknown.Success.Should().BeFalse(); unknown.Status.Should().Be("uncertain");
        unknown.Error!.Code.Should().Be("flow_delete_transport_uncertain"); unknown.Error.Retryable.Should().BeFalse();
        unknown.Failure!.RequiredOperation.Should().Be("netratel_flows/delete");
        unknown.Data!["flowId"]!.GetValue<string>().Should().Be(id.ToString());
        unknown.Data.ToJsonString().Should().NotContain("privateGraph").And.NotContain("never echo");
        client.Calls.Should().HaveCount(1);
        client.Reply = JsonSerializer.SerializeToNode(new { tenantId = 17, flowId = id, revision = 5, disposition = 0, code = "flow-deleted" });
        (await tools.netratel_flows("delete", request, true)).Success.Should().BeTrue();
    }

    [Theory]
    [InlineData(NetRatelMcpTransport.Stdio)]
    [InlineData(NetRatelMcpTransport.StreamableHttp)]
    public async Task Release_mutation_previews_and_confirms_the_same_version_in_both_transports(NetRatelMcpTransport transport)
    {
        var planToken = new string('P', 64);
        var idempotencyKey = new string('I', 64);
        var client = new RecordingClient
        {
            Reply = JsonSerializer.SerializeToNode(new { requiresConfirm = true, planToken, idempotencyKey })
        };
        var tools = Tools(client, transport);
        var data = new { version = "1.2.3", inventoryToken = new string('F', 64) };
        var preview = await tools.netratel_client_releases("confirm_delete", JsonSerializer.SerializeToElement(new { data }));
        Assert.True(preview.RequiresConfirmation);
        Assert.False(client.Calls[0].Body!["confirm"]!.GetValue<bool>());

        client.Reply = JsonSerializer.SerializeToNode(new { state = "Deleted", version = data.version, reclaimedBytes = 42L });
        var confirmation = JsonSerializer.SerializeToElement(new { data, planToken, idempotencyKey });
        var deleted = await tools.netratel_client_releases("confirm_delete", confirmation, confirm: true);
        Assert.True(deleted.Success);
        Assert.Equal(42, deleted.Data!["reclaimedBytes"]!.GetValue<int>());
        Assert.EndsWith("/netratel_client_releases/confirm_delete", client.Calls[1].Path);
        Assert.True(client.Calls[1].Body!["confirm"]!.GetValue<bool>());
        Assert.Equal(data.version, client.Calls[1].Body!["request"]!["data"]!["version"]!.GetValue<string>());
        Assert.False(client.Calls[1].Body!["request"]!.AsObject().ContainsKey("tenantId"));

        var arbitrarySource = JsonSerializer.SerializeToElement(new { data = new { releaseId = 42, version = "1.2.3", url = "https://example.test/file" } });
        Assert.False((await tools.netratel_client_releases("import", arbitrarySource, true)).Success);
        Assert.Equal(2, client.Calls.Count);
    }

    [Fact]
    public void Both_transports_expose_the_same_complete_typed_managed_schemas()
    {
        var http = NetRatelMcpToolDefinitions.CreateForHttp("prod").ToDictionary(tool => tool.ProtocolTool.Name);
        var stdio = NetRatelMcpToolDefinitions.CreateForStdio(new Dictionary<string, Type>
        {
            ["netratel_config"] = typeof(ReadOnlyTools), ["netratel_remote_support_v2"] = typeof(MutationTools)
        }, "prod").ToDictionary(tool => tool.ProtocolTool.Name);
        foreach (var name in new[] { "netratel_services", "netratel_monitoring", "netratel_sensors", "netratel_flows", "netratel_ai", "netratel_software", "netratel_cluster" })
        {
            var schema = http[name].ProtocolTool.InputSchema;
            schema.GetRawText().Should().Be(stdio[name].ProtocolTool.InputSchema.GetRawText());
            schema.GetRawText().Should().NotContain("\"$ref\"", "embedded DTO schemas must not retain references to the wrong document root");
            var alternatives = schema.GetProperty("oneOf").EnumerateArray().ToArray();
            alternatives.Select(item => item.GetProperty("properties").GetProperty("operation").GetProperty("const").GetString())
                .Should().BeEquivalentTo(ManagedOperationCatalog.Operations.Where(item => item.Tool == name).Select(item => item.Operation));
        }
        http["netratel_flows"].ProtocolTool.InputSchema.GetRawText().Should().Contain("InvestigateWithAi").And.Contain("expectedRevision").And.Contain("incidentPresentation").And.Contain("layoutDigest");
        http["netratel_monitoring"].ProtocolTool.InputSchema.GetRawText().Should().Contain("expectedConfigurationRevision");
        http["netratel_ai"].ProtocolTool.InputSchema.GetRawText().Should().Contain("selectedKey").And.Contain("callId");
    }

    [Theory]
    [InlineData(NetRatelMcpTransport.Stdio)]
    [InlineData(NetRatelMcpTransport.StreamableHttp)]
    public async Task Sensor_authority_inspection_is_read_only_and_transfer_requires_explicit_confirmation(NetRatelMcpTransport transport)
    {
        var client = new RecordingClient();
        var tools = Tools(client, transport);
        var sensorId = Guid.NewGuid();
        var read = JsonSerializer.SerializeToElement(new { tenantId = 17, sensorId });
        Assert.True((await tools.netratel_sensors("execution_authority", read)).Success);
        var request = JsonSerializer.SerializeToElement(new { tenantId = 17, sensorId,
            data = new { expectedRevision = 4, transferFlowAuthority = true } });
        Assert.True((await tools.netratel_sensors("rebind_authority", request)).RequiresConfirmation);
        Assert.True((await tools.netratel_sensors("rebind_authority", request, true)).Success);
        Assert.Equal(3, client.Calls.Count);
        var sent = client.Calls[2];
        Assert.EndsWith("/netratel_sensors/rebind_authority", sent.Path);
        Assert.True(sent.Body!["confirm"]!.GetValue<bool>());
        Assert.Equal(sensorId.ToString("D"), sent.Body["request"]!["sensorId"]!.GetValue<string>());
        Assert.True(sent.Body["request"]!["data"]!["transferFlowAuthority"]!.GetValue<bool>());
        var spoof = JsonSerializer.SerializeToElement(new { tenantId = 17, sensorId,
            data = new { expectedRevision = 4, principalId = "other" } });
        Assert.False((await tools.netratel_sensors("rebind_authority", spoof, true)).Success);
        Assert.Equal(3, client.Calls.Count);
    }

    [Theory]
    [InlineData(NetRatelMcpTransport.Stdio)]
    [InlineData(NetRatelMcpTransport.StreamableHttp)]
    public async Task Sensor_retirement_preserves_tenant_identity_and_expected_revision(NetRatelMcpTransport transport)
    {
        var client = new RecordingClient();
        var tools = Tools(client, transport);
        var sensorId = Guid.NewGuid();
        var request = JsonSerializer.SerializeToElement(new { tenantId = 17, sensorId, data = new { expectedRevision = 4 } });
        Assert.True((await tools.netratel_sensors("delete", request)).RequiresConfirmation);
        Assert.True((await tools.netratel_sensors("delete", request, confirm: true)).Success);
        Assert.Equal(2, client.Calls.Count);
        var sent = client.Calls[1];
        Assert.EndsWith("/netratel_sensors/delete", sent.Path);
        Assert.Equal(sensorId.ToString("D"), sent.Body!["request"]!["sensorId"]!.GetValue<string>());
        Assert.Equal(4, sent.Body["request"]!["data"]!["expectedRevision"]!.GetValue<int>());
    }

    [Theory]
    [InlineData(NetRatelMcpTransport.StreamableHttp)]
    [InlineData(NetRatelMcpTransport.Stdio)]
    public async Task Monitoring_query_and_long_cursor_keep_the_shared_contract_across_transports(NetRatelMcpTransport transport)
    {
        var client = new RecordingClient();
        var tools = Tools(client, transport);
        var cursor = new string('A', MonitoringQueryLimits.MaximumCursorLength);
        var request = JsonSerializer.SerializeToElement(new { tenantId = 7, limit = 100, cursor, view = "Firing",
            clientId = Guid.NewGuid(), severity = "Warning", text = "backup", fromUtc = "2026-11-01T00:00:00Z", toExclusiveUtc = "2026-11-08T00:00:00Z" });
        (await tools.netratel_monitoring("series", request)).Success.Should().BeTrue();
        client.Calls.Single().Body!["request"]!["cursor"]!.GetValue<string>().Should().Be(cursor);
        var schema = NetRatelMcpToolDefinitions.CreateForHttp("prod").Single(tool => tool.ProtocolTool.Name == "netratel_monitoring")
            .ProtocolTool.InputSchema.GetProperty("oneOf").EnumerateArray()
            .Single(operation => operation.GetProperty("properties").GetProperty("operation").GetProperty("const").GetString() == "series")
            .GetProperty("properties").GetProperty("request").GetProperty("properties");
        schema.GetProperty("cursor").GetProperty("maxLength").GetInt32().Should().Be(MonitoringQueryLimits.MaximumCursorLength);
        schema.GetProperty("view").GetProperty("enum").EnumerateArray().Select(item => item.GetString()).Should().Contain("All").And.Contain("Firing");
        var invalid = JsonSerializer.SerializeToElement(new { tenantId = 7, cursor = cursor + "A" });
        ManagedOperationCatalog.TryValidate(ManagedOperationCatalog.Find("netratel_monitoring", "series")!, invalid, out _).Should().BeFalse();
    }

    [Theory]
    [InlineData("{\"tenantId\":\"7\"}")]
    [InlineData("{\"tenantId\":null}")]
    [InlineData("{\"tenantId\":7,\"tenantId\":8}")]
    [InlineData("{\"tenantId\":7,\"limit\":\"50\"}")]
    [InlineData("{\"tenantId\":7,\"limit\":101}")]
    [InlineData("{\"tenantId\":7,\"operatorId\":\"admin\"}")]
    [InlineData("{\"tenantId\":7,\"view\":\"invalid\"}")]
    [InlineData("{\"tenantId\":7,\"severity\":17}")]
    [InlineData("{\"tenantId\":7,\"clientId\":\"not-a-client\"}")]
    [InlineData("{\"tenantId\":7,\"fromUtc\":\"2026-11-08T00:00:00Z\",\"toExclusiveUtc\":\"2026-11-01T00:00:00Z\"}")]
    public void Invalid_or_impersonating_request_shapes_fail_without_throwing(string json)
    {
        using var request = JsonDocument.Parse(json);
        ManagedOperationCatalog.TryValidate(ManagedOperationCatalog.Find("netratel_monitoring", "series")!, request.RootElement, out _).Should().BeFalse();
    }

    [Fact]
    public void Required_DTO_members_and_unknown_nested_authority_are_rejected()
    {
        var descriptor = ManagedOperationCatalog.Find("netratel_flows", "create")!;
        foreach (var data in new[] { "{}", "{\"name\":null}", "{\"name\":\"draft\",\"publishedBy\":\"admin\"}" })
        {
            using var request = JsonDocument.Parse("{\"tenantId\":7,\"data\":" + data + "}");
            ManagedOperationCatalog.TryValidate(descriptor, request.RootElement, out _).Should().BeFalse();
        }
        using var valid = JsonDocument.Parse("{\"tenantId\":7,\"data\":{\"name\":\"draft\"}}");
        ManagedOperationCatalog.TryValidate(descriptor, valid.RootElement, out _).Should().BeTrue();
    }

    [Theory]
    [InlineData(NetRatelMcpTransport.StreamableHttp)]
    [InlineData(NetRatelMcpTransport.Stdio)]
    public async Task Service_control_requires_confirmation_and_preserves_exact_operation_identity(NetRatelMcpTransport transport)
    {
        var client = new RecordingClient();
        var tools = Tools(client, transport);
        var command = new ClientServiceControlRequest(Guid.NewGuid(), "worker@instance.service", ClientServicePlatform.LinuxSystemd, ClientServiceControlAction.Restart, "approved recovery");
        var payload = JsonSerializer.SerializeToElement(new { tenantId = 7, agentId = Guid.NewGuid(), data = command }, ManagedOperationCatalog.JsonOptions);
        var preview = await tools.netratel_services("control", payload);
        preview.RequiresConfirmation.Should().BeTrue();
        client.Calls.Should().ContainSingle();
        client.Calls[0].Body!["confirm"]!.GetValue<bool>().Should().BeFalse("the API must authorize a preview without applying the operation");
        (await tools.netratel_services("control", payload, true)).Success.Should().BeTrue();
        client.Calls.Should().HaveCount(2);
        var call = client.Calls[1];
        call.Path.Should().Be("/api/v2/mcp/operator/application/netratel_services/control");
        call.Body!["request"]!["data"]!["operationId"]!.GetValue<string>().Should().Be(command.OperationId.ToString("D"));
        call.Body["request"]!["data"]!["serviceName"]!.GetValue<string>().Should().Be(command.ServiceName);
        call.Body["confirm"]!.GetValue<bool>().Should().BeTrue();
    }

    [Theory]
    [InlineData(NetRatelMcpTransport.StreamableHttp, "acknowledge_offline")]
    [InlineData(NetRatelMcpTransport.StreamableHttp, "clear_offline")]
    [InlineData(NetRatelMcpTransport.Stdio, "acknowledge_offline")]
    [InlineData(NetRatelMcpTransport.Stdio, "clear_offline")]
    public async Task Offline_alert_actions_keep_tenant_authority_and_explicit_confirmation(NetRatelMcpTransport transport, string operation)
    {
        var client = new RecordingClient();
        var tools = Tools(client, transport);
        var ruleId = Guid.NewGuid();
        var action = new MonitoringOperatorActionDto(Guid.NewGuid(), "Reviewed offline alert", ExpectedConfigurationRevision: 17, ExpectedOperatorRevision: 3);
        var request = JsonSerializer.SerializeToElement(new { tenantId = 7, ruleId, data = action }, ManagedOperationCatalog.JsonOptions);

        (await tools.netratel_monitoring(operation, request)).RequiresConfirmation.Should().BeTrue();
        (await tools.netratel_monitoring(operation, request, true)).Success.Should().BeTrue();

        client.Calls.Should().HaveCount(2);
        client.Calls[0].Body!["confirm"]!.GetValue<bool>().Should().BeFalse();
        var confirmed = client.Calls[1];
        confirmed.Path.Should().Be($"/api/v2/mcp/operator/application/netratel_monitoring/{operation}");
        confirmed.Body!["confirm"]!.GetValue<bool>().Should().BeTrue();
        confirmed.Body["request"]!.AsObject().Select(property => property.Key).Should().BeEquivalentTo("tenantId", "ruleId", "data");
        confirmed.Body["request"]!["data"]!["occurrenceId"]!.GetValue<string>().Should().Be(action.OccurrenceId.ToString("D"));
        var descriptor = McpOperationTargetCatalog.Find("netratel_monitoring", operation)!;
        descriptor.Model.Should().Be(McpOperationTargetModel.Tenant);
    }

    [Fact]
    public void Aggregate_actions_forbid_client_resource_overrides_and_keep_normal_client_UUIDs_strict()
    {
        var action = new MonitoringOperatorActionDto(Guid.NewGuid(), "Reviewed offline alert");
        var request = JsonSerializer.SerializeToNode(new { tenantId = 7, ruleId = Guid.NewGuid(), data = action }, ManagedOperationCatalog.JsonOptions)!.AsObject();
        var aggregate = ManagedOperationCatalog.Find("netratel_monitoring", "acknowledge_offline")!;
        ManagedOperationCatalog.TryValidate(aggregate, JsonSerializer.SerializeToElement(request), out _).Should().BeTrue();
        request["agentId"] = Guid.Empty;
        ManagedOperationCatalog.TryValidate(aggregate, JsonSerializer.SerializeToElement(request), out _).Should().BeFalse();
        request.Remove("agentId");
        request["resourceKey"] = MonitoringOfflinePresentation.ResourceKey;
        ManagedOperationCatalog.TryValidate(aggregate, JsonSerializer.SerializeToElement(request), out _).Should().BeFalse();
        request["agentId"] = Guid.Empty;
        var normal = ManagedOperationCatalog.Find("netratel_monitoring", "acknowledge")!;
        ManagedOperationCatalog.TryValidate(normal, JsonSerializer.SerializeToElement(request), out _).Should().BeFalse();

        var schema = NetRatelMcpToolDefinitions.CreateForHttp("prod").Single(tool => tool.ProtocolTool.Name == "netratel_monitoring")
            .ProtocolTool.InputSchema.GetProperty("oneOf").EnumerateArray()
            .Single(operation => operation.GetProperty("properties").GetProperty("operation").GetProperty("const").GetString() == "acknowledge_offline")
            .GetProperty("properties").GetProperty("request");
        schema.GetProperty("additionalProperties").GetBoolean().Should().BeFalse();
        schema.GetProperty("properties").EnumerateObject().Select(property => property.Name).Should().BeEquivalentTo("tenantId", "ruleId", "data");
    }

    [Theory]
    [InlineData(NetRatelMcpTransport.StreamableHttp)]
    [InlineData(NetRatelMcpTransport.Stdio)]
    public async Task Denied_preview_never_offers_confirmation_or_retries(NetRatelMcpTransport transport)
    {
        var client = new RecordingClient { Deny = true };
        var tools = Tools(client, transport);
        var create = JsonSerializer.SerializeToElement(new { tenantId = 7, data = new FlowCreateRequest("inspect disks") }, ManagedOperationCatalog.JsonOptions);
        var result = await tools.netratel_flows("create", create);
        result.Success.Should().BeFalse();
        result.RequiresConfirmation.Should().BeFalse();
        result.Error!.Code.Should().Be("permission_denied");
        client.Calls.Should().ContainSingle();
        client.Calls[0].Body!["confirm"]!.GetValue<bool>().Should().BeFalse();
    }

    [Theory]
    [InlineData(NetRatelMcpTransport.StreamableHttp)]
    [InlineData(NetRatelMcpTransport.Stdio)]
    public async Task Incident_recovery_previews_and_confirms_the_shared_typed_operation(NetRatelMcpTransport transport)
    {
        var client = new RecordingClient
        {
            Reply = JsonSerializer.SerializeToNode(new { requiresConfirm = true, items = new[] { new { previewToken = new string('a', 64) } } })
        };
        var tools = Tools(client, transport);
        var id = new IncidentDeliveryId(Guid.NewGuid(), Guid.NewGuid());
        var resolution = new IncidentDeliveryResolutionRequest(Guid.NewGuid(), IncidentDeliveryDecision.Discard, "Reviewed",
            [new(id)]);
        JsonElement Request(IncidentDeliveryResolutionRequest data) =>
            JsonSerializer.SerializeToElement(new { tenantId = 7, data }, ManagedOperationCatalog.JsonOptions);
        var preview = await tools.netratel_flows("incident_deliveries_resolve", Request(resolution));
        Assert.True(preview.RequiresConfirmation);
        Assert.Contains("preview tokens", preview.Summary);
        client.Reply = JsonSerializer.SerializeToNode(new[] { new { id, code = "delivery-discarded" } });
        var confirmed = await tools.netratel_flows("incident_deliveries_resolve",
            Request(resolution with { Items = [new(id, PreviewToken: new string('a', 64))] }), true);
        Assert.True(confirmed.Success);
        Assert.Equal(2, client.Calls.Count);
        Assert.All(client.Calls, call => Assert.EndsWith("/netratel_flows/incident_deliveries_resolve", call.Path, StringComparison.Ordinal));
        Assert.True(client.Calls[1].Body!["confirm"]!.GetValue<bool>());
        Assert.Equal(resolution.OperationId.ToString("D"), client.Calls[1].Body!["request"]!["data"]!["operationId"]!.GetValue<string>());
    }

    [Fact]
    public async Task Flow_dry_run_and_draft_edit_remain_distinct_from_publication()
    {
        var client = new RecordingClient();
        var tools = Tools(client, NetRatelMcpTransport.Stdio);
        var create = JsonSerializer.SerializeToElement(new { tenantId = 7, data = new FlowCreateRequest("inspect disks") }, ManagedOperationCatalog.JsonOptions);
        (await tools.netratel_flows("create", create, true)).Success.Should().BeTrue();
        client.Calls.Single().Path.Should().EndWith("/netratel_flows/create");
        client.Calls.Should().NotContain(call => call.Path.Contains("publish", StringComparison.Ordinal));
        ManagedOperationCatalog.Find("netratel_flows", "save_draft")!.Permission.Should().Be("flow.edit");
        ManagedOperationCatalog.Find("netratel_flows", "publish")!.Permission.Should().Be("flow.publish");
        ManagedOperationCatalog.Find("netratel_flows", "dry_run")!.Mutation.Should().BeFalse();
    }

    [Fact]
    public void Delegation_keeps_the_external_issuer_separate_from_the_gateway_issuer()
    {
        var principal = new ClaimsPrincipal(new ClaimsIdentity(
        [new Claim("sub", "external-subject"), new Claim("iss", "https://id.example/realm"), new Claim("scope", "netratel.mcp.observe")], "Oidc"));
        McpOperatorDelegationIdentityFactory.TryCreate(principal, out var identity).Should().BeTrue();
        var tokens = new McpOperatorDelegationTokenService(new McpOperatorDelegationOptions
        {
            Enabled = true, Issuer = "netratel-test-gateway", Audience = "netratel-test-api", KeyId = "test",
            SharedKeyBase64 = Convert.ToBase64String(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32))
        });
        var signed = tokens.Create(identity!, new McpOperatorDelegationRequest("netratel_flows", "list", "request-1",
            "https://mcp.example/mcp", "prod", 7));
        tokens.TryValidate(signed, out var restored).Should().BeTrue();
        restored!.Identity.ExternalIssuer.Should().Be("https://id.example/realm");
        restored.Identity.Subject.Should().Be("external-subject");
    }

    [Theory]
    [InlineData(NetRatelMcpTransport.StreamableHttp)]
    [InlineData(NetRatelMcpTransport.Stdio)]
    public async Task Software_reads_are_inert_and_refresh_is_explicitly_confirmed(NetRatelMcpTransport transport)
    {
        var client = new RecordingClient();
        var tools = Tools(client, transport);
        var agentId = Guid.NewGuid();
        var read = JsonSerializer.SerializeToElement(new { tenantId = 7, agentId, data = new NetRatel.Shared.Contracts.SoftwareInventory.SoftwareInventoryQuery() }, ManagedOperationCatalog.JsonOptions);
        (await tools.netratel_software("snapshot", read)).Success.Should().BeTrue();
        client.Calls.Should().ContainSingle().Which.Path.Should().EndWith("/netratel_software/snapshot");
        var refresh = JsonSerializer.SerializeToElement(new { tenantId = 7, agentId, data = new NetRatel.Shared.Contracts.SoftwareInventory.SoftwareRefreshRequest() }, ManagedOperationCatalog.JsonOptions);
        (await tools.netratel_software("refresh", refresh)).RequiresConfirmation.Should().BeTrue();
        (await tools.netratel_software("refresh", refresh, true)).Success.Should().BeTrue();
        client.Calls.Last().Body!["confirm"]!.GetValue<bool>().Should().BeTrue();
        ManagedOperationCatalog.Find("netratel_software", "refresh")!.Permission.Should().Be("client.manage");
        ManagedOperationCatalog.Find("netratel_software", "set_policy")!.Permission.Should().Be("tenant.admin");
    }

    private static NetRatelMcpOperationalTools Tools(RecordingClient client, NetRatelMcpTransport transport) => new(client,
        new NetRatelMcpHostContext(new NetRatelMcpTarget("prod", new Uri("https://api.example"), new Uri("https://mcp.example/mcp"),
            NetRatelMcpCatalog.Revision), transport, "test"));

    private sealed class RecordingClient : INetRatelMcpApiClient
    {
        public NetRatelMcpApiException? Error { get; init; }
        public bool Deny { get; init; }
        public bool AllowDirectReads { get; init; }
        public JsonNode? Reply { get; set; }
        public List<(string Path, JsonNode? Body)> Calls { get; } = [];
        public Task<JsonNode?> GetAsync(string path, CancellationToken cancellationToken = default)
        {
            if (!AllowDirectReads) throw new InvalidOperationException("Managed operations must use their dedicated adapter.");
            Calls.Add((path, null));
            return Task.FromResult<JsonNode?>(new JsonObject());
        }
        public Task<JsonNode?> SendAsync(HttpMethod method, string path, JsonNode? body = null, CancellationToken cancellationToken = default)
        {
            method.Should().Be(HttpMethod.Post);
            Calls.Add((path, body?.DeepClone()));
            if (Error is not null) throw Error;
            if (Deny) throw new NetRatelMcpApiException("permission_denied", "Permission denied.", 403, false);
            if (Reply is not null) return Task.FromResult<JsonNode?>(Reply.DeepClone());
            return Task.FromResult<JsonNode?>(body?["confirm"]?.GetValue<bool>() == false
                ? new JsonObject { ["requiresConfirm"] = true }
                : new JsonObject { ["accepted"] = true });
        }
    }
}
