using AwesomeAssertions;
using NetRatel.Application.Operations;
using NetRatel.Mcp.Core;
using NetRatel.Shared.Operations;
using Xunit;

namespace NetRatel.Tests.Infrastructure;

public sealed class McpOperatorOperationCatalogTests
{
    [Fact]
    public void Every_transport_catalog_operation_has_one_policy_family_and_access_classification()
    {
        McpOperatorOperationCatalog.Operations
            .Select(entry => (entry.ToolName, entry.OperationName))
            .Should().OnlyHaveUniqueItems();

        foreach (var access in McpOperationAccessCatalog.Operations)
        {
            var operation = McpOperatorOperationCatalog.Find(access.ToolName, access.OperationName);
            operation.Should().NotBeNull($"{access.ToolName}/{access.OperationName} is a checked-in MCP operation");
            operation!.OperationFamily.Should().NotBe(McpOperatorOperationFamily.None);
            operation.RequiredScope.Should().Be(access.RequiredScope);
            operation.MinimumRole.Should().Be(access.MinimumRole);
            if (ManagedOperationCatalog.Find(access.ToolName, access.OperationName) is { } managed)
            {
                var transport = NetRatelMcpCatalog.Tools.Single(tool => tool.Name == managed.Tool)
                    .Operations.Single(entry => entry.Name == managed.Operation);
                transport.RequiresConfirmation.Should().Be(managed.Mutation);
                (operation.ConfirmationClass != McpOperatorConfirmationClass.None).Should().Be(managed.Mutation);
                operation.RequiresIdempotency.Should().Be(managed.DurableConfirmation);
                transport.RequiresIdempotency.Should().Be(operation.RequiresIdempotency);
            }
            else if (operation.ConfirmationClass != McpOperatorConfirmationClass.None)
                operation.RequiresIdempotency.Should().BeTrue();
        }

        McpOperatorOperationCatalog.Operations
            .Where(operation => operation.ToolName == "netratel_terminal" && operation.OperationName is "send_input" or "resize" or "close")
            .Should().OnlyContain(operation => operation.RequiresIdempotency && operation.ConfirmationClass == McpOperatorConfirmationClass.None);
    }

    [Fact]
    public void Canonical_source_and_job_schemas_bind_scope_and_confirmation_without_agent_context()
    {
        var tools = NetRatelMcpToolDefinitions.CreateForHttp("prod");
        var shared = RequestSchema("netratel_scripts", "shared_update");
        shared.TryGetProperty("tenantId", out _).Should().BeFalse();
        shared.TryGetProperty("agentId", out _).Should().BeFalse();
        shared.TryGetProperty("planToken", out _).Should().BeTrue();
        shared.TryGetProperty("idempotencyKey", out _).Should().BeTrue();
        var job = RequestSchema("netratel_jobs", "definition_update_description");
        job.TryGetProperty("tenantId", out _).Should().BeTrue();
        job.TryGetProperty("agentId", out _).Should().BeFalse();

        System.Text.Json.JsonElement RequestSchema(string tool, string operation) => tools.Single(definition => definition.ProtocolTool.Name == tool)
            .ProtocolTool.InputSchema.GetProperty("oneOf").EnumerateArray().Single(item =>
                item.GetProperty("properties").GetProperty("operation").GetProperty("const").GetString() == operation)
            .GetProperty("properties").GetProperty("request").GetProperty("properties");
    }

    [Fact]
    public void Owner_direct_access_is_an_administrator_mutation_with_exact_confirmation_schema()
    {
        var access = McpOperationAccessCatalog.Find("netratel_access", "owner_apply")!;
        access.RequiredScope.Should().Be(McpOperationAccessScope.Admin);
        access.MinimumRole.Should().Be(McpOperationMinimumRole.Administrator);
        McpLocalOperationAuthorizationCatalog.RequiredPermission("netratel_access", "owner_apply").Should().Be("mcp.policy.admin");
        var operation = NetRatelMcpCatalog.FindOperation("netratel_access", "owner_apply")!;
        operation.Safety.Should().Be(NetRatelMcpOperationSafety.OperatorMutation);
        operation.RequiresIdempotency.Should().BeTrue();
        var schema = NetRatelMcpToolDefinitions.CreateForHttp("prod")
            .Single(definition => definition.ProtocolTool.Name == "netratel_access").ProtocolTool.InputSchema;
        var alternative = schema.GetProperty("oneOf").EnumerateArray().Single(item =>
            item.GetProperty("properties").GetProperty("operation").GetProperty("const").GetString() == "owner_apply");
        var request = alternative.GetProperty("properties").GetProperty("request");
        request.GetProperty("properties").GetProperty("confirm").GetProperty("const").GetBoolean().Should().BeTrue();
        var required = request.GetProperty("required").EnumerateArray().Select(item => item.GetString()).ToArray();
        required.Should().Contain("requestId");
        required.Should().Contain("proposalHash");
        required.Should().Contain("confirm");
    }

    [Theory]
    [InlineData("netratel_services", "control", McpOperatorConfirmationClass.RemoteExecution)]
    [InlineData("netratel_ai", "send", McpOperatorConfirmationClass.RemoteExecution)]
    [InlineData("netratel_ai", "respond", McpOperatorConfirmationClass.RemoteExecution)]
    [InlineData("netratel_ai", "reconcile", McpOperatorConfirmationClass.RemoteExecution)]
    [InlineData("netratel_ai", "pair", McpOperatorConfirmationClass.CredentialIssuance)]
    [InlineData("netratel_monitoring", "delete_rule", McpOperatorConfirmationClass.Destructive)]
    [InlineData("netratel_monitoring", "delete_group", McpOperatorConfirmationClass.Destructive)]
    [InlineData("netratel_monitoring", "delete_silence", McpOperatorConfirmationClass.Destructive)]
    [InlineData("netratel_monitoring", "save_group", McpOperatorConfirmationClass.StandardMutation)]
    [InlineData("netratel_flows", "save_draft", McpOperatorConfirmationClass.StandardMutation)]
    [InlineData("netratel_services", "inventory", McpOperatorConfirmationClass.None)]
    public void Managed_risk_classification_preserves_execution_credential_and_destructive_policy_gates(
        string tool, string operation, McpOperatorConfirmationClass expected)
    {
        McpOperatorOperationCatalog.Find(tool, operation)!.ConfirmationClass.Should().Be(expected);
    }

    [Theory]
    [InlineData("netratel_services", "control", "operationId")]
    [InlineData("netratel_ai", "create", "requestId")]
    [InlineData("netratel_ai", "send", "messageId")]
    [InlineData("netratel_monitoring", "save_group", "expectedConfigurationRevision")]
    [InlineData("netratel_flows", "save_draft", "expectedRevision")]
    public void Managed_schemas_require_the_typed_business_identity_or_revision(
        string tool, string operation, string property)
    {
        var schema = NetRatelMcpToolDefinitions.CreateForHttp("prod")
            .Single(definition => definition.ProtocolTool.Name == tool).ProtocolTool.InputSchema;
        var alternative = schema.GetProperty("oneOf").EnumerateArray().Single(item =>
            item.GetProperty("properties").GetProperty("operation").GetProperty("const").GetString() == operation);
        var request = alternative.GetProperty("properties").GetProperty("request");
        var data = request.GetProperty("properties").GetProperty("data");
        data.GetProperty("required").EnumerateArray().Select(item => item.GetString()).Should().Contain(property);
        request.GetProperty("additionalProperties").GetBoolean().Should().BeFalse();
        request.GetProperty("properties").TryGetProperty("idempotencyKey", out _).Should().BeFalse();
    }

    [Fact]
    public void V2_role_gated_scopes_accept_only_the_documented_role_bundles()
    {
        McpOperationRoleRequirements.IsSatisfied(McpOperationAccessScope.Observe, Set("Observer")).Should().BeTrue();
        McpOperationRoleRequirements.IsSatisfied(McpOperationAccessScope.Files, Set("Operator")).Should().BeTrue();
        McpOperationRoleRequirements.IsSatisfied(McpOperationAccessScope.Execute, Set("AutomationOperator")).Should().BeTrue();
        McpOperationRoleRequirements.IsSatisfied(McpOperationAccessScope.Admin, Set("PolicyAdministrator")).Should().BeTrue();
    }

    [Fact]
    public void V2_role_gated_scopes_reject_a_role_from_a_different_bundle()
    {
        McpOperationRoleRequirements.IsSatisfied(McpOperationAccessScope.Observe, Set("OnboardingOperator")).Should().BeFalse();
        McpOperationRoleRequirements.IsSatisfied(McpOperationAccessScope.Files, Set("OnboardingOperator")).Should().BeFalse();
        McpOperationRoleRequirements.IsSatisfied(McpOperationAccessScope.Execute, Set("Operator")).Should().BeFalse();
        McpOperationRoleRequirements.IsSatisfied(McpOperationAccessScope.Admin, Set("AutomationOperator")).Should().BeFalse();
    }

    [Theory]
    [InlineData(0)]
    [InlineData(17)]
    public void All_access_contains_every_supported_operation_and_canonical_policy_administration(int tenant)
    {
        var permissions = McpOperationAccessCatalog.Operations.SelectMany(op =>
            new[] { McpLocalOperationAuthorizationCatalog.RequiredPermission(op.ToolName, op.OperationName) }
                .Concat(McpLocalOperationAuthorizationCatalog.AdditionalPermissions(op.ToolName, op.OperationName)))
            .OfType<string>().Distinct().ToArray();
        var supported = McpIntegrationPolicyCatalog.Supported(tenant, permissions);
        var operations = McpIntegrationPolicyCatalog.WithCanonicalPolicyOperations(supported.Select(op => op.ToolName + "/" + op.OperationName));
        foreach (var access in McpOperationAccessCatalog.Operations)
        {
            var model = McpOperationTargetCatalog.Find(access.ToolName, access.OperationName)?.Model;
            if (model is null || McpLocalOperationAuthorizationCatalog.RequiredPermission(access.ToolName, access.OperationName) is null) continue;
            var included = tenant == 0
                ? model is McpOperationTargetModel.NoBusinessTarget or McpOperationTargetModel.OptionalTenant or McpOperationTargetModel.PolicySelector or McpOperationTargetModel.PolicyReference
                : model != McpOperationTargetModel.NoBusinessTarget || access.ToolName == "netratel_search" && access.OperationName == "clients";
            operations.Contains(access.ToolName + "/" + access.OperationName).Should().Be(included, access.ToolName + "/" + access.OperationName);
        }
        operations.Should().Contain("netratel_policy/create").And.Contain("netratel_policy/replace").And.Contain("netratel_policy/revoke");
    }

    private static IReadOnlySet<string> Set(params string[] values) => new HashSet<string>(values, StringComparer.Ordinal);
}
