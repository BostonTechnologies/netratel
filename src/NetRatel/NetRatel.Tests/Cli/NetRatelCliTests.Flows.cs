using System.Net;
using System.Text.Json;
using AwesomeAssertions;
using Xunit;

namespace NetRatel.Tests.Cli;

public sealed partial class NetRatelCliTests
{
    [Theory]
    [InlineData("incident-templates")]
    [InlineData("preview-incident-template")]
    [InlineData("alert-template")]
    public async Task Discover_reports_and_starters_without_dispatch_or_confirmation(string command)
    {
        var id = Guid.NewGuid();
        var selection = Tests.Flows.FlowAlertRouteTests.Report(true);
        string[] options = command switch
        {
            "alert-template" => ["--body", """{"templateId":"unified-alert-incident"}"""],
            "incident-templates" => ["--connector-id", id.ToString(), "--skip", "25"],
            _ => ["--connector-id", id.ToString(), "--body", JsonSerializer.Serialize(new
            { presentation = selection, sourceKind = "sensor", scenario = "HTTP" }, JsonSerializerOptions.Web)]
        };
        var code = await RunCliAsync(["flows", command, "--tenant-id", "7", ..options], async request =>
        {
            if (request.RequestUri!.Host == "auth.example") return Json(HttpStatusCode.OK, """{"access_token":"minted-token"}""");
            Assert.EndsWith("/netratel_flows/" + command.Replace('-', '_'), request.RequestUri.AbsolutePath, StringComparison.Ordinal);
            using var document = JsonDocument.Parse(await request.Content!.ReadAsStringAsync());
            var target = document.RootElement.GetProperty("request");
            if (command != "alert-template") Assert.Equal(id, target.GetProperty("connectorId").GetGuid());
            if (command == "incident-templates") Assert.Equal(25, target.GetProperty("skip").GetInt32());
            if (command == "preview-incident-template") Assert.Equal(selection.ContentDigest,
                target.GetProperty("data").GetProperty("presentation").GetProperty("contentDigest").GetString());
            return Json(HttpStatusCode.OK, "{}");
        });
        Assert.Equal(CliExitCodes.Success, code);
    }

    [Fact]
    public async Task Support_group_search_sends_the_exact_connector_revision_and_bounds()
    {
        var id = Guid.NewGuid();
        var code = await RunCliAsync(["flows", "support-groups", "--tenant-id", "7", "--connector-id", id.ToString(),
            "--body", """{"revision":4,"q":"vendor","take":25}"""], async request =>
        {
            if (request.RequestUri!.Host == "auth.example") return Json(HttpStatusCode.OK, """{"access_token":"minted-token"}""");
            Assert.EndsWith("/netratel_flows/support_groups", request.RequestUri.AbsolutePath, StringComparison.Ordinal);
            using var document = JsonDocument.Parse(await request.Content!.ReadAsStringAsync());
            var target = document.RootElement.GetProperty("request");
            Assert.Equal(id, target.GetProperty("connectorId").GetGuid());
            Assert.Equal(4, target.GetProperty("data").GetProperty("revision").GetInt64());
            Assert.Equal(25, target.GetProperty("data").GetProperty("take").GetInt32());
            return Json(HttpStatusCode.OK, "{}");
        });
        Assert.Equal(CliExitCodes.Success, code);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FlowDelete_dispatches_exact_graph_free_target_with_explicit_confirmation(bool confirmed)
    {
        var id = Guid.NewGuid();
        var code = await RunCliAsync(["flows", "delete", "--tenant-id", "7", "--flow-id", id.ToString(),
            "--body", "{\"expectedRevision\":4}", .. confirmed ? new[] { "--confirm" } : []], async request =>
        {
            if (request.RequestUri!.Host == "auth.example") return Json(HttpStatusCode.OK, "{\"access_token\":\"minted-token\"}");
            request.RequestUri.AbsolutePath.Should().EndWith("/netratel_flows/delete");
            using var json = JsonDocument.Parse(await request.Content!.ReadAsStringAsync());
            json.RootElement.GetProperty("confirm").GetBoolean().Should().Be(confirmed);
            var target = json.RootElement.GetProperty("request"); target.GetProperty("flowId").GetGuid().Should().Be(id);
            target.GetProperty("data").EnumerateObject().Select(property => property.Name).Should().Equal("expectedRevision");
            return Json(HttpStatusCode.OK, "{}");
        });
        code.Should().Be(CliExitCodes.Success);
    }
}
