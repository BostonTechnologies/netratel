using System.Net;
using System.Text.Json.Nodes;
using AwesomeAssertions;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.OpenApi;
using NetRatel.API.Endpoints.Client;
using NetRatel.API.OpenApi;
using Xunit;
using Tag = NetRatel.API.OpenApi.NetRatelOpenApiCatalog.Tag;

namespace NetRatel.Tests.API;

public sealed class FileGatewayOpenApiTests
{
    [Fact]
    public async Task Generated_file_document_preserves_exact_endpoint_policies_and_account_authentication_alternatives()
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            EnvironmentName = Environments.Production,
            ApplicationName = typeof(AgentFileGatewayEndpoints).Assembly.FullName
        });
        builder.WebHost.UseTestServer();
        builder.Services.AddAuthorization();
        builder.Services.AddEndpointsApiExplorer();
        builder.Services.AddOpenApi(options =>
        {
            options.AddDocumentTransformer((document, _, _) =>
            {
                document.Components ??= new OpenApiComponents();
                document.Components.SecuritySchemes = new Dictionary<string, IOpenApiSecurityScheme>
                {
                    ["Bearer"] = new OpenApiSecurityScheme { Type = SecuritySchemeType.Http, Scheme = "Bearer" },
                    ["IntegrationCredential"] = new OpenApiSecurityScheme { Type = SecuritySchemeType.Http, Scheme = "Bearer" },
                    ["LocalSession"] = new OpenApiSecurityScheme { Type = SecuritySchemeType.ApiKey, In = ParameterLocation.Cookie, Name = "session" }
                };
                return Task.CompletedTask;
            });
            options.AddOperationTransformer(NetRatelOpenApiCatalog.TransformOperationAsync);
            options.AddDocumentTransformer(NetRatelOpenApiCatalog.TransformDocumentAsync);
        });

        await using var app = builder.Build();
        app.MapAgentFileGatewayEndpoints();
        app.MapOpenApi().AllowAnonymous();
        await app.StartAsync();
        using var client = app.GetTestClient();
        using var response = await client.GetAsync("/openapi/v1.json");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var document = JsonNode.Parse(await response.Content.ReadAsStringAsync())!.AsObject();
        document["tags"]!.AsArray().Select(tag => tag!["name"]!.GetValue<string>()).Should().Equal("Files");
        var groups = document["x-tagGroups"]!.AsArray();
        groups.Should().ContainSingle();
        groups[0]!["name"]!.GetValue<string>().Should().Be("Remote Operations");
        var endpoints = app.Services.GetRequiredService<EndpointDataSource>().Endpoints.OfType<RouteEndpoint>().ToArray();
        foreach (var (method, suffix, policy) in new[]
        {
            ("get", "/", "FileReader"),
            ("get", "/file", "FileReader"),
            ("put", "/file", "FileWriter"),
            ("post", "/directory", "FileWriter"),
            ("delete", "/directory", "FileDeleter"),
            ("post", "/entries", AgentFileGatewayEndpoints.EntryMutationPolicy)
        })
        {
            var route = "/api/v2/agents/{tenantId:int}/{agentId:guid}/filesystem" + suffix;
            var endpoint = endpoints.Single(endpoint => endpoint.RoutePattern.RawText == route &&
                endpoint.Metadata.GetMetadata<HttpMethodMetadata>()!.HttpMethods.Contains(method.ToUpperInvariant()));
            endpoint.Metadata.GetOrderedMetadata<IAuthorizeData>().Select(data => data.Policy)
                .Should().Equal(policy);

            var path = ("/api/v2/agents/{tenantId}/{agentId}/filesystem" + suffix).TrimEnd('/');
            document["paths"]!.AsObject().Select(pair => pair.Key).Should().Contain(path);
            var operation = document["paths"]![path]![method]!;
            operation["tags"]!.AsArray().Select(tag => tag!.GetValue<string>()).Should().Equal("Files");
            var requirements = operation["security"]!.AsArray();
            requirements.Should().OnlyContain(requirement => requirement != null && requirement.AsObject().Count == 1,
                "supported authentication schemes are independent alternatives");
            string[] schemes = policy == AgentFileGatewayEndpoints.EntryMutationPolicy
                ? ["Bearer", "LocalSession"] : ["Bearer", "LocalSession", "IntegrationCredential"];
            requirements.SelectMany(requirement => requirement!.AsObject().Select(pair => pair.Key))
                .Should().BeEquivalentTo(schemes);
        }
    }

    [Fact]
    public async Task Unknown_missing_and_duplicate_assignments_are_visible_to_the_generated_document_guard()
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = Environments.Production });
        builder.WebHost.UseTestServer();
        builder.Services.AddOpenApi(options =>
        {
            options.AddOperationTransformer(NetRatelOpenApiCatalog.TransformOperationAsync);
            options.AddDocumentTransformer(NetRatelOpenApiCatalog.TransformDocumentAsync);
        });
        await using var app = builder.Build();
        app.MapGet("/mapped", () => Results.Ok()).AllowAnonymous()
            .WithApiDocumentation(Tag.InstanceSetup, "Read setup status", "Returns the synthetic fixture status.");
        app.MapGet("/unmapped", () => Results.Ok()).AllowAnonymous().WithTags("Accidental tag");
        app.MapGet("/ambiguous", () => Results.Ok()).AllowAnonymous()
            .WithApiDocumentation(Tag.Health, "Check health", "Returns synthetic health status.")
            .WithApiDocumentation(Tag.Diagnostics, "Check diagnostics", "Returns synthetic diagnostics.");
        app.MapGet("/invalid", () => Results.Ok()).AllowAnonymous()
            .WithApiDocumentation((Tag)int.MaxValue, "Read fixture", "Returns synthetic fixture data.");

        app.MapOpenApi().AllowAnonymous();
        await app.StartAsync();
        using var client = app.GetTestClient();
        var document = JsonNode.Parse(await client.GetStringAsync("/openapi/v1.json"))!.AsObject();

        document["paths"]!["/mapped"]!["get"]!["tags"]!.AsArray()
            .Select(tag => tag!.GetValue<string>()).Should().Equal("Instance Setup");
        foreach (var path in new[] { "/unmapped", "/ambiguous", "/invalid" })
        {
            var operation = document["paths"]![path]!["get"]!;
            (operation["tags"]?.AsArray().Count ?? 0).Should().Be(0, $"{path} has no unique canonical assignment");
            operation["operationId"]!.GetValue<string>().Should().Be("get_" + path[1..]);
        }
        document["tags"]!.AsArray().Select(tag => tag!["name"]!.GetValue<string>()).Should().Equal("Instance Setup");
        document["x-tagGroups"]!.AsArray().Select(group => group!["name"]!.GetValue<string>()).Should().Equal("Getting Started");
    }
}
