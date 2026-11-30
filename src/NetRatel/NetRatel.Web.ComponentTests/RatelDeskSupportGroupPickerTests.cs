using System.Net.Http.Json;
using Bunit;
using Microsoft.Extensions.DependencyInjection;
using MudBlazor;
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
        var dialogs = Render<MudDialogProvider>();
        var connector = Guid.NewGuid();
        RatelDeskSupportGroup? selected = null;
        var picker = Render<RatelDeskSupportGroupPicker>(parameters => parameters
            .Add(component => component.TenantId, 7).Add(component => component.ConnectorId, connector)
            .Add(component => component.ConnectorRevision, 3).Add(component => component.Changed, value => selected = value));
        await picker.InvokeAsync(() => picker.Find("button[aria-label='Assign to support group or queue']").ClickAsync(new()));
        await dialogs.WaitForAssertionAsync(() => Assert.Contains("Refine the search", dialogs.Markup));
        await dialogs.InvokeAsync(() => dialogs.Find("input").InputAsync(new() { Value = "Application 121" }));
        await dialogs.WaitForAssertionAsync(() => Assert.Contains("Application 121", dialogs.Markup));
        await dialogs.InvokeAsync(() => dialogs.FindAll("button").Single(button => button.TextContent.Trim() == "Application 121").ClickAsync(new()));
        Assert.Equal(new("group-121", "Application 121"), selected);

        picker.Render(parameters => parameters.Add(component => component.TenantId, 7).Add(component => component.ConnectorId, connector)
            .Add(component => component.ConnectorRevision, 3).Add(component => component.Value, selected));
        await picker.InvokeAsync(() => picker.Find("button[aria-label='Use Main Queue']").ClickAsync(new()));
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
            var search = query["q"].ToString();
            var take = int.Parse(query["take"].ToString(), System.Globalization.CultureInfo.InvariantCulture);
            var matches = _groups.Where(group => group.Name.Contains(search, StringComparison.OrdinalIgnoreCase)).Take(take).ToArray();
            return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK)
            { Content = JsonContent.Create(new RatelDeskSupportGroupResult(RatelDeskSupportGroupStatus.Available, "queue-lookup-verified", matches)) });
        }
    }
}
