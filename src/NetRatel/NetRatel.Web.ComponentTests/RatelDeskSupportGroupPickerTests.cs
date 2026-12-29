using System.Net.Http.Json;
using Bunit;
using Microsoft.Extensions.DependencyInjection;
using MudBlazor.Services;
using NetRatel.Shared.Contracts.RatelDesk;
using NetRatel.Web.Components.Pages.Flows;
using Xunit;

namespace NetRatel.Web.ComponentTests;

public sealed class RatelDeskSupportGroupPickerTests : AsyncBunitContext
{
    [Fact]
    public async Task Search_finds_a_group_beyond_the_first_page_and_clear_restores_main_queue()
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        Services.AddMudServices(options => options.PopoverOptions.CheckForPopoverProvider = false);
        Services.AddHttpClient("FlowsApi", client => client.BaseAddress = new Uri("https://net.example.test/"))
            .ConfigurePrimaryHttpMessageHandler(() => new ApprovedGroupsHandler());
        var connector = Guid.NewGuid();
        RatelDeskSupportGroup? selected = null;
        var picker = Render<RatelDeskSupportGroupPicker>(parameters => parameters
            .Add(component => component.TenantId, 7).Add(component => component.ConnectorId, connector)
            .Add(component => component.ConnectorRevision, 3).Add(component => component.Changed, value => selected = value));
        await picker.InvokeAsync(() => picker.Find("button[aria-label*='Current selection is Main Queue']").ClickAsync(new()));
        await picker.WaitForAssertionAsync(() => Assert.Contains("Refine the search", picker.Markup));
        await picker.InvokeAsync(() => picker.Find("input").InputAsync(new() { Value = "Application 121" }));
        await picker.WaitForAssertionAsync(() => Assert.Contains("Application 121", picker.Markup));
        await picker.InvokeAsync(() => picker.FindAll("button").Single(button => button.TextContent.Trim() == "Application 121").ClickAsync(new()));
        Assert.Null(selected);
        Assert.Equal("true", picker.FindAll("button").Single(button => button.TextContent.Trim() == "Application 121").GetAttribute("aria-pressed"));
        await picker.Find("[data-testid=flow-configuration-apply]").ClickAsync();
        Assert.Equal(new("group-121", "Application 121"), selected);

        picker.Render(parameters => parameters.Add(component => component.TenantId, 7).Add(component => component.ConnectorId, connector)
            .Add(component => component.ConnectorRevision, 3).Add(component => component.Value, selected));
        await picker.Find("button[aria-label*='Current selection is Application 121']").ClickAsync();
        Assert.Contains("Application 121", picker.Find("[data-testid=queue-selection]").TextContent);
        await picker.FindAll("button").Single(button => button.TextContent.Trim() == "Main Queue").ClickAsync();
        await picker.Find("[data-testid=flow-configuration-apply]").ClickAsync();
        Assert.Null(selected);
    }

    private sealed class ApprovedGroupsHandler : HttpMessageHandler
    {
        private readonly RatelDeskSupportGroup[] _groups = Enumerable.Range(1, 125)
            .Select(index => new RatelDeskSupportGroup($"group-{index}", $"Application {index:000}")).ToArray();

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var query = Microsoft.AspNetCore.WebUtilities.QueryHelpers.ParseQuery(request.RequestUri!.Query);
            Assert.Equal("3", query["revision"].ToString());
            var search = query.TryGetValue("q", out var text) ? text.ToString() : "";
            var take = int.Parse(query["take"].ToString(), System.Globalization.CultureInfo.InvariantCulture);
            var matches = _groups.Where(group => group.Name.Contains(search, StringComparison.OrdinalIgnoreCase) &&
                (!query.TryGetValue("id", out var id) || group.Id == id.ToString())).Take(take).ToArray();
            return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK)
            { Content = JsonContent.Create(new RatelDeskSupportGroupResult(RatelDeskSupportGroupStatus.Available, "queue-lookup-verified", matches)) });
        }
    }
}
