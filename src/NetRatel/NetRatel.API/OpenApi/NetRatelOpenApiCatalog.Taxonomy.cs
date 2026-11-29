using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Mvc.ApiExplorer;
using Microsoft.AspNetCore.OpenApi;
using Microsoft.OpenApi;

namespace NetRatel.API.OpenApi;

public static partial class NetRatelOpenApiCatalog
{
    private const string GuideRoot = "https://github.com/BostonTechnologies/netratel/blob/main/docs/";

    private static readonly string Introduction =
        $"""
        Use this reference to manage tenant fleets, automate work and inspect NetRatel operations. Use the server selected in Scalar as the base URL. The `v1` OpenAPI document includes both `/api/v1` and `/api/v2` routes. To identify the installed product build, call `GET /api/v1/system/version`.

        **Authentication.** Local mode uses a browser session with CSRF protection on applicable writes. OIDC mode accepts bearer tokens and Hybrid enables both sign-in methods. Use a scoped integration credential on operations that list it. Agent, machine, paired-service and MCP operations have dedicated credentials or proof requirements. MCP relay authentication also requires the applicable caller delegation and policy checks.

        **Tenant scope.** Use the tenant and resource IDs you are authorized to access. Instance-level operations and tenant operations check their own grants.

        **Lists and errors.** Use the pagination, filters and sort options documented on each operation. Some lists return a cursor or a next offset. Where an error includes a stable code or correlation reference, use it to identify the failure.

        [REST reference guide]({GuideRoot}contracts/API_REFERENCE.md) · [CLI and stdio MCP]({GuideRoot}integrations/CLI_AND_MCP.md) · [HTTP MCP setup]({GuideRoot}mcp-http/setup.md)
        """;

    private sealed record TagDefinition(Tag Id, string Name, string Description);
    private sealed record Group(string Name, TagDefinition[] Tags);
    private sealed record OperationDocumentation(Tag Tag, string Summary, string Description);
    private sealed record DocumentedRoute(string Method, string Suffix, string Summary, string Description);
    private sealed record RouteFamily(Tag Tag, string Prefix, DocumentedRoute[] Routes);

    // Exact published templates for the audited legacy registrations. New operations
    // should carry their documentation at the point of registration.
    private static readonly ILookup<(string Method, string Path), OperationDocumentation> ExistingOperations =
        DescribeExistingOperations()
        .SelectMany(family => family.Routes.Select(route => (
            Key: (route.Method, family.Prefix + route.Suffix),
            Documentation: new OperationDocumentation(family.Tag, route.Summary, route.Description))))
        .ToLookup(route => route.Key, route => route.Documentation);

    private static RouteFamily[] DescribeExistingOperations() =>
    [
        ..DescribeIdentity(),
        ..DescribeFleet(),
        ..DescribeAutomation(),
        ..DescribeRemoteAndMonitoring(),
        ..DescribeIntegrationsAndSystem(),
        ..DescribeOperatorAccess(),
        ..DescribeOperatorOperations(),
        ..DescribeDevelopmentOperatorTools()
    ];

    public static RouteHandlerBuilder WithApiDocumentation(
        this RouteHandlerBuilder builder, Tag tag, string summary, string description) =>
        builder.WithMetadata(new OperationDocumentation(tag, summary, description));

    private static void DescribeOperation(OpenApiOperation operation, ApiDescription description, OpenApiDocument document)
    {
        // ApiExplorer retains route constraints. Use that exact template for ownership
        // and keep the published operation ID derived from the original template.
        var key = (description.HttpMethod ?? string.Empty, "/" + description.RelativePath?.Trim('/'));
        var endpointDocumentation = description.ActionDescriptor.EndpointMetadata?.OfType<OperationDocumentation>() ?? [];
        var assignments = ExistingOperations[key].Concat(endpointDocumentation).Take(2).ToArray();

        // Keep serving the contract if an operation has no unambiguous documentation
        // assignment. The generated-document tests reject the unclassified operation.
        if (assignments is not [var assignment] ||
            TagsById[assignment.Tag].Take(2).ToArray() is not [var tag])
        {
            operation.Tags = new HashSet<OpenApiTagReference>();
            return;
        }

        operation.Tags = new HashSet<OpenApiTagReference> { new(tag.Name, document, null) };
        operation.Summary = assignment.Summary;
        operation.Description = assignment.Description;
    }

    public static Task TransformDocumentAsync(
        OpenApiDocument document, OpenApiDocumentTransformerContext context, CancellationToken cancellationToken)
    {
        document.Info.Title = "NetRatel API";
        document.Info.Description = Introduction;

        var activeTags = document.Paths.Values.SelectMany(path => path.Operations?.Values.AsEnumerable() ?? [])
            .SelectMany(operation => operation.Tags?.AsEnumerable() ?? [])
            .Select(tag => tag.Reference.Id)
            .ToHashSet(StringComparer.Ordinal);

        var groups = Groups
            .Select(group => new Group(group.Name, group.Tags.Where(tag => activeTags.Contains(tag.Name)).ToArray()))
            .Where(group => group.Tags.Length > 0)
            .ToArray();
        var orderedTags = groups.SelectMany(group => group.Tags).ToArray();
        var positions = orderedTags.Select((tag, index) => (tag.Name, index)).ToLookup(
            entry => entry.Name, entry => entry.index, StringComparer.Ordinal);

        document.Tags = new SortedSet<OpenApiTag>(
            orderedTags.Select(tag => new OpenApiTag { Name = tag.Name, Description = tag.Description }),
            Comparer<OpenApiTag>.Create((left, right) => positions[left.Name!].First().CompareTo(positions[right.Name!].First())));

        document.Extensions ??= new Dictionary<string, IOpenApiExtension>();
        document.Extensions["x-tagGroups"] = new JsonNodeExtension(new JsonArray(groups.Select(group =>
            (JsonNode)new JsonObject
            {
                ["name"] = group.Name,
                ["tags"] = new JsonArray(group.Tags.Select(tag => (JsonNode?)JsonValue.Create(tag.Name)).ToArray())
            }).ToArray()));

        OrderPaths(document);
        return Task.CompletedTask;
    }

    private static void OrderPaths(OpenApiDocument document)
    {
        var paths = document.Paths.OrderBy(path => path.Key, StringComparer.Ordinal).ToArray();
        document.Paths.Clear();
        foreach (var (template, path) in paths)
        {
            if (path.Operations is { } operations)
            {
                var ordered = operations.OrderBy(operation => operation.Key.Method, StringComparer.Ordinal).ToArray();
                operations.Clear();
                foreach (var (method, operation) in ordered)
                    operations.Add(method, operation);
            }
            document.Paths.Add(template, path);
        }
    }
}
