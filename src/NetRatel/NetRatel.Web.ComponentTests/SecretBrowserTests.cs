using System.Net;
using System.Net.Http.Json;
using Bunit;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using MudBlazor.Services;
using NetRatel.Shared.Contracts.Secrets;
using NetRatel.Web.Components.Shared.Secrets;
using NetRatel.Web.Services.Tenants;
using Xunit;

namespace NetRatel.Web.ComponentTests;

public sealed class SecretBrowserTests : AsyncBunitContext
{
    [Theory]
    [InlineData(HttpStatusCode.Forbidden)]
    [InlineData(HttpStatusCode.Unauthorized)]
    public async Task Refused_continuation_clears_entries_and_folder_scope_and_refresh_starts_over(HttpStatusCode denied)
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        using var provider = new Pages(denied);
        Services.AddSingleton(new SecretVaultApi(provider));
        Services.AddMudServices(options => options.PopoverOptions.CheckForPopoverProvider = false);
        var connection = new SecretProviderConnection(Guid.NewGuid(), SecretProviderKind.Infisical, "Fixture", 1, 1,
            true, true, null, true, new(SecretWriteConcurrency.CompareAndSwap, SecretDeletionMode.RemoveEntry, false), null);
        var page = Render<SecretBrowser>(p => p.Add(c => c.TenantId, 7).Add(c => c.Connection, connection)
            .Add(c => c.Permissions, new SecretVaultPermissions(true, true, false, false, false, false, false)));
        await page.WaitForAssertionAsync(() => Assert.Contains("First entry", page.Markup));
        Assert.Contains("Current folder", page.Markup);
        Assert.Contains("Results are limited", page.Markup);
        await page.FindAll("button").Single(button => button.TextContent.Trim() == "More results").ClickAsync(new MouseEventArgs());
        await page.WaitForAssertionAsync(() => Assert.Contains("Your account cannot perform", page.Markup));
        Assert.DoesNotContain("First entry", page.Markup);
        Assert.DoesNotContain("More results", page.Markup);
        Assert.DoesNotContain("Results are limited", page.Markup);
        Assert.DoesNotContain("Current folder", page.Markup);
        await page.Find("[aria-label='Refresh secrets']").ClickAsync(new MouseEventArgs());
        await page.WaitForAssertionAsync(() => Assert.Contains("New entry", page.Markup));
        Assert.DoesNotContain("First entry", page.Markup);
        Assert.DoesNotContain("Your account cannot perform", page.Markup);
    }

    private sealed class Pages(HttpStatusCode denied) : HttpMessageHandler, IHttpClientFactory
    {
        private bool _requested;
        public HttpClient CreateClient(string name) => new(this, disposeHandler: false) { BaseAddress = new("https://api.example.test") };

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Assert.Equal(HttpMethod.Get, request.Method);
            if (request.RequestUri!.Query.Contains("cursor=next", StringComparison.Ordinal))
                return Task.FromResult(new HttpResponseMessage(denied));
            var data = _requested
                ? new SecretBrowsePage([new("new", "New entry", false)], null, false, null)
                : new SecretBrowsePage([new("first", "First entry", false)], "next", true, "Current folder");
            _requested = true;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(data) });
        }
    }
}
