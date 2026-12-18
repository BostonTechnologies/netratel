using System.Net;
using System.Net.Http.Json;
using Bunit;
using Microsoft.Extensions.DependencyInjection;
using MudBlazor.Services;
using NetRatel.Shared.Contracts.Secrets;
using NetRatel.Web.Components.Shared.Secrets;
using NetRatel.Web.Services.Tenants;
using Xunit;

namespace NetRatel.Web.ComponentTests;

public sealed class ExecutionAccountPickerTests : AsyncBunitContext
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Closed_picker_shows_only_the_current_authorized_label(bool terminal)
    {
        var profile = Guid.NewGuid();
        var agent = Guid.NewGuid();
        using var factory = new Accounts(profile, agent);
        Services.AddSingleton(new SecretVaultApi(factory));
        Services.AddMudServices(options => options.PopoverOptions.CheckForPopoverProvider = false);
        JSInterop.Mode = JSRuntimeMode.Loose;
        var writes = 0;
        var cut = Render<ExecutionAccountPicker>(p => p.Add(c => c.TenantId, 1).Add(c => c.AgentId, agent)
            .Add(c => c.ForTerminal, terminal).Add(c => c.Value, profile)
            .Add(c => c.OnChanged, _ => { writes++; }));
        cut.WaitForAssertion(() => Assert.Contains(terminal ? "Terminal profile" : "Job profile", cut.Find("input").GetAttribute("value")));
        Assert.DoesNotContain(profile.ToString(), cut.Markup);
        cut.Render(p => p.Add(c => c.TenantId, 2));
        cut.WaitForAssertion(() => Assert.Equal("Saved account unavailable", cut.Find("input").GetAttribute("value")));
        Assert.DoesNotContain("profile", cut.Markup);
        Assert.DoesNotContain(profile.ToString(), cut.Markup);
        Assert.Equal(0, writes);
    }

    private sealed class Accounts(Guid profile, Guid agent) : HttpMessageHandler, IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(this, false) { BaseAddress = new("https://api.example.test") };
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var uri = request.RequestUri!;
            var label = uri.Query.Contains("forTerminal=True", StringComparison.Ordinal) ? "Terminal profile" : "Job profile";
            ExecutionAccountOption[] options = uri.AbsolutePath.Contains("/1/", StringComparison.Ordinal)
                ? [new(profile, label, ExecutionIdentityMode.WindowsPassword, [agent])] : [];
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(options) });
        }
    }
}
