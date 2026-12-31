using System.Net;
using System.Text;
using System.Text.Json;
using AwesomeAssertions;
using Xunit;

namespace NetRatel.Tests.Cli;

public sealed partial class NetRatelCliTests
{
    [Theory]
    [InlineData("--token-url")]
    [InlineData("--client-id")]
    [InlineData("--username")]
    [InlineData("--scope")]
    public async Task Setup_wrapper_rejects_global_provider_options_instead_of_silently_ignoring_them(string option)
    {
        var output = new StringWriter();
        var errors = new StringWriter();
        var code = await NetRatelCli.RunAsync([option, "do-not-echo-provider-value", "setup", "--non-interactive"], new CliRuntime { Out = output, Error = errors });
        code.Should().Be(CliExitCodes.ValidationError);
        output.ToString().Should().BeEmpty();
        errors.ToString().Should().Contain("guided External authentication fields or dedicated environment settings").And.NotContain("do-not-echo-provider-value");
    }

    [Fact]
    public async Task Setup_wrapper_forwards_explicit_host_target_and_existing_service_audience()
    {
        var directory = Path.Combine(Path.GetTempPath(), "netratel-cli-host-" + Guid.NewGuid().ToString("N"));
        var output = new StringWriter();
        var errors = new StringWriter();
        try
        {
            var code = await NetRatelCli.RunAsync([
                "setup", "--instance", "https://instance.example/mcp", "--target", "http-host", "--mode", "host",
                "--non-interactive", "--auth-mode", "local", "--deployment-manager", "release-compose", "--output-directory", directory, "--api-m2m-audience", "custom.api",
                "--api-m2m-authority", "https://identity.example",
                "--existing-m2m-callers", "existing.client"
            ], new CliRuntime { Out = output, Error = errors });
            code.Should().Be(0, errors.ToString());
            errors.ToString().Should().BeEmpty();
            using var result = JsonDocument.Parse(output.ToString());
            result.RootElement.GetProperty("state").GetString().Should().Be("configuration-generated-deployment-preflight-pending");
            result.RootElement.GetProperty("deploymentPreflight").GetString().Should().Be("pending");
            result.RootElement.GetProperty("endToEndVerified").GetBoolean().Should().BeFalse();
            var api = await File.ReadAllTextAsync(Path.Combine(directory, "api.env"));
            api.Should().Contain("M2MClients__netratel_mcp_http__AllowedAudiences__0='custom.api'");
            api.Should().Contain("M2M__AllowedCallerClientIds__0='existing.client'");
            api.Should().NotContain("\nM2M__Authority=").And.NotContain("\nM2M__Audience=");
            (await File.ReadAllTextAsync(Path.Combine(directory, "mcp-http.env"))).Should().Contain("ApiM2MScope='custom.api'");
            NetRatel.AgentClient.NetRatelHttpHostingSetupService.LoadRequest(directory)!.ApiServiceAuthority.Should().Be("https://identity.example");
        }
        finally { if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true); }
    }

    [Fact]
    public async Task Setup_wrapper_forwards_host_verification_to_the_shared_saved_deployment_guard()
    {
        var directory = Path.Combine(Path.GetTempPath(), "netratel-cli-verify-" + Guid.NewGuid().ToString("N"));
        var output = new StringWriter();
        var errors = new StringWriter();
        var code = await NetRatelCli.RunAsync([
            "setup", "--instance", "https://instance.example", "--target", "http-host", "--verify", "--non-interactive",
            "--deployment-manager", "release-compose", "--output-directory", directory
        ], new CliRuntime { Out = output, Error = errors });
        code.Should().Be(NetRatel.Setup.SetupCommand.NonInteractiveExitCode);
        output.ToString().Should().BeEmpty();
        errors.ToString().Should().Contain("No saved server setup was found").And.NotContain("Unrecognized command");
        Directory.Exists(directory).Should().BeFalse();
    }

    [Fact]
    public void CliConfig_uses_an_explicit_integration_credential_without_oidc_fallback()
    {
        var config = new CliConfig("https://api.example", null, null, null, null, null)
        {
            IntegrationCredential = "nrt_ic_12345678opaque"
        };

        var resolved = config.Resolve();

        resolved.AuthenticationMode.Should().Be(CliAuthenticationMode.IntegrationCredential);
        resolved.IntegrationCredential.Should().Be("nrt_ic_12345678opaque");
        resolved.OidcTokenUrl.Should().BeEmpty();
    }

    [Fact]
    public void CliConfig_rejects_ambiguous_oidc_and_integration_credential_selection()
    {
        var config = new CliConfig("https://api.example", "https://auth.example/token", "client", "agent", "secret", "scope")
        {
            IntegrationCredential = "nrt_ic_12345678opaque"
        };

        config.Invoking(value => value.Resolve()).Should().Throw<CliValidationException>()
            .WithMessage("*cannot be combined*");
    }

    [Fact]
    public async Task CliRuntime_sends_an_integration_credential_directly_without_calling_an_oidc_endpoint()
    {
        var calls = 0;
        var runtime = new CliRuntime(() => new RecordingHandler(request =>
        {
            calls++;
            request.RequestUri!.Host.Should().Be("api.example");
            request.Headers.Authorization!.Scheme.Should().Be("Bearer");
            request.Headers.Authorization.Parameter.Should().Be("nrt_ic_12345678opaque");
            return Task.FromResult(Json(HttpStatusCode.Unauthorized, "{\"code\":\"invalid_integration_credential\"}"));
        }));
        var config = new CliConfig("https://api.example", null, null, null, null, null)
        {
            IntegrationCredential = "nrt_ic_12345678opaque"
        };

        using var client = await runtime.CreateAuthenticatedClientAsync(config.Resolve());
        using var response = await client.GetAsync("/api/v2/agents/7/telemetry");

        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        calls.Should().Be(1, "a rejected integration credential must not fall back to OIDC");
    }

    [Fact]
    public void CliConfig_Uses_Public_Environment_Names_And_Preserves_Legacy_Aliases()
    {
        var variables = new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            [CliConfig.ApiBaseUrlEnvironmentVariable] = "https://public.example.test",
            [CliConfig.OidcTokenUrlEnvironmentVariable] = "https://issuer.example.test/token",
            [CliConfig.OidcClientIdEnvironmentVariable] = "public-cli",
            [CliConfig.OidcUsernameEnvironmentVariable] = "operator@example.test",
            [CliConfig.OidcAppPasswordEnvironmentVariable] = "synthetic-password",
            [CliConfig.OidcScopeEnvironmentVariable] = "netratel.api",
            ["BT_NetRatel_API_BASE_URL"] = "https://legacy.example.test",
            ["BT_OIDC_CLIENT_ID"] = "legacy-cli"
        };

        var config = CliConfig.FromEnvironment(name => variables.GetValueOrDefault(name));

        config.Resolve().Should().BeEquivalentTo(new ResolvedCliConfig(
            new Uri("https://public.example.test"),
            "https://issuer.example.test/token",
            "public-cli",
            "operator@example.test",
            "synthetic-password",
            "netratel.api"));
    }

    [Fact]
    public void CliConfig_Uses_Legacy_Environment_Aliases_When_Public_Names_Are_Absent()
    {
        var variables = new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            ["BT_NetRatel_API_BASE_URL"] = "https://legacy.example.test",
            ["BT_OIDC_TOKEN_URL"] = "https://legacy-issuer.example.test/token",
            ["BT_OIDC_CLIENT_ID"] = "legacy-cli",
            ["BT_OIDC_USERNAME"] = "operator@example.test",
            ["BT_OIDC_APP_PASSWORD"] = "synthetic-password",
            ["BT_OIDC_SCOPE"] = "netratel.api"
        };

        var config = CliConfig.FromEnvironment(name => variables.GetValueOrDefault(name));

        config.Resolve().OidcClientId.Should().Be("legacy-cli");
        config.Resolve().ApiBaseUrl.Should().Be(new Uri("https://legacy.example.test"));
    }

    [Fact]
    public void RootCommand_Exposes_OperatorSurface()
    {
        var root = NetRatelCli.BuildRoot(new CliRuntime());
        var commandNames = root.Children.OfType<System.CommandLine.Command>().Select(c => c.Name).ToArray();

        commandNames.Should().Contain([
            "auth",
            "config",
            "health",
            "logs",
            "tenants",
            "scripts",
            "jobs",
            "job-runs",
            "tasks",
            "clients",
            "client-files",
            "files-v2",
            "commands",
            "scripts-v2",
            "tasks-v2",
            "requests-v2",
            "tenants-v2",
            "onboarding-v2",
            "clients-v2",
            "services",
            "monitoring",
            "flows",
            "ai",
            "notifications-v2",
            "events-v2",
            "connectivity-v2",
            "terminal-v2",
            "terminal",
            "requests",
            "secrets",
            "search",
            "telemetry",
            "connectivity",
            "notifications",
            "events",
            "system",
            "raw"
        ]);
    }

    [Fact]
    public void TaskCommand_Exposes_Only_SourceBacked_V2_Reads()
    {
        var root = NetRatelCli.BuildRoot(new CliRuntime());
        var tasks = root.Children.OfType<System.CommandLine.Command>().Single(command => command.Name == "tasks");

        tasks.Children.OfType<System.CommandLine.Command>().Select(command => command.Name).Should().BeEquivalentTo(
            ["list", "result", "recent", "get", "logs", "logs-by-request"]);
    }

    [Theory]
    [InlineData("script_hash_mismatch", true)]
    [InlineData("unknown", false)]
    public async Task SourceValidation_UsesKnownCorrectionsAndOmitsRawDetails(string issue, bool recognized)
    {
        var errors = new StringWriter();
        var code = await RunCliAsync(["scripts", "tenant-validate", "--tenant-id", "7", "--body",
            """{"content":"printf fixture","scriptType":"Bash"}"""], request =>
        {
            if (request.RequestUri!.Host == "auth.example")
                return Task.FromResult(Json(HttpStatusCode.OK, """{"access_token":"minted-token"}"""));
            return Task.FromResult(Json(HttpStatusCode.BadRequest, JsonSerializer.Serialize(new
            {
                code = "script_invalid", correlationId = "fixture-42", detail = "upstream-only",
                validation = new { code = issue, field = "upstream-only", remediation = "upstream-only" }
            })));
        }, errors: errors);

        code.Should().Be(CliExitCodes.RemoteError);
        errors.ToString().Should().NotContain("upstream-only");
        using var output = JsonDocument.Parse(errors.ToString());
        var error = output.RootElement.GetProperty("error");
        error.GetProperty("code").GetString().Should().Be("api_request_failed");
        using var body = JsonDocument.Parse(error.GetProperty("responseBody").GetString()!);
        body.RootElement.GetProperty("correlationId").GetString().Should().Be("fixture-42");
        var validation = body.RootElement.GetProperty("validation");
        if (recognized)
        {
            validation.GetProperty("field").GetString().Should().Be("contentHash");
            error.GetProperty("message").GetString().Should().Contain("script_hash_mismatch").And.Contain("UTF-8");
        }
        else
            validation.ValueKind.Should().Be(JsonValueKind.Null);
    }

    [Fact]
    public void ScriptsCommand_Exposes_SourceBacked_Reads_And_Scoped_Authoring()
    {
        var root = NetRatelCli.BuildRoot(new CliRuntime());
        var scripts = root.Children.OfType<System.CommandLine.Command>().Single(command => command.Name == "scripts");

        scripts.Children.OfType<System.CommandLine.Command>().Select(command => command.Name).Should().BeEquivalentTo(
            ["list", "get", "params", "shared-list", "shared-get", "shared-validate", "tenant-list", "tenant-get", "tenant-validate",
                "shared-create", "shared-update", "shared-delete", "tenant-create", "tenant-update", "tenant-delete", "copy-to-tenant"]);
    }

    [Fact]
    public void ScriptsV2Command_Exposes_The_Owned_Preview_And_Confirmation_Lifecycle()
    {
        var root = NetRatelCli.BuildRoot(new CliRuntime());
        var scripts = root.Children.OfType<System.CommandLine.Command>().Single(command => command.Name == "scripts-v2");

        scripts.Children.OfType<System.CommandLine.Command>().Select(command => command.Name).Should().BeEquivalentTo(
            ["list", "get", "params", "validate", "preview-create", "create", "preview-update", "update", "preview-parse-manifest", "parse-manifest", "preview-delete", "delete", "preview-run", "run"]);
    }

    [Fact]
    public void TasksV2Command_Exposes_Only_The_Owned_Preview_Confirmation_And_Result_Lifecycle()
    {
        var root = NetRatelCli.BuildRoot(new CliRuntime());
        var tasks = root.Children.OfType<System.CommandLine.Command>().Single(command => command.Name == "tasks-v2");

        tasks.Children.OfType<System.CommandLine.Command>().Select(command => command.Name).Should().BeEquivalentTo(
            ["list", "recent", "get", "logs", "logs-by-request", "preview-create-command", "create-command", "preview-run-library-script", "run-library-script", "preview-cancel", "cancel"]);
    }

    [Fact]
    public void ClientsV2Command_Exposes_Only_The_PolicyAdmitted_Read_And_Lifecycle_Surface()
    {
        var root = NetRatelCli.BuildRoot(new CliRuntime());
        var clients = root.Children.OfType<System.CommandLine.Command>().Single(command => command.Name == "clients-v2");

        clients.Children.OfType<System.CommandLine.Command>().Select(command => command.Name).Should().BeEquivalentTo(
            ["get", "presence", "capabilities", "binding", "telemetry", "update-attempts", "update-metadata", "metadata", "set-metadata", "preview-ping", "confirm-ping", "preview-software-update", "confirm-software-update", "preview-disable", "confirm-disable", "preview-enable", "confirm-enable", "preview-delete", "confirm-delete"]);
    }

    [Theory]
    [InlineData("services", "inventory", "netratel_services", "{\"services\":[{\"serviceName\":\"sshd.service\"}]}", "sshd.service")]
    [InlineData("clients-v2", "metadata", "netratel_clients", "{\"tags\":[\"linux\",\"production\"]}", "production")]
    public async Task ManagedClientReads_Send_Exact_Tenant_And_Agent_Through_Authenticated_Adapter(
        string command, string operation, string tool, string response, string expectedOutput)
    {
        var agentId = Guid.NewGuid();
        var output = new StringWriter();
        var requests = 0;

        var code = await RunCliAsync([command, operation, "--tenant-id", "7", "--agent-id", agentId.ToString("D")], async request =>
        {
            if (request.RequestUri!.Host == "auth.example")
                return Json(HttpStatusCode.OK, """{"access_token":"minted-token"}""");

            requests++;
            request.Method.Should().Be(HttpMethod.Post);
            request.RequestUri.AbsolutePath.Should().Be($"/api/v2/mcp/operator/application/{tool}/{operation}");
            request.Headers.Authorization!.Parameter.Should().Be("minted-token");
            using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync());
            body.RootElement.GetProperty("confirm").GetBoolean().Should().BeFalse();
            var target = body.RootElement.GetProperty("request");
            target.GetProperty("tenantId").GetInt32().Should().Be(7);
            target.GetProperty("agentId").GetGuid().Should().Be(agentId);
            target.EnumerateObject().Should().HaveCount(2);
            return Json(HttpStatusCode.OK, response);
        }, output);

        code.Should().Be(CliExitCodes.Success);
        requests.Should().Be(1);
        output.ToString().Should().Contain(expectedOutput);
    }

    [Theory]
    [InlineData("start", "Windows", "Spooler", "Start", false)]
    [InlineData("stop", "LinuxSystemd", "sshd.service", "Stop", false)]
    [InlineData("restart", "LinuxSystemd", "sshd.service", "Restart", false)]
    [InlineData("restart", "Windows", "Spooler", "Restart", true)]
    public async Task ServiceActions_Send_Exact_Selection_And_Stable_Operation_Id(
        string command, string platform, string service, string action, bool bodySelection)
    {
        var agentId = Guid.NewGuid();
        var operationId = Guid.NewGuid();
        var output = new StringWriter();
        string[] selection = bodySelection
            ? ["--body", JsonSerializer.Serialize(new { operationId, serviceName = service, platform, reason = "Investigating alert" })]
            : ["--service-name", service, "--platform", platform, "--operation-id", operationId.ToString("D"), "--reason", "Investigating alert"];

        var code = await RunCliAsync([
            "services", command, "--tenant-id", "7", "--agent-id", agentId.ToString("D"),
            .. selection, "--confirm"
        ], async request =>
        {
            if (request.RequestUri!.Host == "auth.example")
                return Json(HttpStatusCode.OK, """{"access_token":"minted-token"}""");

            request.RequestUri.AbsolutePath.Should().Be("/api/v2/mcp/operator/application/netratel_services/control");
            using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync());
            body.RootElement.GetProperty("confirm").GetBoolean().Should().BeTrue();
            var target = body.RootElement.GetProperty("request");
            target.GetProperty("agentId").GetGuid().Should().Be(agentId);
            var data = target.GetProperty("data");
            data.GetProperty("operationId").GetGuid().Should().Be(operationId);
            data.GetProperty("serviceName").GetString().Should().Be(service);
            data.GetProperty("platform").GetString().Should().Be(platform);
            data.GetProperty("action").GetString().Should().Be(action);
            data.GetProperty("reason").GetString().Should().Be("Investigating alert");
            return Json(HttpStatusCode.Accepted, """{"status":"Queued"}""");
        }, output);

        code.Should().Be(CliExitCodes.Success);
        output.ToString().Should().Contain("Queued");
    }

    [Fact]
    public async Task MonitoringSaveGroup_Reads_Typed_File_And_Requests_Authorized_Review_By_Default()
    {
        var groupId = Guid.NewGuid();
        var agentId = Guid.NewGuid();
        var bodyPath = Path.GetTempFileName();
        var output = new StringWriter();
        try
        {
            await File.WriteAllTextAsync(bodyPath, JsonSerializer.Serialize(new
            {
                group = new { tenantId = 7, groupId, revision = 2, name = "Production Linux", agentIds = new[] { agentId } },
                expectedConfigurationRevision = 17,
                reason = "Scope monitoring to selected clients"
            }));

            var code = await RunCliAsync([
                "monitoring", "save-group", "--tenant-id", "7", "--group-id", groupId.ToString("D"),
                "--body-file", bodyPath
            ], async request =>
            {
                if (request.RequestUri!.Host == "auth.example")
                    return Json(HttpStatusCode.OK, """{"access_token":"minted-token"}""");

                request.RequestUri.AbsolutePath.Should().Be("/api/v2/mcp/operator/application/netratel_monitoring/save_group");
                using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync());
                body.RootElement.GetProperty("confirm").GetBoolean().Should().BeFalse();
                var target = body.RootElement.GetProperty("request");
                target.GetProperty("groupId").GetGuid().Should().Be(groupId);
                var data = target.GetProperty("data");
                data.GetProperty("expectedConfigurationRevision").GetUInt64().Should().Be(17);
                data.GetProperty("group").GetProperty("agentIds")[0].GetGuid().Should().Be(agentId);
                return Json(HttpStatusCode.OK, """{"status":"review_required","requiredPermission":"monitoring.manage"}""");
            }, output);

            code.Should().Be(CliExitCodes.Success);
            output.ToString().Should().Contain("review_required");
        }
        finally
        {
            File.Delete(bodyPath);
        }
    }

    [Theory]
    [InlineData("acknowledge-offline", "acknowledge_offline", false)]
    [InlineData("clear-offline", "clear_offline", true)]
    public async Task OfflineMonitoringActions_Use_The_Tenant_Rule_Without_A_Fabricated_Client(string command, string operation, bool confirmed)
    {
        var ruleId = Guid.NewGuid();
        var occurrenceId = Guid.NewGuid();
        var code = await RunCliAsync([
            "monitoring", command, "--tenant-id", "7", "--rule-id", ruleId.ToString("D"),
            "--body", JsonSerializer.Serialize(new { occurrenceId, reason = "Reviewed offline alert", expectedConfigurationRevision = 17, expectedOperatorRevision = 3 }),
            .. confirmed ? new[] { "--confirm" } : []
        ], async request =>
        {
            if (request.RequestUri!.Host == "auth.example")
                return Json(HttpStatusCode.OK, """{"access_token":"minted-token"}""");

            request.RequestUri.AbsolutePath.Should().Be($"/api/v2/mcp/operator/application/netratel_monitoring/{operation}");
            using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync());
            body.RootElement.GetProperty("confirm").GetBoolean().Should().Be(confirmed);
            var target = body.RootElement.GetProperty("request");
            target.EnumerateObject().Select(property => property.Name).Should().BeEquivalentTo("tenantId", "ruleId", "data");
            target.GetProperty("ruleId").GetGuid().Should().Be(ruleId);
            target.GetProperty("data").GetProperty("occurrenceId").GetGuid().Should().Be(occurrenceId);
            target.GetProperty("data").GetProperty("expectedOperatorRevision").GetUInt64().Should().Be(3);
            return Json(HttpStatusCode.OK, "{}");
        });

        code.Should().Be(CliExitCodes.Success);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FlowPublish_Preserves_Revision_And_Explicit_Confirmation(bool confirmed)
    {
        var flowId = Guid.NewGuid();
        var code = await RunCliAsync([
            "flows", "publish", "--tenant-id", "7", "--flow-id", flowId.ToString("D"),
            "--body", """{"expectedRevision":9}""", .. confirmed ? new[] { "--confirm" } : []
        ], async request =>
        {
            if (request.RequestUri!.Host == "auth.example")
                return Json(HttpStatusCode.OK, """{"access_token":"minted-token"}""");

            request.RequestUri.AbsolutePath.Should().Be("/api/v2/mcp/operator/application/netratel_flows/publish");
            using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync());
            body.RootElement.GetProperty("confirm").GetBoolean().Should().Be(confirmed);
            var target = body.RootElement.GetProperty("request");
            target.GetProperty("flowId").GetGuid().Should().Be(flowId);
            target.GetProperty("data").GetProperty("expectedRevision").GetInt64().Should().Be(9);
            return Json(HttpStatusCode.OK, "{}");
        });

        code.Should().Be(CliExitCodes.Success);
    }

    [Fact]
    public async Task ServiceAction_Rejects_Conflicting_Body_Action_Before_Authentication_Or_Dispatch()
    {
        var calls = 0;
        var errors = new StringWriter();
        var code = await RunCliAsync([
            "services", "start", "--tenant-id", "7", "--agent-id", Guid.NewGuid().ToString("D"),
            "--body", JsonSerializer.Serialize(new
            {
                operationId = Guid.NewGuid(), serviceName = "sshd.service", platform = "LinuxSystemd", action = "Stop"
            }), "--confirm"
        ], _ =>
        {
            calls++;
            return Task.FromResult(Json(HttpStatusCode.OK, "{}"));
        }, errors: errors);

        code.Should().Be(CliExitCodes.ValidationError);
        calls.Should().Be(0);
        errors.ToString().Should().Contain("body action must match");
    }

    [Fact]
    public async Task ManagedOperations_Preserve_Permission_Denial_Without_Retry()
    {
        var calls = 0;
        var errors = new StringWriter();
        var code = await RunCliAsync(["monitoring", "configuration", "--tenant-id", "7"], request =>
        {
            if (request.RequestUri!.Host == "auth.example")
                return Task.FromResult(Json(HttpStatusCode.OK, """{"access_token":"minted-token"}"""));

            calls++;
            return Task.FromResult(Json(HttpStatusCode.Forbidden, """{"code":"permission_denied"}"""));
        }, errors: errors);

        code.Should().Be(CliExitCodes.AuthError);
        calls.Should().Be(1);
        errors.ToString().Should().Contain("403");
    }

    [Fact]
    public async Task AiTranscriptRead_Preserves_The_Exact_Int64_Sequence()
    {
        var investigationId = Guid.NewGuid();
        var code = await RunCliAsync([
            "ai", "get", "--tenant-id", "7", "--investigation-id", investigationId.ToString("D"),
            "--after", "9007199254740993"
        ], async request =>
        {
            if (request.RequestUri!.Host == "auth.example")
                return Json(HttpStatusCode.OK, """{"access_token":"minted-token"}""");

            request.RequestUri.AbsolutePath.Should().Be("/api/v2/mcp/operator/application/netratel_ai/get");
            using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync());
            var target = body.RootElement.GetProperty("request");
            target.GetProperty("investigationId").GetGuid().Should().Be(investigationId);
            target.GetProperty("after").GetInt64().Should().Be(9007199254740993L);
            return Json(HttpStatusCode.OK, """{"events":[]}""");
        });

        code.Should().Be(CliExitCodes.Success);
    }

    [Theory]
    [InlineData("series")]
    [InlineData("events")]
    public async Task Monitoring_Does_Not_Offer_A_Search_Argument_That_The_Server_Ignores(string operation)
    {
        var calls = 0;
        var code = await RunCliAsync(["monitoring", operation, "--tenant-id", "7", "--search", "linux"], _ =>
        {
            calls++;
            return Task.FromResult(Json(HttpStatusCode.OK, "{}"));
        });
        code.Should().Be(CliExitCodes.ValidationError);
        calls.Should().Be(0);
    }

    [Fact]
    public async Task AiList_Rejects_Offsets_Outside_The_Store_Bound_Before_Authentication()
    {
        var calls = 0;
        var code = await RunCliAsync(["ai", "list", "--tenant-id", "7", "--skip", "100001"], _ =>
        {
            calls++;
            return Task.FromResult(Json(HttpStatusCode.OK, "{}"));
        });
        code.Should().Be(CliExitCodes.ValidationError);
        calls.Should().Be(0);
    }

    [Fact]
    public async Task Monitoring_Client_Search_Is_Forwarded_Alongside_Its_Page_Cursor()
    {
        var code = await RunCliAsync([
            "monitoring", "clients", "--tenant-id", "7", "--search", "linux edge", "--limit", "25", "--cursor", "next-page"
        ], async request =>
        {
            if (request.RequestUri!.Host == "auth.example")
                return Json(HttpStatusCode.OK, """{"access_token":"minted-token"}""");
            using var document = JsonDocument.Parse(await request.Content!.ReadAsStringAsync());
            var target = document.RootElement.GetProperty("request");
            target.GetProperty("search").GetString().Should().Be("linux edge");
            target.GetProperty("cursor").GetString().Should().Be("next-page");
            target.GetProperty("limit").GetInt32().Should().Be(25);
            return Json(HttpStatusCode.OK, "{}");
        });
        code.Should().Be(CliExitCodes.Success);
    }

    [Fact]
    public async Task AiApprovalResponse_Preserves_The_Exact_Call_And_Selected_Option()
    {
        var investigationId = Guid.NewGuid();
        var code = await RunCliAsync([
            "ai", "respond", "--tenant-id", "7", "--investigation-id", investigationId.ToString("D"),
            "--call-id", "call:repair/one", "--body", """{"selectedKey":"deny"}""", "--confirm"
        ], async request =>
        {
            if (request.RequestUri!.Host == "auth.example")
                return Json(HttpStatusCode.OK, """{"access_token":"minted-token"}""");

            request.RequestUri.AbsolutePath.Should().Be("/api/v2/mcp/operator/application/netratel_ai/respond");
            using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync());
            body.RootElement.GetProperty("confirm").GetBoolean().Should().BeTrue();
            var target = body.RootElement.GetProperty("request");
            target.GetProperty("callId").GetString().Should().Be("call:repair/one");
            target.GetProperty("data").GetProperty("selectedKey").GetString().Should().Be("deny");
            return Json(HttpStatusCode.OK, "{}");
        });

        code.Should().Be(CliExitCodes.Success);
    }

    [Fact]
    public void FilesV2Command_Exposes_Only_The_Bounded_Owned_Read_Artifact_And_PreviewConfirmation_Surface()
    {
        var root = NetRatelCli.BuildRoot(new CliRuntime());
        var files = root.Children.OfType<System.CommandLine.Command>().Single(command => command.Name == "files-v2");

        files.Children.OfType<System.CommandLine.Command>().Select(command => command.Name).Should().BeEquivalentTo(
            [
                "browse", "stat", "read",
                "preview-collect-artifact", "confirm-collect-artifact", "artifact-status", "download-artifact",
                "preview-cleanup-artifact", "confirm-cleanup-artifact",
                "preview-write-text", "confirm-write-text", "preview-upload", "confirm-upload",
                "preview-create-directory", "confirm-create-directory", "preview-delete", "confirm-delete",
                "preview-copy", "confirm-copy", "preview-move", "confirm-move"
            ]);
    }

    [Fact]
    public async Task FilesV2Browse_ForwardsTheUnchangedContinuationAndPageSize()
    {
        var agentId = Guid.NewGuid();
        var code = await RunCliAsync([
            "files-v2", "browse", "--tenant-id", "7", "--agent-id", agentId.ToString("D"),
            "--path", "/var/log", "--page-size", "20", "--cursor", "opaque-browse-cursor"
        ], request =>
        {
            if (request.RequestUri!.Host == "auth.example")
                return Task.FromResult(Json(HttpStatusCode.OK, """{"access_token":"minted-token"}"""));
            request.Method.Should().Be(HttpMethod.Get);
            request.RequestUri.PathAndQuery.Should().Be($"/api/v2/mcp/operator/agents/7/{agentId:D}/files/browse?path=%2Fvar%2Flog&pageSize=20&cursor=opaque-browse-cursor");
            return Task.FromResult(Json(HttpStatusCode.OK, """{"entries":[],"truncated":false,"nextCursor":null}"""));
        });
        code.Should().Be(CliExitCodes.Success);
    }

    [Fact]
    public async Task FilesV2PreviewWriteText_Uses_The_Exact_Targeted_Route_Without_Printing_Content()
    {
        var agentId = Guid.Parse("11111111-2222-3333-4444-555555555555");
        const string content = "replace secret file value";
        string? posted = null;
        var output = new StringWriter();

        var code = await RunCliAsync([
            "files-v2", "preview-write-text",
            "--tenant-id", "7",
            "--agent-id", agentId.ToString("D"),
            "--path", "C:\\netratel\\review.txt",
            "--text", content
        ], async request =>
        {
            if (request.RequestUri!.Host == "auth.example")
                return Json(HttpStatusCode.OK, """{"access_token":"minted-token"}""");

            request.Method.Should().Be(HttpMethod.Post);
            request.RequestUri.ToString().Should().Be($"https://api.example/api/v2/mcp/operator/agents/7/{agentId:D}/files/write-text/preview");
            posted = await request.Content!.ReadAsStringAsync();
            return Json(HttpStatusCode.OK, """{"planToken":"opaque-plan","idempotencyKey":"opaque-key","payloadSha256":"abc"}""");
        }, output);

        code.Should().Be(CliExitCodes.Success);
        using var body = JsonDocument.Parse(posted!);
        body.RootElement.GetProperty("path").GetString().Should().Be("C:\\netratel\\review.txt");
        body.RootElement.GetProperty("text").GetString().Should().Be(content);
        output.ToString().Should().NotContain(content);
    }

    [Fact]
    public async Task FilesV2ConfirmCopy_Requires_Confirmation_Before_Acquiring_A_Token_Or_Calling_The_Api()
    {
        var calls = 0;
        var output = new StringWriter();

        var code = await NetRatelCli.RunAsync([
            "files-v2", "confirm-copy",
            "--tenant-id", "7",
            "--agent-id", "11111111-2222-3333-4444-555555555555",
            "--source-path", "C:\\netratel\\review.txt",
            "--destination-path", "C:\\netratel\\published.txt",
            "--plan-token", "1niCnzRgqsyDqbqxq4hoYMfGMrmadawRXxEewjFSTko",
            "--idempotency-key", "M79he2GLdw5Xti4pOm8Dvo2MyYp8TtxFCIWfdceS3m0"
        ], new CliRuntime(() =>
        {
            calls++;
            throw new InvalidOperationException("The unconfirmed file mutation must not call the API.");
        })
        { Out = output, Error = new StringWriter() });

        code.Should().Be(CliExitCodes.Success);
        calls.Should().Be(0);
        output.ToString().Should().Contain("confirmationRequired");
    }

    [Fact]
    public async Task FilesV2ConfirmCopy_Uses_The_Exact_Route_And_Confirmation_Body()
    {
        var agentId = Guid.Parse("11111111-2222-3333-4444-555555555555");
        string? posted = null;
        const string plan = "1niCnzRgqsyDqbqxq4hoYMfGMrmadawRXxEewjFSTko";
        const string key = "M79he2GLdw5Xti4pOm8Dvo2MyYp8TtxFCIWfdceS3m0";

        var code = await RunCliAsync([
            "files-v2", "confirm-copy",
            "--tenant-id", "7",
            "--agent-id", agentId.ToString("D"),
            "--source-path", "C:\\netratel\\review.txt",
            "--destination-path", "C:\\netratel\\published.txt",
            "--plan-token", plan,
            "--idempotency-key", key,
            "--confirm"
        ], async request =>
        {
            if (request.RequestUri!.Host == "auth.example")
                return Json(HttpStatusCode.OK, """{"access_token":"minted-token"}""");

            request.Method.Should().Be(HttpMethod.Post);
            request.RequestUri.ToString().Should().Be($"https://api.example/api/v2/mcp/operator/agents/7/{agentId:D}/files/copy/confirm");
            posted = await request.Content!.ReadAsStringAsync();
            return Json(HttpStatusCode.OK, """{"replayed":false}""");
        });

        code.Should().Be(CliExitCodes.Success);
        using var body = JsonDocument.Parse(posted!);
        body.RootElement.GetProperty("sourcePath").GetString().Should().Be("C:\\netratel\\review.txt");
        body.RootElement.GetProperty("destinationPath").GetString().Should().Be("C:\\netratel\\published.txt");
        body.RootElement.GetProperty("planToken").GetString().Should().Be(plan);
        body.RootElement.GetProperty("idempotencyKey").GetString().Should().Be(key);
    }

    [Fact]
    public async Task TasksV2PreviewCommand_Uses_Exact_Owned_Endpoint_Without_Leaking_Command_Output()
    {
        var agentId = Guid.Parse("11111111-2222-3333-4444-555555555555");
        string? posted = null;
        var output = new StringWriter();

        var code = await RunCliAsync([
            "tasks-v2", "preview-create-command",
            "--tenant-id", "7",
            "--agent-id", agentId.ToString("D"),
            "--shell", "bash",
            "--command", "printf sensitive-task-value",
            "--working-directory", "/var/tmp/netratel",
            "--timeout-seconds", "30",
            "--maximum-output-bytes", "4096"
        ], async request =>
        {
            if (request.RequestUri!.Host == "auth.example")
                return Json(HttpStatusCode.OK, """{"access_token":"minted-token"}""");

            request.Method.Should().Be(HttpMethod.Post);
            request.RequestUri.ToString().Should().Be($"https://api.example/api/v2/mcp/operator/agents/7/{agentId:D}/tasks/preview/create_command");
            posted = await request.Content!.ReadAsStringAsync();
            return Json(HttpStatusCode.OK, """{"planToken":"opaque-plan","idempotencyKey":"opaque-key","commandSummary":"sha256:abc"}""");
        }, output);

        code.Should().Be(CliExitCodes.Success);
        using var body = JsonDocument.Parse(posted!);
        body.RootElement.GetProperty("command").GetProperty("command").GetString().Should().Be("printf sensitive-task-value");
        output.ToString().Should().NotContain("sensitive-task-value");
    }

    [Fact]
    public void RequestsV2Command_Exposes_Only_The_Owned_Preview_Confirmation_And_Result_Lifecycle()
    {
        var root = NetRatelCli.BuildRoot(new CliRuntime());
        var requests = root.Children.OfType<System.CommandLine.Command>().Single(command => command.Name == "requests-v2");

        requests.Children.OfType<System.CommandLine.Command>().Select(command => command.Name).Should().BeEquivalentTo(
            ["list", "get", "preview-create", "create", "preview-update", "update", "preview-claim", "claim", "preview-complete", "complete", "preview-fail", "fail", "preview-cancel", "cancel"]);
    }

    [Fact]
    public async Task RequestsV2PreviewCreate_Uses_Exact_Owned_Endpoint()
    {
        var agentId = Guid.Parse("11111111-2222-3333-4444-555555555555");
        string? posted = null;
        var code = await RunCliAsync([
            "requests-v2", "preview-create",
            "--tenant-id", "7",
            "--agent-id", agentId.ToString("D"),
            "--job-id", "42",
            "--summary", "Apply reviewed configuration"
        ], async request =>
        {
            if (request.RequestUri!.Host == "auth.example")
                return Json(HttpStatusCode.OK, """{"access_token":"minted-token"}""");

            request.Method.Should().Be(HttpMethod.Post);
            request.RequestUri.ToString().Should().Be($"https://api.example/api/v2/mcp/operator/agents/7/{agentId:D}/requests/preview/create");
            posted = await request.Content!.ReadAsStringAsync();
            return Json(HttpStatusCode.OK, """{"planToken":"opaque-plan","idempotencyKey":"opaque-key"}""");
        });

        code.Should().Be(CliExitCodes.Success);
        using var body = JsonDocument.Parse(posted!);
        body.RootElement.GetProperty("jobId").GetInt64().Should().Be(42);
        body.RootElement.GetProperty("summary").GetString().Should().Be("Apply reviewed configuration");
    }

    [Fact]
    public void TenantsCommand_Exposes_Only_SourceBacked_Reads()
    {
        var root = NetRatelCli.BuildRoot(new CliRuntime());
        var tenants = root.Children.OfType<System.CommandLine.Command>().Single(command => command.Name == "tenants");

        tenants.Children.OfType<System.CommandLine.Command>().Select(command => command.Name).Should().BeEquivalentTo(
            ["list", "get"]);
    }

    [Fact]
    public void TenantsV2Command_Exposes_The_ControlPlane_Preview_And_Confirmation_Lifecycle()
    {
        var root = NetRatelCli.BuildRoot(new CliRuntime());
        var tenants = root.Children.OfType<System.CommandLine.Command>().Single(command => command.Name == "tenants-v2");

        tenants.Children.OfType<System.CommandLine.Command>().Select(command => command.Name).Should().BeEquivalentTo(
            ["list", "get", "preview-create", "create", "preview-update", "update", "preview-delete", "delete"]);
    }

    [Fact]
    public async Task TenantsV2PreviewUpdate_Uses_Exact_ControlPlane_Endpoint()
    {
        string? posted = null;
        var code = await RunCliAsync([
            "tenants-v2", "preview-update",
            "--tenant-id", "7",
            "--expected-version", "3",
            "--name", "Camelot",
            "--domain", "camelot.example",
            "--auto-update", "true"
        ], async request =>
        {
            if (request.RequestUri!.Host == "auth.example")
                return Json(HttpStatusCode.OK, """{"access_token":"minted-token"}""");

            request.Method.Should().Be(HttpMethod.Post);
            request.RequestUri.ToString().Should().Be("https://api.example/api/v2/mcp/operator/tenants/preview/update");
            posted = await request.Content!.ReadAsStringAsync();
            return Json(HttpStatusCode.OK, """{"planToken":"opaque-plan","idempotencyKey":"opaque-key"}""");
        });

        code.Should().Be(CliExitCodes.Success);
        using var body = JsonDocument.Parse(posted!);
        body.RootElement.GetProperty("tenantId").GetInt32().Should().Be(7);
        body.RootElement.GetProperty("expectedVersion").GetInt64().Should().Be(3);
        body.RootElement.GetProperty("autoUpdate").GetBoolean().Should().BeTrue();
        body.RootElement.TryGetProperty("agentId", out _).Should().BeFalse();
    }

    [Fact]
    public void OnboardingV2Command_Exposes_TenantScoped_Metadata_And_PreviewConfirmation_Lifecycle()
    {
        var root = NetRatelCli.BuildRoot(new CliRuntime());
        var onboarding = root.Children.OfType<System.CommandLine.Command>().Single(command => command.Name == "onboarding-v2");

        onboarding.Children.OfType<System.CommandLine.Command>().Select(command => command.Name).Should().BeEquivalentTo(
            ["collateral", "download", "list", "get", "preview-create", "create", "preview-revoke", "revoke"]);
    }

    [Theory]
    [InlineData("linux-x64")]
    [InlineData("linux-musl-x64")]
    public async Task OnboardingV2ConfirmCreate_Uses_TenantOnly_Production_Endpoint(string runtime)
    {
        string? posted = null;
        var code = await RunCliAsync([
            "onboarding-v2", "create",
            "--tenant-id", "7",
            "--runtime", runtime,
            "--valid-for-minutes", "5",
            "--max-uses", "1",
            "--plan-token", "1niCnzRgqsyDqbqxq4hoYMfGMrmadawRXxEewjFSTko",
            "--idempotency-key", "M79he2GLdw5Xti4pOm8Dvo2MyYp8TtxFCIWfdceS3m0",
            "--confirm"
        ], async request =>
        {
            if (request.RequestUri!.Host == "auth.example")
                return Json(HttpStatusCode.OK, """{"access_token":"minted-token"}""");

            request.Method.Should().Be(HttpMethod.Post);
            request.RequestUri.ToString().Should().Be("https://api.example/api/v2/mcp/operator/tenants/7/onboarding/confirm/create-enrollment");
            posted = await request.Content!.ReadAsStringAsync();
            return Json(HttpStatusCode.OK, """{"enrollmentCode":"immediate-only-code"}""");
        });

        code.Should().Be(CliExitCodes.Success);
        using var body = JsonDocument.Parse(posted!);
        body.RootElement.GetProperty("runtime").GetString().Should().Be(runtime);
        body.RootElement.GetProperty("maxUses").GetInt32().Should().Be(1);
        body.RootElement.TryGetProperty("agentId", out _).Should().BeFalse();
    }

    [Fact]
    public async Task AuthConfigure_WritesConfig_And_RedactsSecret()
    {
        var temp = Directory.CreateTempSubdirectory("netratel-cli-test-");
        var path = Path.Combine(temp.FullName, "cli.json");
        var output = new StringWriter();
        var errors = new StringWriter();

        var code = await NetRatelCli.RunAsync([
            "--config", path,
            "--api-base-url", "https://api.example",
            "--token-url", "https://auth.example/token",
            "--client-id", "client",
            "--username", "agent",
            "--app-password", "secret",
            "auth", "configure"
        ], new CliRuntime { Out = output, Error = errors });

        code.Should().Be(CliExitCodes.Success);
        File.ReadAllText(path).Should().Contain("secret");

        output.GetStringBuilder().Clear();
        code = await NetRatelCli.RunAsync(["--config", path, "config", "show"], new CliRuntime { Out = output, Error = errors });

        code.Should().Be(CliExitCodes.Success);
        output.ToString().Should().Contain("\"oidcAppPassword\":\"***\"");
        output.ToString().Should().NotContain("secret");
    }

    [Fact]
    public async Task AuthToken_MintsClientCredentialsToken_WithoutPersistingToken()
    {
        async Task<HttpResponseMessage> Responder(HttpRequestMessage request)
        {
            request.RequestUri!.ToString().Should().Be("https://auth.example/token");
            var body = await request.Content!.ReadAsStringAsync();
            body.Should().Contain("grant_type=client_credentials");
            body.Should().Contain("client_id=client");
            body.Should().Contain("client_secret=secret");
            body.Should().Contain("username=agent");
            body.Should().Contain("password=secret");
            return Json(HttpStatusCode.OK, """{"access_token":"minted-token"}""");
        }
        var output = new StringWriter();

        var code = await NetRatelCli.RunAsync([
            "--api-base-url", "https://api.example",
            "--token-url", "https://auth.example/token",
            "--client-id", "client",
            "--username", "agent",
            "--app-password", "secret",
            "auth", "token"
        ], new CliRuntime(() => new RecordingHandler(Responder)) { Out = output, Error = new StringWriter() });

        code.Should().Be(CliExitCodes.Success);
        output.ToString().Trim().Should().Be("minted-token");
    }

    [Fact]
    public async Task TenantsList_UsesBearerToken_And_PrintsJson()
    {
        var calls = 0;
        Task<HttpResponseMessage> Responder(HttpRequestMessage request)
        {
            calls++;
            if (calls == 1)
            {
                return Task.FromResult(Json(HttpStatusCode.OK, """{"access_token":"minted-token"}"""));
            }

            request.Method.Should().Be(HttpMethod.Get);
            request.RequestUri!.ToString().Should().Be("https://api.example/api/v1/tenants/");
            request.Headers.Authorization!.Scheme.Should().Be("Bearer");
            request.Headers.Authorization.Parameter.Should().Be("minted-token");
            return Task.FromResult(Json(HttpStatusCode.OK, """[{"tenantId":1,"name":"Example Organization"}]"""));
        }
        var output = new StringWriter();

        var code = await NetRatelCli.RunAsync([
            "--api-base-url", "https://api.example",
            "--token-url", "https://auth.example/token",
            "--client-id", "client",
            "--username", "agent",
            "--app-password", "secret",
            "tenants", "list"
        ], new CliRuntime(() => new RecordingHandler(Responder)) { Out = output, Error = new StringWriter() });

        code.Should().Be(CliExitCodes.Success);
        output.ToString().Trim().Should().Be("""[{"tenantId":1,"name":"Example Organization"}]""");
    }

    [Fact]
    public async Task Health_UsesOneBearerTokenForEveryProtectedProbe()
    {
        var protectedPaths = new List<string>();

        var code = await RunCliAsync(["health"], request =>
        {
            if (request.RequestUri!.Host == "auth.example")
            {
                return Task.FromResult(Json(HttpStatusCode.OK, """{"access_token":"minted-token"}"""));
            }

            request.Headers.Authorization!.Scheme.Should().Be("Bearer");
            request.Headers.Authorization.Parameter.Should().Be("minted-token");
            protectedPaths.Add(request.RequestUri.AbsolutePath);
            return Task.FromResult(Json(HttpStatusCode.OK, """{"status":"ready"}"""));
        });

        code.Should().Be(CliExitCodes.Success);
        protectedPaths.Should().Equal("/health/live", "/health/ready", "/api/v1/auth/ai-agent/status");
    }

    [Fact]
    public async Task Raw_Rejects_NonOperatorPaths()
    {
        var errors = new StringWriter();

        var code = await NetRatelCli.RunAsync([
            "--api-base-url", "https://api.example",
            "--token-url", "https://auth.example/token",
            "--client-id", "client",
            "--username", "agent",
            "--app-password", "secret",
            "raw", "get", "--path", "/internal/health"
        ], new CliRuntime { Out = new StringWriter(), Error = errors });

        code.Should().Be(CliExitCodes.ValidationError);
        errors.ToString().Should().Contain("operator allow-list");
    }

    [Fact]
    public void TerminalCommand_Exposes_SimpleAgentCommands()
    {
        var root = NetRatelCli.BuildRoot(new CliRuntime());
        var terminal = root.Children.OfType<System.CommandLine.Command>().Single(c => c.Name == "terminal");
        var commandNames = terminal.Children.OfType<System.CommandLine.Command>().Select(c => c.Name).ToArray();

        commandNames.Should().Contain(["listhosts", "command"]);
    }

    [Fact]
    public void CommandsCommand_Exposes_Preview_Confirmation_And_Owned_Lifecycle_Operations()
    {
        var root = NetRatelCli.BuildRoot(new CliRuntime());
        var commands = root.Children.OfType<System.CommandLine.Command>().Single(command => command.Name == "commands");

        commands.Children.OfType<System.CommandLine.Command>().Select(command => command.Name)
            .Should().BeEquivalentTo(["availability", "preview", "execute", "get", "cancel"]);
    }

    [Fact]
    public async Task CommandsPreview_Uses_Exact_V2_Targeted_Route_Without_Leaking_The_Command_To_Output()
    {
        var agentId = Guid.Parse("11111111-2222-3333-4444-555555555555");
        string? posted = null;
        var output = new StringWriter();

        var code = await RunCliAsync([
            "commands", "preview",
            "--tenant-id", "7",
            "--agent-id", agentId.ToString("D"),
            "--shell", "bash",
            "--command", "printf secret-value",
            "--working-directory", "/var/tmp/netratel"
        ], async request =>
        {
            if (request.RequestUri!.Host == "auth.example")
                return Json(HttpStatusCode.OK, """{"access_token":"minted-token"}""");

            request.Method.Should().Be(HttpMethod.Post);
            request.RequestUri.ToString().Should().Be($"https://api.example/api/v2/mcp/operator/agents/7/{agentId:D}/commands/preview");
            posted = await request.Content!.ReadAsStringAsync();
            return Json(HttpStatusCode.OK, """{"planToken":"opaque-plan","idempotencyKey":"opaque-key","commandSummary":"sha256:abc; utf8_bytes:18"}""");
        }, output);

        code.Should().Be(CliExitCodes.Success);
        using var body = JsonDocument.Parse(posted!);
        body.RootElement.GetProperty("command").GetString().Should().Be("printf secret-value");
        output.ToString().Should().NotContain("secret-value");
        output.ToString().Should().Contain("commandSummary");
    }

    [Fact]
    public async Task CommandsExecute_WithoutConfirmation_Does_Not_Mint_A_Token_Or_Call_The_API()
    {
        var calls = 0;
        var output = new StringWriter();

        var code = await NetRatelCli.RunAsync([
            "commands", "execute",
            "--tenant-id", "7",
            "--agent-id", "11111111-2222-3333-4444-555555555555",
            "--shell", "bash",
            "--command", "hostname",
            "--working-directory", "/var/tmp/netratel",
            "--plan-token", "opaque-plan",
            "--idempotency-key", "opaque-key"
        ], new CliRuntime(() =>
        {
            calls++;
            throw new InvalidOperationException("The unconfirmed command must not call the API.");
        })
        { Out = output, Error = new StringWriter() });

        code.Should().Be(CliExitCodes.Success);
        calls.Should().Be(0);
        output.ToString().Should().Contain("confirmationRequired");
    }

    [Fact]
    public void TerminalV2Command_Exposes_Only_The_PolicyBounded_Owned_Session_Contract()
    {
        var root = NetRatelCli.BuildRoot(new CliRuntime());
        var terminal = root.Children.OfType<System.CommandLine.Command>().Single(command => command.Name == "terminal-v2");

        terminal.Children.OfType<System.CommandLine.Command>().Select(command => command.Name)
            .Should().BeEquivalentTo(["availability", "preview-open", "open", "get", "diagnostics", "input", "stream-window", "resize", "close"]);
    }

    [Fact]
    public async Task TerminalV2Preview_Uses_Exact_Production_Endpoint()
    {
        var agentId = Guid.Parse("11111111-2222-3333-4444-555555555555");
        string? posted = null;

        var code = await RunCliAsync([
            "terminal-v2", "preview-open",
            "--tenant-id", "7",
            "--agent-id", agentId.ToString("D"),
            "--shell", "bash",
            "--working-directory", "/var/tmp/netratel",
            "--columns", "120",
            "--rows", "40"
        ], async request =>
        {
            if (request.RequestUri!.Host == "auth.example")
                return Json(HttpStatusCode.OK, """{"access_token":"minted-token"}""");

            request.Method.Should().Be(HttpMethod.Post);
            request.RequestUri.ToString().Should().Be($"https://api.example/api/v2/mcp/operator/agents/7/{agentId:D}/terminal/sessions/preview");
            posted = await request.Content!.ReadAsStringAsync();
            return Json(HttpStatusCode.OK, """{"planToken":"opaque-plan","idempotencyKey":"opaque-key"}""");
        });

        code.Should().Be(CliExitCodes.Success);
        using var body = JsonDocument.Parse(posted!);
        body.RootElement.GetProperty("shell").GetString().Should().Be("bash");
        body.RootElement.GetProperty("columns").GetInt32().Should().Be(120);
        body.RootElement.GetProperty("rows").GetInt32().Should().Be(40);
    }

    [Fact]
    public void ClientsCommand_Exposes_Bounded_Development_Observability_Commands()
    {
        var root = NetRatelCli.BuildRoot(new CliRuntime());
        var clients = root.Children.OfType<System.CommandLine.Command>().Single(command => command.Name == "clients");

        clients.Children.OfType<System.CommandLine.Command>().Select(command => command.Name)
            .Should().Contain(["telemetry-target", "telemetry-window", "client-logs"]);

        var clientLogs = clients.Children.OfType<System.CommandLine.Command>().Single(command => command.Name == "client-logs");
        clientLogs.Children.OfType<System.CommandLine.Command>().Select(command => command.Name)
            .Should().BeEquivalentTo(["sources", "history", "tail", "resync"]);
    }

    [Fact]
    public async Task ClientLogsHistory_Uses_The_TargetGated_Bounded_Route()
    {
        var agentId = Guid.Parse("11111111-2222-3333-4444-555555555555");

        var code = await RunCliAsync([
            "clients", "client-logs", "history",
            "--tenant-id", "7",
            "--agent-id", agentId.ToString("D"),
            "--source-id", "client-log",
            "--cursor", "before:2",
            "--page-size", "2",
            "--severity", "Information",
            "--prefix", "Gateway",
            "--category", "Gateway",
            "--text", "MCP-QA"
        ], request =>
        {
            if (request.RequestUri!.Host == "auth.example")
            {
                return Task.FromResult(Json(HttpStatusCode.OK, """{"access_token":"minted-token"}"""));
            }

            request.Method.Should().Be(HttpMethod.Get);
            request.RequestUri.ToString().Should().Be($"https://api.example/api/v2/development/mcp/agents/7/{agentId:D}/logs/history?sourceId=client-log&cursor=before%3A2&pageSize=2&severity=Information&prefix=Gateway&category=Gateway&text=MCP-QA");
            return Task.FromResult(Json(HttpStatusCode.OK, """{"records":[],"hasMore":false}"""));
        });

        code.Should().Be(CliExitCodes.Success);
    }

    [Fact]
    public async Task ClientLogsTail_And_TelemetryWindow_Use_Bounded_TargetGated_Routes()
    {
        var agentId = Guid.Parse("11111111-2222-3333-4444-555555555555");
        var requestUris = new List<string>();
        var tokenRequests = 0;

        Task<HttpResponseMessage> Responder(HttpRequestMessage request)
        {
            if (request.RequestUri!.Host == "auth.example")
            {
                tokenRequests++;
                return Task.FromResult(Json(HttpStatusCode.OK, """{"access_token":"minted-token"}"""));
            }

            requestUris.Add(request.RequestUri.ToString());
            return Task.FromResult(Json(HttpStatusCode.OK, """{"records":[],"samples":[]}"""));
        }

        var tailCode = await RunCliAsync([
            "clients", "client-logs", "tail",
            "--tenant-id", "7",
            "--agent-id", agentId.ToString("D"),
            "--source-id", "client-log",
            "--window-seconds", "10",
            "--max-records", "10"
        ], Responder);
        var telemetryCode = await RunCliAsync([
            "clients", "telemetry-window",
            "--tenant-id", "7",
            "--agent-id", agentId.ToString("D"),
            "--window-seconds", "10",
            "--max-samples", "10"
        ], Responder);

        tailCode.Should().Be(CliExitCodes.Success);
        telemetryCode.Should().Be(CliExitCodes.Success);
        tokenRequests.Should().Be(2);
        requestUris.Should().Contain($"https://api.example/api/v2/development/mcp/agents/7/{agentId:D}/logs/tail?sourceId=client-log&windowSeconds=10&maxRecords=10");
        requestUris.Should().Contain($"https://api.example/api/v2/development/mcp/agents/7/{agentId:D}/telemetry/stream-window?windowSeconds=10&maxSamples=10");
    }

    [Fact]
    public async Task ClientLogsResync_RequiresConfirmation_AndUsesTheTargetGatedPostRoute()
    {
        var agentId = Guid.Parse("11111111-2222-3333-4444-555555555555");
        var calls = 0;

        var unconfirmed = await RunCliAsync([
            "clients", "client-logs", "resync",
            "--tenant-id", "7",
            "--agent-id", agentId.ToString("D"),
            "--source-id", "client-log"
        ], _ =>
        {
            calls++;
            throw new InvalidOperationException("The unconfirmed resync must not call the API.");
        });

        unconfirmed.Should().Be(CliExitCodes.ValidationError);
        calls.Should().Be(0);

        var confirmed = await RunCliAsync([
            "clients", "client-logs", "resync",
            "--tenant-id", "7",
            "--agent-id", agentId.ToString("D"),
            "--source-id", "client-log",
            "--confirm"
        ], async request =>
        {
            if (request.RequestUri!.Host == "auth.example")
            {
                return Json(HttpStatusCode.OK, """{"access_token":"minted-token"}""");
            }

            request.Method.Should().Be(HttpMethod.Post);
            request.RequestUri.ToString().Should().Be($"https://api.example/api/v2/development/mcp/agents/7/{agentId:D}/logs/resync");
            (await request.Content!.ReadAsStringAsync()).Should().Be("""{"sourceId":"client-log"}""");
            return Json(HttpStatusCode.OK, """{"resyncCompleted":true,"resyncRequired":false}""");
        });

        confirmed.Should().Be(CliExitCodes.Success);
    }

    [Fact]
    public void SystemCommand_Exposes_OnlySupportedVersionEndpoint()
    {
        var root = NetRatelCli.BuildRoot(new CliRuntime());
        var system = root.Children.OfType<System.CommandLine.Command>().Single(c => c.Name == "system");

        system.Children.OfType<System.CommandLine.Command>().Select(c => c.Name).Should().Equal("version");
    }

    [Fact]
    public void Job_run_command_omits_the_legacy_cleanup_alias_without_an_api_route()
    {
        var root = NetRatelCli.BuildRoot(new CliRuntime());
        var jobRuns = root.Children.OfType<System.CommandLine.Command>().Single(c => c.Name == "job-runs");

        jobRuns.Children.OfType<System.CommandLine.Command>().Select(c => c.Name)
            .Should().NotContain("cleanup-cancelled-tasks");
    }

    [Fact]
    public async Task TerminalStdin_Posts_Data_Field()
    {
        string? posted = null;
        var calls = 0;
        async Task<HttpResponseMessage> Responder(HttpRequestMessage request)
        {
            calls++;
            if (calls == 1)
            {
                return Json(HttpStatusCode.OK, """{"access_token":"minted-token"}""");
            }

            request.Method.Should().Be(HttpMethod.Post);
            request.RequestUri!.ToString().Should().Be("https://api.example/api/v1/terminal/session-1/stdin");
            posted = await request.Content!.ReadAsStringAsync();
            return Json(HttpStatusCode.Accepted, """{"message":"Input queued."}""");
        }

        var code = await RunCliAsync([
            "terminal", "stdin", "session-1", "--input", "uptime\n"
        ], Responder);

        code.Should().Be(CliExitCodes.Success);
        posted.Should().Be("""{"data":"uptime\n"}""");
    }

    [Fact]
    public async Task TerminalListHosts_Filters_And_Prints_HostSummary()
    {
        var output = new StringWriter();

        var code = await RunCliAsync([
            "terminal", "listhosts", "--online-only", "--search", "example"
        ], request =>
        {
            if (request.RequestUri!.Host == "auth.example")
            {
                return Task.FromResult(Json(HttpStatusCode.OK, """{"access_token":"minted-token"}"""));
            }

            request.RequestUri!.ToString().Should().Be("https://api.example/api/v1/clients/");
            return Task.FromResult(Json(HttpStatusCode.OK, ClientsJson()));
        }, output);

        code.Should().Be(CliExitCodes.Success);
        output.ToString().Should().Contain("example-host-01");
        output.ToString().Should().Contain("powershell");
        output.ToString().Should().NotContain("OFFLINE01");
    }

    [Fact]
    public async Task TerminalCommand_Resolves_Host_And_Submits_ExecShellCommand()
    {
        string? posted = null;
        var output = new StringWriter();

        var code = await RunCliAsync([
            "terminal", "command", "dir C:\\", "example-host-01", "--no-wait"
        ], async request =>
        {
            if (request.RequestUri!.Host == "auth.example")
            {
                return Json(HttpStatusCode.OK, """{"access_token":"minted-token"}""");
            }

            if (request.Method == HttpMethod.Get)
            {
                request.RequestUri.ToString().Should().Be("https://api.example/api/v1/clients/");
                return Json(HttpStatusCode.OK, ClientsJson());
            }

            request.Method.Should().Be(HttpMethod.Post);
            request.RequestUri.ToString().Should().Be("https://api.example/api/v1/client-tasks/");
            posted = await request.Content!.ReadAsStringAsync();
            return Json(HttpStatusCode.Created, """{"id":42,"requestId":"req-1","clientIdentity":"abcdef1234567890","status":"Pending","taskType":"exec-shell-cmd"}""");
        }, output);

        code.Should().Be(CliExitCodes.Success);
        using var doc = JsonDocument.Parse(posted!);
        doc.RootElement.GetProperty("clientIdentity").GetString().Should().Be("abcdef1234567890");
        doc.RootElement.GetProperty("taskType").GetString().Should().Be("exec-shell-cmd");
        doc.RootElement.GetProperty("shellCommand").GetProperty("command").GetString().Should().Be("dir C:\\");
        doc.RootElement.GetProperty("shellCommand").GetProperty("preferred").GetInt32().Should().Be(2);
        output.ToString().Should().Contain("\"requestId\":\"req-1\"");
    }

    [Fact]
    public async Task TerminalCommand_Ambiguous_Host_Does_Not_Submit()
    {
        var postCount = 0;
        var errors = new StringWriter();

        var code = await RunCliAsync([
            "terminal", "command", "hostname", "example"
        ], request =>
        {
            if (request.RequestUri!.Host == "auth.example")
            {
                return Task.FromResult(Json(HttpStatusCode.OK, """{"access_token":"minted-token"}"""));
            }

            if (request.Method == HttpMethod.Post)
            {
                postCount++;
            }

            return Task.FromResult(Json(HttpStatusCode.OK, ClientsJson(includeSecondExample: true)));
        }, errors: errors);

        code.Should().Be(CliExitCodes.ValidationError);
        postCount.Should().Be(0);
        errors.ToString().Should().Contain("ambiguous");
    }

    [Fact]
    public async Task TerminalCommand_Offline_Host_Does_Not_Submit()
    {
        var postCount = 0;
        var errors = new StringWriter();

        var code = await RunCliAsync([
            "terminal", "command", "hostname", "OFFLINE01"
        ], request =>
        {
            if (request.RequestUri!.Host == "auth.example")
            {
                return Task.FromResult(Json(HttpStatusCode.OK, """{"access_token":"minted-token"}"""));
            }

            if (request.Method == HttpMethod.Post)
            {
                postCount++;
            }

            return Task.FromResult(Json(HttpStatusCode.OK, ClientsJson()));
        }, errors: errors);

        code.Should().Be(CliExitCodes.ValidationError);
        postCount.Should().Be(0);
        errors.ToString().Should().Contain("offline");
    }

    [Fact]
    public async Task TerminalCommand_Waits_And_Prints_Task_Output()
    {
        var output = new StringWriter();

        var code = await RunCliAsync([
            "terminal", "command", "hostname", "example-host-01", "--poll-seconds", "1"
        ], request =>
        {
            if (request.RequestUri!.Host == "auth.example")
            {
                return Task.FromResult(Json(HttpStatusCode.OK, """{"access_token":"minted-token"}"""));
            }

            var uri = request.RequestUri.ToString();
            if (request.Method == HttpMethod.Get && uri == "https://api.example/api/v1/clients/")
            {
                return Task.FromResult(Json(HttpStatusCode.OK, ClientsJson()));
            }

            if (request.Method == HttpMethod.Post)
            {
                return Task.FromResult(Json(HttpStatusCode.Created, """{"id":42,"requestId":"req-1","clientIdentity":"abcdef1234567890","status":"Pending"}"""));
            }

            if (uri == "https://api.example/api/v2/tasks?requestId=req-1")
            {
                return Task.FromResult(Json(HttpStatusCode.OK, """[{"id":42,"requestId":"req-1","clientIdentity":"abcdef1234567890","status":"Completed","exitCode":0}]"""));
            }

            if (uri == "https://api.example/api/v2/tasks/logs?requestId=req-1&sinceId=0&stream=all")
            {
                return Task.FromResult(Json(HttpStatusCode.OK, """[{"id":1,"requestId":"req-1","clientIdentity":"abcdef1234567890","stream":"stdout","message":"example-host-01\n","seq":1}]"""));
            }

            return Task.FromResult(Json(HttpStatusCode.NotFound, "{}"));
        }, output);

        code.Should().Be(CliExitCodes.Success);
        output.ToString().Should().Contain("\"status\":\"Completed\"");
        output.ToString().Should().Contain("example-host-01");
        output.ToString().Should().Contain("\"exitCode\":0");
    }

    [Fact]
    public async Task TasksList_WithoutRequestId_UsesRecentEndpoint_AndPrintsSummary()
    {
        var output = new StringWriter();

        var code = await RunCliAsync([
            "tasks", "list", "--limit", "10", "--task-type", "exec-shell-cmd"
        ], request =>
        {
            if (request.RequestUri!.Host == "auth.example")
            {
                return Task.FromResult(Json(HttpStatusCode.OK, """{"access_token":"minted-token"}"""));
            }

            request.RequestUri.ToString().Should().Be("https://api.example/api/v2/tasks/recent?limit=10&taskType=exec-shell-cmd");
            return Task.FromResult(Json(HttpStatusCode.OK, TasksJson()));
        }, output);

        code.Should().Be(CliExitCodes.Success);
        output.ToString().Should().Contain("\"target\":\"example-host-01\"");
        output.ToString().Should().Contain("\"preview\"");
    }

    [Fact]
    public async Task TasksList_WithRequestId_UsesRequestEndpoint()
    {
        var output = new StringWriter();

        var code = await RunCliAsync([
            "tasks", "list", "--request-id", "req-1"
        ], request =>
        {
            if (request.RequestUri!.Host == "auth.example")
            {
                return Task.FromResult(Json(HttpStatusCode.OK, """{"access_token":"minted-token"}"""));
            }

            request.RequestUri.ToString().Should().Be("https://api.example/api/v2/tasks?requestId=req-1");
            return Task.FromResult(Json(HttpStatusCode.OK, TasksJson()));
        }, output);

        code.Should().Be(CliExitCodes.Success);
        output.ToString().Should().Contain("\"requestId\":\"req-1\"");
    }

    [Fact]
    public async Task TerminalCommand_ReturnsPartialSuccess_WhenResultLookupFails()
    {
        var output = new StringWriter();

        var code = await RunCliAsync([
            "terminal", "command", "hostname", "example-host-01", "--poll-seconds", "1"
        ], request =>
        {
            if (request.RequestUri!.Host == "auth.example")
            {
                return Task.FromResult(Json(HttpStatusCode.OK, """{"access_token":"minted-token"}"""));
            }

            var uri = request.RequestUri.ToString();
            if (request.Method == HttpMethod.Get && uri == "https://api.example/api/v1/clients/")
            {
                return Task.FromResult(Json(HttpStatusCode.OK, ClientsJson()));
            }

            if (request.Method == HttpMethod.Post)
            {
                return Task.FromResult(Json(HttpStatusCode.Created, """{"id":42,"requestId":"req-1","clientIdentity":"abcdef1234567890","status":"Pending"}"""));
            }

            if (uri == "https://api.example/api/v2/tasks?requestId=req-1" ||
                uri == "https://api.example/api/v2/tasks/logs?requestId=req-1&sinceId=0&stream=all")
            {
                return Task.FromResult(Json(HttpStatusCode.BadRequest, "lookup failed"));
            }

            return Task.FromResult(Json(HttpStatusCode.NotFound, "{}"));
        }, output);

        code.Should().Be(CliExitCodes.Success);
        output.ToString().Should().Contain("\"submitted\":true");
        output.ToString().Should().Contain("\"requestId\":\"req-1\"");
        output.ToString().Should().Contain("\"resultLookupError\"");
    }

    [Fact]
    public async Task TerminalCommand_Uses_V2_Task_Reads_After_Submission()
    {
        var output = new StringWriter();

        var code = await RunCliAsync([
            "terminal", "command", "hostname", "example-host-01", "--poll-seconds", "1"
        ], request =>
        {
            if (request.RequestUri!.Host == "auth.example")
            {
                return Task.FromResult(Json(HttpStatusCode.OK, """{"access_token":"minted-token"}"""));
            }

            var uri = request.RequestUri.ToString();
            if (request.Method == HttpMethod.Get && uri == "https://api.example/api/v1/clients/")
            {
                return Task.FromResult(Json(HttpStatusCode.OK, ClientsJson()));
            }

            if (request.Method == HttpMethod.Post)
            {
                return Task.FromResult(Json(HttpStatusCode.Created, """{"id":42,"requestId":"req-1","clientIdentity":"abcdef1234567890","status":"Pending"}"""));
            }

            if (uri == "https://api.example/api/v2/tasks?requestId=req-1")
            {
                return Task.FromResult(Json(HttpStatusCode.OK, TasksJson()));
            }

            if (uri == "https://api.example/api/v2/tasks/logs?requestId=req-1&sinceId=0&stream=all")
            {
                return Task.FromResult(Json(HttpStatusCode.OK, """[{"id":1,"requestId":"req-1","clientIdentity":"abcdef1234567890","stream":"stdout","message":"example-host-01\n","seq":1}]"""));
            }

            return Task.FromResult(Json(HttpStatusCode.NotFound, "{}"));
        }, output);

        code.Should().Be(CliExitCodes.Success);
        output.ToString().Should().Contain("\"status\":\"Completed\"");
        output.ToString().Should().Contain("example-host-01");
    }

    [Fact]
    public async Task TasksResult_Combines_Status_And_Output()
    {
        var output = new StringWriter();

        var code = await RunCliAsync([
            "tasks", "result", "req-1"
        ], request =>
        {
            if (request.RequestUri!.Host == "auth.example")
            {
                return Task.FromResult(Json(HttpStatusCode.OK, """{"access_token":"minted-token"}"""));
            }

            var uri = request.RequestUri.ToString();
            if (uri == "https://api.example/api/v2/tasks?requestId=req-1")
            {
                return Task.FromResult(Json(HttpStatusCode.OK, TasksJson()));
            }

            if (uri == "https://api.example/api/v2/tasks/logs?requestId=req-1&sinceId=0&stream=all")
            {
                return Task.FromResult(Json(HttpStatusCode.OK, """[{"id":1,"requestId":"req-1","clientIdentity":"abcdef1234567890","stream":"stdout","message":"example-host-01\n","seq":1}]"""));
            }

            return Task.FromResult(Json(HttpStatusCode.NotFound, "{}"));
        }, output);

        code.Should().Be(CliExitCodes.Success);
        output.ToString().Should().Contain("\"requestId\":\"req-1\"");
        output.ToString().Should().Contain("\"stdout\":\"example-host-01\\n\"");
    }

    [Fact]
    public async Task ClientsTelemetry_UsesTheSourceBackedRoute()
    {
        var output = new StringWriter();

        var code = await RunCliAsync([
            "clients", "telemetry", "client-1"
        ], request =>
        {
            if (request.RequestUri!.Host == "auth.example")
            {
                return Task.FromResult(Json(HttpStatusCode.OK, """{"access_token":"minted-token"}"""));
            }

            request.RequestUri.ToString().Should().Be("https://api.example/api/v1/clients/client-1/telemetry");
            return Task.FromResult(Json(HttpStatusCode.OK, """{"clientIdentity":"client-1","cpuPercent":7}"""));
        }, output);

        code.Should().Be(CliExitCodes.Success);
        output.ToString().Should().Contain("client-1").And.Contain("cpuPercent");
    }

    [Fact]
    public async Task ClientsTelemetryTarget_UsesTheDevelopmentTargetRoute()
    {
        var output = new StringWriter();
        var agentId = Guid.Parse("35ba3a1d-8665-499d-a8a6-42fa07e9a633");

        var code = await RunCliAsync([
            "clients", "telemetry-target", "--tenant-id", "7", "--agent-id", agentId.ToString("D")
        ], request =>
        {
            if (request.RequestUri!.Host == "auth.example")
            {
                return Task.FromResult(Json(HttpStatusCode.OK, """{"access_token":"minted-token"}"""));
            }

            request.RequestUri.ToString().Should().Be($"https://api.example/api/v2/development/mcp/agents/7/{agentId:D}/telemetry/snapshot");
            return Task.FromResult(Json(HttpStatusCode.OK, """{"cpuPercent":7}"""));
        }, output);

        code.Should().Be(CliExitCodes.Success);
        output.ToString().Should().Contain("cpuPercent");
    }

    [Fact]
    public async Task ClientsUpdateAttempts_UsesTheSourceBackedBoundedRoute()
    {
        var output = new StringWriter();
        var agentId = Guid.Parse("35ba3a1d-8665-499d-a8a6-42fa07e9a633");

        var code = await RunCliAsync([
            "clients", "update-attempts", "--client-identity", agentId.ToString("D"), "--release-id", "3", "--status", "Accepted"
        ], request =>
        {
            if (request.RequestUri!.Host == "auth.example")
            {
                return Task.FromResult(Json(HttpStatusCode.OK, """{"access_token":"minted-token"}"""));
            }

            request.RequestUri.ToString().Should().Be($"https://api.example/api/v1/client-updates/attempts?clientIdentity={agentId:D}&releaseId=3&status=Accepted");
            return Task.FromResult(Json(HttpStatusCode.OK, """[{"state":"Accepted"}]"""));
        }, output);

        code.Should().Be(CliExitCodes.Success);
        output.ToString().Should().Contain("Accepted");
    }

    [Fact]
    public async Task JobsList_PrintsAgentSummary()
    {
        var output = new StringWriter();

        var code = await RunCliAsync([
            "jobs", "list", "--search", "Inventory"
        ], request =>
        {
            if (request.RequestUri!.Host == "auth.example")
            {
                return Task.FromResult(Json(HttpStatusCode.OK, """{"access_token":"minted-token"}"""));
            }

            request.RequestUri.ToString().Should().Be("https://api.example/api/v1/jobs/?search=Inventory");
            return Task.FromResult(Json(HttpStatusCode.OK, """
                [{"id":7,"name":"Inventory","folderPath":"/ops","tenantId":4098,"clientIdentity":"abcdef1234567890","content":"very large script body","description":"Collect workstation inventory"}]
                """));
        }, output);

        code.Should().Be(CliExitCodes.Success);
        output.ToString().Should().Contain("\"name\":\"Inventory\"");
        output.ToString().Should().Contain("\"folder\":\"/ops\"");
        output.ToString().Should().NotContain("very large script body");
    }

    [Fact]
    public async Task LogsSearch_PrintsAgentSummary_FromEntriesEnvelope()
    {
        var output = new StringWriter();

        var code = await RunCliAsync([
            "logs", "search", "--limit", "1"
        ], request =>
        {
            if (request.RequestUri!.Host == "auth.example")
            {
                return Task.FromResult(Json(HttpStatusCode.OK, """{"access_token":"minted-token"}"""));
            }

            request.RequestUri.ToString().Should().Be("https://api.example/api/v1/ops/ai-agent/logs?limit=1");
            return Task.FromResult(Json(HttpStatusCode.OK, """
                {"nextSince":123,"entries":[{"sequence":122,"level":"Info","timestamp":"2026-06-22T05:21:00Z","correlationId":"corr-1","message":"A long but useful message for the agent"}]}
                """));
        }, output);

        code.Should().Be(CliExitCodes.Success);
        output.ToString().Should().Contain("\"nextSince\":\"123\"");
        output.ToString().Should().Contain("\"message\":\"A long but useful message for the agent\"");
    }

    private static HttpResponseMessage Json(HttpStatusCode status, string body)
        => new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    private static Task<int> RunCliAsync(
        string[] args,
        Func<HttpRequestMessage, Task<HttpResponseMessage>> responder,
        StringWriter? output = null,
        StringWriter? errors = null,
        TextReader? input = null)
        => NetRatelCli.RunAsync([
            "--api-base-url", "https://api.example",
            "--token-url", "https://auth.example/token",
            "--client-id", "client",
            "--username", "agent",
            "--app-password", "secret",
            .. args
        ], new CliRuntime(() => new RecordingHandler(responder)) { Out = output ?? new StringWriter(), Error = errors ?? new StringWriter(), In = input ?? Console.In });

    private static string ClientsJson(bool includeSecondExample = false)
        => includeSecondExample
            ? """
              [
                {"clientIdentity":"abcdef1234567890","shortId":"abcdef12","displayName":"example-host-01","clientName":"Example Agent","hostName":"example-host-01","online":true,"enabled":true,"availableShells":["powershell","cmd"],"detectedOs":"Windows","effectiveTerminalTransport":"ApiWebSocket","terminalTunnelConnected":true,"lastHeartbeat":"2026-06-22T10:00:00Z"},
                {"clientIdentity":"1111111122222222","shortId":"11111111","displayName":"example-app-01","clientName":"Example App","hostName":"example-app-01","online":true,"enabled":true,"availableShells":["powershell"],"detectedOs":"Windows"}
              ]
              """
            : """
              [
                {"clientIdentity":"abcdef1234567890","shortId":"abcdef12","displayName":"example-host-01","clientName":"Example Agent","hostName":"example-host-01","online":true,"enabled":true,"availableShells":["powershell","cmd"],"detectedOs":"Windows","effectiveTerminalTransport":"ApiWebSocket","terminalTunnelConnected":true,"lastHeartbeat":"2026-06-22T10:00:00Z"},
                {"clientIdentity":"9999999900000000","shortId":"99999999","displayName":"OFFLINE01","clientName":"Offline Agent","hostName":"OFFLINE01","online":false,"enabled":true,"availableShells":["bash"],"detectedOs":"Linux"}
              ]
              """;

    private static string NoisyClientsJson()
        => """
           [
             {"clientIdentity":"abcdef1234567890","shortId":"abcdef12","displayName":"example-host-01","clientName":"Example Agent","hostName":"example-host-01","online":true,"enabled":true,"availableShells":["powershell","cmd"],"detectedOs":"Windows","environment":"Development","tenantName":"Example Organization","agentVersion":"1.2.3","lastHeartbeat":"2026-06-22T10:00:00Z","logs":["large-noisy-log-entry"]}
           ]
           """;

    private static string TasksJson()
        => """
           [
             {"id":42,"requestId":"req-1","clientIdentity":"abcdef1234567890","clientHostName":"example-host-01","clientDisplayName":"example-host-01","taskType":"exec-shell-cmd","status":"Completed","returnData":"{\"stdout\":[\"example-host-01\\n\"],\"stderr\":[]}","exitCode":0,"created":"2026-06-22T05:21:00Z","completedAt":"2026-06-22T05:21:01Z","environment":"Development"}
           ]
           """;

    private sealed class RecordingHandler(Func<HttpRequestMessage, Task<HttpResponseMessage>> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => responder(request);
    }
}
