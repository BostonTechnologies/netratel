using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using NetRatel.Infrastructure.Persistence;
using NetRatel.Infrastructure.RatelDesk;
using NetRatel.Shared.Contracts.RatelDesk;
using NetRatel.Shared.Operations;
using Xunit;

namespace NetRatel.Tests.API;

public sealed partial class ManagedOperationAdmissionTests
{
    [Theory]
    [InlineData("report_fields", "flow.read")]
    [InlineData("reports", "flow.read")]
    [InlineData("report", "flow.read")]
    [InlineData("report_revision", "flow.read")]
    [InlineData("report_dependencies", "flow.read")]
    [InlineData("validate_report", "flow.read")]
    [InlineData("preview_report", "flow.read")]
    [InlineData("save_report", "flow.edit")]
    [InlineData("publish_report", "flow.publish")]
    [InlineData("retire_report", "flow.publish")]
    public async Task Native_reports_require_current_tenant_grants_and_confirm_writes(string operation, string permission)
    {
        await using var scenario = await Scenario.CreateAsync("netratel_flows", operation,
            configure: services => services.AddScoped<IncidentReportLibrary>());
        Assert.Equal(permission, scenario.Descriptor.Permission);
        var definition = IncidentReportRenderer.Starter("sensor");
        var library = scenario.Http.RequestServices.GetRequiredService<IncidentReportLibrary>();
        var draft = await library.SaveAsync(7, new(null, "Store", 0, definition), "editor", default);
        var id = draft.Summary.Id;
        var published = await library.ChangeAsync(7, id, draft.Summary.Version, false, "publisher", default);
        var version = published.Summary.Version;
        object? data = operation switch
        {
            "report_fields" => new IncidentReportFieldQuery("sensor"),
            "report_revision" => new IncidentReportRevisionQuery(1),
            "validate_report" or "preview_report" => new IncidentReportPreview(definition, "HTTP 503"),
            "save_report" => new SaveIncidentReport(id, "Store v2", version, definition),
            "publish_report" or "retire_report" => new IncidentReportChange(version),
            _ => null
        };
        JsonElement Request(int tenant)
        {
            var body = new Dictionary<string, object> { ["tenantId"] = tenant };
            if (scenario.Descriptor.IdProperty is { } target) body[target] = id;
            if (data is not null) body["data"] = data;
            return JsonSerializer.SerializeToElement(body, ManagedOperationCatalog.JsonOptions);
        }
        Assert.Equal(403, ((IStatusCodeHttpResult)await scenario.InvokeAsync(Request(8), true)).StatusCode);
        var result = await scenario.InvokeAsync(Request(7), false);
        Assert.Equal(200, ((IStatusCodeHttpResult)result).StatusCode);
        Assert.Equal(version, (await library.GetAsync(7, id, null, default)).Summary.Version);
        if (permission != "flow.read")
        {
            var confirmation = JsonSerializer.SerializeToElement(((IValueHttpResult)result).Value);
            Assert.True(confirmation.GetProperty("requiresConfirm").GetBoolean());
            Assert.Equal(200, ((IStatusCodeHttpResult)await scenario.InvokeAsync(Request(7), true)).StatusCode);
            Assert.Equal(version + 1, (await library.GetAsync(7, id, null, default)).Summary.Version);
        }
        Assert.True(scenario.Access.Permissions.Remove(permission));
        Assert.Equal(403, ((IStatusCodeHttpResult)await scenario.InvokeAsync(Request(7), true)).StatusCode);
        Assert.Empty(scenario.Db.FlowActions);
        Assert.Empty(scenario.Db.FlowRuns);
        Assert.Single(scenario.Db.Set<IncidentReportRecord>());
    }
}
