using System.Net;
using System.Net.Http.Json;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Playwright;
using NetRatel.Shared.Contracts.Flows;
using NetRatel.Shared.Contracts.RatelDesk;

namespace NetRatel.Web.PlaywrightTests;

[Collection(PlaywrightCollection.Name)]
[Trait("category", "manual-integration")]
public sealed class RatelDeskQueuePickerBrowserTests(ClientsManagementBrowserFixture browserFixture) : IClassFixture<ClientsManagementBrowserFixture>
{
    [Theory]
    [InlineData(390, 844)]
    [InlineData(1366, 768)]
    public async Task Search_select_save_and_convert_a_route_by_keyboard(int width, int height)
    {
        await using var fixture = await ClientsManagementFixtureHost.StartAsync(services =>
        {
            services.AddSingleton<ClientDirectoryFixtureHttpClientFactory>();
            services.AddSingleton<IHttpClientFactory, QueueFixtures>();
        });
        var connector = Guid.NewGuid();
        fixture.FlowsData.IncidentConnectors = [new(connector, 17, "Synthetic paired helpdesk", true, true, Revision: 1)];
        await using var context = await browserFixture.Browser.NewContextAsync(new()
        { ViewportSize = new() { Width = width, Height = height } });
        var page = await context.NewPageAsync();
        page.SetDefaultTimeout(20_000);
        await page.GotoAsync(fixture.BaseAddress + "/flows?tenantId=17");
        await page.GetByTestId("flow-edit").First.ClickAsync();
        await page.Locator("[data-node-kind=CreateIncident] [data-testid=flow-node-settings]").ClickAsync();
        await Assertions.Expect(page.GetByTestId("flow-properties").Locator(":scope > header")).ToBeFocusedAsync();
        await page.GetByTestId("flow-connector").SelectOptionAsync(connector.ToString("D"));
        var picker = page.GetByRole(AriaRole.Button, new() { Name = "Assign to support group or queue" });
        await Assertions.Expect(picker).ToBeEnabledAsync();
        await picker.FocusAsync();
        await Assertions.Expect(picker).ToBeFocusedAsync();
        await picker.PressAsync("Enter");
        var dialog = page.GetByRole(AriaRole.Dialog, new() { Name = "Assign to support group or queue" });
        var search = dialog.GetByLabel("Search approved groups");
        await Assertions.Expect(search).ToBeVisibleAsync();
        await search.FillAsync("Regional 121");
        await dialog.GetByRole(AriaRole.Button, new() { Name = "Regional 121" }).PressAsync("Enter");
        await Assertions.Expect(dialog).ToBeHiddenAsync();
        await Assertions.Expect(picker).ToHaveTextAsync("Regional 121");
        await page.GetByTestId("flow-convert-action-group").ClickAsync();
        await Assertions.Expect(picker).ToHaveTextAsync("Regional 121");
        await page.GetByTestId("flow-save").ClickAsync();
        await Assertions.Expect(page.GetByTestId("flow-result")).ToContainTextAsync("Draft saved");
        Assert.Equal("regional-121", fixture.FlowsData.SavedGraph!.Nodes.Single(node => node.Kind == FlowNodeKind.ActionGroup)
            .Actions!.Single().SupportGroup!.Id);
        Assert.False(await page.Locator("#blazor-error-ui").IsVisibleAsync());
    }

    private sealed class QueueFixtures(ClientDirectoryFixtureHttpClientFactory other) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => name == "FlowsApi"
            ? new HttpClient(new QueueHandler()) { BaseAddress = new("https://queue-fixture.example.test") } : other.CreateClient(name);
    }

    private sealed class QueueHandler : HttpMessageHandler
    {
        private static readonly RatelDeskSupportGroup[] Groups = Enumerable.Range(1, 125)
            .Select(index => new RatelDeskSupportGroup($"regional-{index}", $"Regional {index:000}")).ToArray();

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (!request.RequestUri!.AbsolutePath.EndsWith("/support-groups", StringComparison.Ordinal))
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
            var query = QueryHelpers.ParseQuery(request.RequestUri.Query);
            var groups = Groups.Where(group => group.Name.Contains(query["q"].ToString(), StringComparison.OrdinalIgnoreCase) &&
                (!query.TryGetValue("id", out var id) || group.Id == id.ToString()))
                .Take(int.Parse(query["take"].ToString(), System.Globalization.CultureInfo.InvariantCulture)).ToArray();
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            { Content = JsonContent.Create(new RatelDeskSupportGroupResult(RatelDeskSupportGroupStatus.Available, "queue-lookup-verified", groups)) });
        }
    }
}
