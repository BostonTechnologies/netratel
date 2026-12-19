extern alias WebHost;

using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.ApiExplorer;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using NetRatel.Application.Operations;
using NetRatel.API.Services.ComputerUse;
using NetRatel.Infrastructure.Identity.Authorization;
using NetRatel.Shared.Operations;
using Xunit;
using Yarp.ReverseProxy.Forwarder;
using WebEntryPoint = WebHost::NetRatel.Web.Configuration.WebGatewayOptions;

[Trait("category", "integration")]
[Collection(ApiIntegrationCollection.Name)]
public sealed class NetRatelOpenApiTaxonomyTests(ApiFactory factory)
{
    private const string ApiDocumentPath = "/openapi/v1.json";
    private static readonly string[] GroupOrder =
    [
        "Getting Started", "Identity & Access", "Tenants & Configuration",
        "Secrets & Execution Credentials", "Clients & Fleet", "Automation & Execution",
        "Remote Operations", "Monitoring & Telemetry", "Integrations & Notifications",
        "AI Assistant", "MCP & Operator Tools", "Reporting & Search", "System & Diagnostics"
    ];

    private static readonly HashSet<string> HttpMethods =
        new(["get", "put", "post", "delete", "options", "head", "patch", "trace", "connect"], StringComparer.Ordinal);

    [Fact]
    public async Task Production_document_covers_ApiExplorer_and_matches_the_Web_proxy()
    {
        using var api = factory.CreateClient();
        using var document = JsonDocument.Parse(await api.GetStringAsync(ApiDocumentPath));

        AssertTaxonomy(document.RootElement, factory.Services);
        AssertAuthorizationInventory(factory.Services, includeDevelopment: false);
        Assert.IsType<ComputerUseSessionInventory>(factory.Services.GetRequiredService<IComputerUseSessionInventory>());
        Assert.IsType<ComputerUseGateway>(factory.Services.GetRequiredService<IComputerUseGateway>());
        AssertManagedOperationInventory();
        AssertMcpOperatorOperationInventory();
        var recordedPages = File.ReadLines(Path.Combine(AppContext.BaseDirectory, "authorization-web-pages.tsv"))
            .Skip(1).Select(line => line.Split('\t', 2)[0]).ToHashSet(StringComparer.Ordinal);
        var webPages = typeof(WebEntryPoint).Assembly.GetTypes()
            .SelectMany(type => type.GetCustomAttributes(typeof(RouteAttribute), inherit: false).OfType<RouteAttribute>())
            .Select(route => route.Template).ToHashSet(StringComparer.Ordinal);
        Assert.True(recordedPages.SetEquals(webPages),
            $"Update Web page authorization inventory. Added: {string.Join(", ", webPages.Except(recordedPages))}. " +
            $"Removed: {string.Join(", ", recordedPages.Except(webPages))}.");
        Assert.DoesNotContain("Development Operator Tools", ReadTagNames(document.RootElement));
        AssertRepresentativeOperations(document.RootElement.GetProperty("paths"));
        var voiceTicket = document.RootElement.GetProperty("paths")
            .GetProperty("/api/v2/agents/{tenantId}/{agentId}/remote-support/v3/sessions/{sessionId}/control-ticket")
            .GetProperty("post");
        Assert.Equal("Remote Support", Assert.Single(voiceTicket.GetProperty("tags").EnumerateArray()).GetString());
        Assert.Contains("remote-support.attended-voice", voiceTicket.GetProperty("description").GetString());
        Assert.Contains(voiceTicket.GetProperty("parameters").EnumerateArray(), p =>
            p.GetProperty("name").GetString() == "voice" && p.GetProperty("in").GetString() == "query" &&
            (!p.TryGetProperty("required", out var required) || !required.GetBoolean()));
        var schemas = document.RootElement.GetProperty("components").GetProperty("schemas");
        var settings = schemas.GetProperty("RemoteSupportSettings").GetProperty("properties");
        Assert.True(settings.TryGetProperty("extensions", out _));
        Assert.True(settings.TryGetProperty("extensionDefaults", out _));
        Assert.True(schemas.GetProperty("UpdateRemoteSupportSettings").GetProperty("properties").TryGetProperty("extensions", out _));
        var extensions = schemas.GetProperty("RemoteSupportExtensionSettings").GetProperty("properties");
        foreach (var field in new[] { "attendedPaste", "attendedVoice", "managedDesktopPaste", "windowsPaste", "windowsMicrophone" })
            Assert.True(extensions.TryGetProperty(field, out _), field);
        var availability = schemas.GetProperty("SensorAvailabilityPoint").GetProperty("properties");
        Assert.True(availability.TryGetProperty("latestDurationMilliseconds", out _));
        Assert.True(availability.TryGetProperty("durationSampleCount", out _));
        Assert.True(availability.TryGetProperty("compressedGapCount", out _));
        var links = schemas.GetProperty("SensorAlertLink").GetProperty("properties");
        Assert.True(links.TryGetProperty("conditionId", out _));
        Assert.True(links.TryGetProperty("trackingNumber", out _));
        var targetReview = schemas.GetProperty("SensorTargetReview").GetProperty("properties");
        Assert.True(targetReview.TryGetProperty("reason", out _));
        Assert.True(targetReview.TryGetProperty("dnsResolver", out _));
        Assert.True(targetReview.TryGetProperty("policyToUpdate", out _));
        Assert.True(targetReview.TryGetProperty("dnsResolverOptions", out _));
        var review = document.RootElement.GetProperty("paths").GetProperty("/api/v2/tenants/{tenantId}/sensors/target-approval")
            .GetProperty("post");
        Assert.Contains(review.GetProperty("parameters").EnumerateArray(),
            parameter => parameter.GetProperty("name").GetString() == "privateNetworks");

        using var regenerated = JsonDocument.Parse(await api.GetStringAsync(ApiDocumentPath));
        foreach (var key in new[] { "tags", "x-tagGroups", "paths" })
            Assert.Equal(document.RootElement.GetProperty(key).GetRawText(), regenerated.RootElement.GetProperty(key).GetRawText());

        await using var webRoot = new WebApplicationFactory<WebEntryPoint>();
        await using var web = webRoot.WithWebHostBuilder(host => host.UseEnvironment(Environments.Production)
            .ConfigureTestServices(services =>
                services.AddSingleton<IForwarderHttpClientFactory>(new ApiTestTransport(factory.Server))));
        using var browser = web.CreateClient();
        AssertWebActionInventory(web.Services);
        // Both legacy spellings share a URL with ordinary anonymous login.
        // Routing must select the protected action before a provider challenge.
        using var anonymous = web.CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("https://localhost"),
            AllowAutoRedirect = false
        });
        foreach (var alias in new[] { "oidc", "azure" })
        {
            using var challenge = await anonymous.GetAsync($"/auth/{alias}?stepUp=true");
            Assert.Equal(System.Net.HttpStatusCode.Found, challenge.StatusCode);
            Assert.Equal("/login", challenge.Headers.Location?.AbsolutePath);
        }

        var scalar = await browser.GetStringAsync("/api/docs/");
        Assert.Contains("<title>NetRatel API</title>", scalar, StringComparison.Ordinal);
        Assert.Contains("api/openapi/v1.json", scalar, StringComparison.Ordinal);

        var served = JsonNode.Parse(await browser.GetStringAsync("/api/openapi/v1.json"))!.AsObject();
        var direct = JsonNode.Parse(document.RootElement.GetRawText())!.AsObject();
        // Server origins are taken from each request by the OpenAPI framework.
        direct.Remove("servers");
        served.Remove("servers");
        Assert.True(JsonNode.DeepEquals(direct, served), "The Web proxy must serve the same generated OpenAPI contract and navigation.");
    }

    [Fact]
    public async Task Development_document_classifies_fixture_operations_without_changing_Production_visibility()
    {
        await using var development = factory.WithWebHostBuilder(host => host.UseEnvironment(Environments.Development));
        using var dev = development.CreateClient();
        using var document = JsonDocument.Parse(await dev.GetStringAsync(ApiDocumentPath));
        AssertTaxonomy(document.RootElement, development.Services);
        AssertAuthorizationInventory(development.Services, includeDevelopment: true);

        using var prod = factory.CreateClient();
        using var production = JsonDocument.Parse(await prod.GetStringAsync(ApiDocumentPath));
        var productionIds = Operations(production.RootElement).Select(item => OperationId(item.Value)).ToHashSet(StringComparer.Ordinal);
        var developmentOnly = Operations(document.RootElement)
            .Where(item => !productionIds.Remove(OperationId(item.Value))).ToArray();

        Assert.Empty(productionIds);
        Assert.NotEmpty(developmentOnly);
        foreach (var item in developmentOnly)
        {
            Assert.True(
                item.Path.StartsWith("/api/v2/dev-operator-targets", StringComparison.Ordinal) ||
                item.Path.StartsWith("/api/v2/development/mcp/", StringComparison.Ordinal),
                $"Unexpected Development-only operation {item.Method} {item.Path}");
            Assert.Equal("Development Operator Tools", Assert.Single(item.Value.GetProperty("tags").EnumerateArray()).GetString());
        }

        var paths = document.RootElement.GetProperty("paths");
        foreach (var path in new[]
        {
            "/api/v2/dev-operator-targets/grants",
            "/api/v2/development/mcp/agents/{tenantId}/{agentId}/files/inline",
            "/api/v2/development/mcp/agents/{tenantId}/{agentId}/telemetry/stream-window",
            "/api/v2/development/mcp/agents/{tenantId}/{agentId}/scripts",
            "/api/v2/development/mcp/agents/{tenantId}/{agentId}/marker-jobs/{scriptId}",
            "/api/v2/development/mcp/agents/{tenantId}/{agentId}/onboarding/enrollment-codes"
        })
        {
            Assert.True(paths.TryGetProperty(path, out _), $"Development route missing from generated OpenAPI: {path}");
            Assert.False(production.RootElement.GetProperty("paths").TryGetProperty(path, out _), $"Development route leaked into Production OpenAPI: {path}");
        }
    }

    private static void AssertAuthorizationInventory(IServiceProvider services, bool includeDevelopment)
    {
        var recorded = File.ReadLines(Path.Combine(AppContext.BaseDirectory, "authorization-api-routes.tsv"))
            .Skip(1).Select(line => line.Split('\t'))
            .Where(columns => includeDevelopment || columns[0] == "Production")
            .Select(columns => (Method: columns[2], Route: columns[3], Policy: columns[5]))
            .ToHashSet();
        var actual = new HashSet<(string Method, string Route, string Policy)>();
        foreach (var endpoint in services.GetRequiredService<EndpointDataSource>().Endpoints.OfType<RouteEndpoint>())
        {
            var authorization = endpoint.Metadata.GetOrderedMetadata<IAuthorizeData>();
            var policy = endpoint.Metadata.GetMetadata<IAllowAnonymous>() is not null
                ? "AllowAnonymous. Review protocol proof or public exposure"
                : authorization.Count == 0
                    ? "Fallback policy"
                    : string.Join(", ", authorization.Select(item => item.Policy ?? "Default authenticated policy").Distinct());
            foreach (var method in endpoint.Metadata.GetMetadata<IHttpMethodMetadata>()?.HttpMethods ?? ["*"])
                actual.Add((method, endpoint.RoutePattern.RawText ?? "", policy));
        }

        Assert.True(recorded.SetEquals(actual),
            $"Authorization inventory differs from registered routes. Add or update: {string.Join(", ", actual.Except(recorded))}. " +
            $"Review or remove: {string.Join(", ", recorded.Except(actual))}.");
    }

    private static void AssertManagedOperationInventory()
    {
        var recorded = File.ReadLines(Path.Combine(AppContext.BaseDirectory, "authorization-managed-operations.tsv"))
            .Skip(1).Select(line => line.Split('\t'))
            .Select(columns => (Tool: columns[0], Operation: columns[1], Permission: columns[2], Additional: columns[3]))
            .ToHashSet();
        var actual = ManagedOperationCatalog.Operations.Select(operation =>
            (operation.Tool, operation.Operation, operation.Permission, Additional: string.Join(", ", operation.AdditionalPermissions)))
            .ToHashSet();
        Assert.True(recorded.SetEquals(actual), "Update the managed operation inventory when a tool or permission changes.");
        Assert.All(ManagedOperationCatalog.Operations, operation =>
        {
            Assert.Contains(operation.Permission, NetRatelPermissions.All);
            Assert.All(operation.AdditionalPermissions, permission => Assert.Contains(permission, NetRatelPermissions.All));
        });
    }

    private static void AssertMcpOperatorOperationInventory()
    {
        var recorded = File.ReadLines(Path.Combine(AppContext.BaseDirectory, "authorization-mcp-operator-operations.tsv")).Skip(1);
        var actual = McpOperatorOperationCatalog.Operations
            .Where(operation => ManagedOperationCatalog.Find(operation.ToolName, operation.OperationName) is null)
            .OrderBy(operation => operation.ToolName, StringComparer.Ordinal)
            .ThenBy(operation => operation.OperationName, StringComparer.Ordinal)
            .Select(operation => string.Join('\t', operation.ToolName, operation.OperationName, operation.OperationFamily,
                McpOperationAccessScopeNames.Canonical(operation.RequiredScope), operation.MinimumRole, operation.ConfirmationClass,
                operation.RequiresIdempotency));

        Assert.Equal(actual, recorded);
    }

    private static void AssertWebActionInventory(IServiceProvider services)
    {
        var recorded = File.ReadLines(Path.Combine(AppContext.BaseDirectory, "authorization-web-actions.tsv"))
            .Skip(1).Select(line => line.Split('\t'))
            .Select(columns => (Method: columns[0], Path: columns[1], Policy: columns[2], Action: columns[3]))
            .ToHashSet();
        var actual = new HashSet<(string Method, string Path, string Policy, string Action)>();
        foreach (var endpoint in services.GetRequiredService<EndpointDataSource>().Endpoints.OfType<RouteEndpoint>())
        {
            var path = "/" + endpoint.RoutePattern.RawText?.TrimStart('/');
            var action = endpoint.Metadata.GetMetadata<ControllerActionDescriptor>();
            if (action is null && path != "/login-machine-token") continue;

            var policy = endpoint.Metadata.GetMetadata<IAllowAnonymous>() is not null
                ? "AllowAnonymous"
                : string.Join(", ", endpoint.Metadata.GetOrderedMetadata<IAuthorizeData>()
                    .Select(item => item.Roles is { Length: > 0 } roles ? "Role " + roles : item.Policy ?? "Authenticated").Distinct());
            var source = action is null ? "Program" : $"{action.ControllerName}Controller.{action.ActionName}";
            foreach (var method in endpoint.Metadata.GetMetadata<IHttpMethodMetadata>()?.HttpMethods ?? ["*"])
                actual.Add((method, path, policy, source));
        }

        Assert.True(recorded.SetEquals(actual),
            $"Update the Web action inventory. Add or update: {string.Join(", ", actual.Except(recorded))}. " +
            $"Review or remove: {string.Join(", ", recorded.Except(actual))}.");
    }

    private static void AssertTaxonomy(JsonElement document, IServiceProvider services)
    {
        Assert.Equal("NetRatel API", document.GetProperty("info").GetProperty("title").GetString());
        Assert.Equal("1.0.0", document.GetProperty("info").GetProperty("version").GetString());

        var groupedTags = document.GetProperty("x-tagGroups").EnumerateArray().ToArray();
        Assert.Equal(GroupOrder, groupedTags.Select(group => group.GetProperty("name").GetString()));
        var orderedTags = new List<string>();
        foreach (var group in groupedTags)
        {
            var tags = group.GetProperty("tags").EnumerateArray().Select(tag => tag.GetString()!).ToArray();
            Assert.True(tags.Length > 0, $"Empty navigation group {group.GetProperty("name")}");
            orderedTags.AddRange(tags);
        }
        Assert.Equal(orderedTags.Count, orderedTags.Distinct(StringComparer.Ordinal).Count());
        Assert.Equal(orderedTags, ReadTagNames(document));
        foreach (var tag in document.GetProperty("tags").EnumerateArray())
            Assert.False(string.IsNullOrWhiteSpace(tag.GetProperty("description").GetString()), $"Missing description for {tag.GetProperty("name")}");

        var tagsUsed = new HashSet<string>(StringComparer.Ordinal);
        var operationIds = new HashSet<string>(StringComparer.Ordinal);
        var paths = document.GetProperty("paths").EnumerateObject().ToArray();
        Assert.Equal(paths.Select(path => path.Name).Order(StringComparer.Ordinal), paths.Select(path => path.Name));
        foreach (var path in paths)
        {
            var methods = path.Value.EnumerateObject().Where(item => HttpMethods.Contains(item.Name)).Select(item => item.Name).ToArray();
            Assert.Equal(methods.Order(StringComparer.Ordinal), methods);
        }

        var securitySchemes = document.GetProperty("components").GetProperty("securitySchemes");
        var expectedOperations = DescribeExpectedOperations(services);
        foreach (var operation in Operations(document))
        {
            var label = $"{operation.Method.ToUpperInvariant()} {operation.Path}";
            Assert.True(expectedOperations.Remove((operation.Path, operation.Method), out var expectedId), $"Unexpected OpenAPI operation {label}");
            var id = OperationId(operation.Value);
            Assert.True(operationIds.Add(id), $"{label} repeats operation ID '{id}'.");
            Assert.True(expectedId == id, $"Changed operation ID on {label}. Expected {expectedId}, found {id}.");
            tagsUsed.Add(AssertOperationDocumentation(operation.Value, orderedTags, label));
            AssertOperationSecurity(operation.Value, securitySchemes, label);
        }

        Assert.True(expectedOperations.Count == 0, $"ApiExplorer operations missing from OpenAPI: {string.Join(", ", expectedOperations.Keys)}");
        Assert.Equal(orderedTags.Order(StringComparer.Ordinal), tagsUsed.Order(StringComparer.Ordinal));
        AssertReferencesResolve(document, document);
    }

    private static Dictionary<(string Path, string Method), string> DescribeExpectedOperations(IServiceProvider services)
    {
        var explorer = services.GetRequiredService<IApiDescriptionGroupCollectionProvider>();
        var descriptions = explorer.ApiDescriptionGroups.Items.SelectMany(group => group.Items)
            .Where(item => (item.GroupName is null or "v1") && item.HttpMethod is not null);
        return descriptions.ToDictionary(
            endpoint => ("/" + Regex.Replace(endpoint.RelativePath!.Trim('/'), @"\{(\w+):[^}]+\}", "{$1}"), endpoint.HttpMethod!.ToLowerInvariant()),
            endpoint => endpoint.HttpMethod!.ToLowerInvariant() + "_" +
                Regex.Replace(endpoint.RelativePath!.ToLowerInvariant(), @"[^\p{L}\p{Nd}]", "_").Trim('_')
                    .Replace("__", "_", StringComparison.Ordinal));
    }

    private static string AssertOperationDocumentation(JsonElement value, List<string> knownTags, string label)
    {
        Assert.True(value.TryGetProperty("tags", out var tags) && tags.GetArrayLength() == 1,
            $"{label} needs exactly one canonical documentation assignment. Check for an unmapped or ambiguous route.");
        var tag = tags[0].GetString()!;
        Assert.True(knownTags.Contains(tag), $"{label} uses undeclared tag '{tag}'.");
        Assert.False(tag.Contains('/') || tag is "Other" or "Default" or "Misc", $"{label} uses a placeholder or slash-combined tag '{tag}'.");
        Assert.True(value.TryGetProperty("summary", out var summary) && !string.IsNullOrWhiteSpace(summary.GetString()),
            $"{label} needs an action-oriented summary.");
        Assert.True(value.TryGetProperty("description", out var description) && !string.IsNullOrWhiteSpace(description.GetString()),
            $"{label} needs an accurate operation description.");
        return tag;
    }

    private static void AssertOperationSecurity(JsonElement value, JsonElement securitySchemes, string label)
    {
        Assert.True(value.TryGetProperty("security", out var alternatives), $"{label} needs explicit authentication metadata.");
        foreach (var requirement in alternatives.EnumerateArray())
        {
            var scheme = Assert.Single(requirement.EnumerateObject());
            Assert.True(securitySchemes.TryGetProperty(scheme.Name, out _), $"{label} references an undeclared security scheme '{scheme.Name}'.");
        }
    }

    private static void AssertRepresentativeOperations(JsonElement paths)
    {
        foreach (var (method, path, tag) in new[]
        {
            ("get", "/health/ready", "Health"),
            ("get", "/api/v1/auth/machine-token/status", "Authentication"),
            ("put", "/api/v1/tenants/{id}", "Tenant Settings"),
            ("get", "/api/v1/tenants/{tenantId}/secret-vault/connections", "Secret Providers & Vaults"),
            ("get", "/api/v1/tenants/{tenantId}/secret-vault/execution-accounts", "Execution Accounts"),
            ("get", "/api/v1/jobruns/{id}/steps/{ordinal}/logs", "Job Runs"),
            ("get", "/api/v2/tasks/{id}/logs", "Tasks"),
            ("get", "/api/v1/requests/history", "Requests"),
            ("delete", "/api/v2/agents/{tenantId}/{agentId}/filesystem/directory", "Files"),
            ("post", "/api/v2/mcp/operator/agents/{tenantId}/{agentId}/files/delete/confirm", "Operator Remote Operations"),
            ("post", "/api/v2/gateway-terminal/{sessionId}/close", "Terminal Sessions"),
            ("post", "/api/v2/mcp/operator/agents/{tenantId}/{agentId}/terminal/sessions/{sessionId}/close", "Operator Remote Operations"),
            ("put", "/api/v2/tenants/{tenantId}/connectors/notifications/{id}", "Notification Connectors"),
            ("get", "/api/pairing/v1/directory", "System Pairing"),
            ("get", "/api/v1/tenants/{tenantId}/flows/connectors/{connectorId}/support-groups", "Flows"),
            ("put", "/api/v1/tenants/{tenantId}/flows/{flowId}/draft/incident-support-group", "Flows"),
            ("get", "/api/v1/tenants/{tenantId}/flows/incident-deliveries", "Flows"),
            ("post", "/api/v1/tenants/{tenantId}/flows/incident-deliveries/resolve", "Flows"),
            ("get", "/api/v1/ops/ai-agent/logs", "AI Agent Operations"),
            ("get", "/api/v2/tenants/{tenantId}/monitoring/metrics/settings", "Historical Metrics"),
            ("get", "/api/v1/auth/http-host/status", "MCP Access & Delegation"),
            ("get", "/api/v2/mcp/operator/auth/status", "MCP Access & Delegation"),
            ("get", "/api/v2/mcp-operator/policies", "MCP Policies"),
            ("get", "/api/v2/mcp/operator/policy/policies", "Operator Policies"),
            ("post", "/api/v2/mcp/operator/application/{tool}/{operation}", "Managed Application Operations"),
            ("get", "/api/v1/client-artifacts/{rid}/{version}/onboarding-download", "Installation & Onboarding"),
            ("get", "/api/v2/client-artifacts/{rid}/{version}/onboarding-download", "Installation & Onboarding"),
            ("head", "/clients/install/{token}.{extension}", "Installation & Onboarding")
        })
        {
            var actual = Assert.Single(paths.GetProperty(path).GetProperty(method).GetProperty("tags").EnumerateArray()).GetString();
            Assert.True(actual == tag, $"{method.ToUpperInvariant()} {path} must appear under '{tag}', found '{actual}'.");
        }
    }

    private static void AssertReferencesResolve(JsonElement root, JsonElement node)
    {
        if (node.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in node.EnumerateArray()) AssertReferencesResolve(root, item);
        }
        if (node.ValueKind != JsonValueKind.Object) return;

        foreach (var property in node.EnumerateObject())
        {
            if (property.NameEquals("$ref"))
            {
                var reference = property.Value.GetString()!;
                Assert.StartsWith("#/", reference, StringComparison.Ordinal);
                var target = root;
                foreach (var segment in reference[2..].Split('/'))
                {
                    var name = segment.Replace("~1", "/", StringComparison.Ordinal).Replace("~0", "~", StringComparison.Ordinal);
                    Assert.True(target.TryGetProperty(name, out target), $"Unresolvable OpenAPI reference {reference}");
                }
            }
            else
            {
                AssertReferencesResolve(root, property.Value);
            }
        }
    }

    private static string[] ReadTagNames(JsonElement document) =>
        document.GetProperty("tags").EnumerateArray().Select(tag => tag.GetProperty("name").GetString()!).ToArray();

    private static string OperationId(JsonElement operation) => operation.GetProperty("operationId").GetString()!;

    private static IEnumerable<(string Path, string Method, JsonElement Value)> Operations(JsonElement document) =>
        from path in document.GetProperty("paths").EnumerateObject()
        from operation in path.Value.EnumerateObject()
        where HttpMethods.Contains(operation.Name)
        select (path.Name, operation.Name, operation.Value);

    private sealed class ApiTestTransport(TestServer server) : IForwarderHttpClientFactory
    {
        public HttpMessageInvoker CreateClient(ForwarderHttpClientContext context) => new(server.CreateHandler());
    }
}
