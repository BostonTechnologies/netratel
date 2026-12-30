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

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void A_late_read_cannot_replace_the_current_choice_after_returning_to_the_same_tenant(bool terminal)
    {
        var profile = Guid.NewGuid();
        var agent = Guid.NewGuid();
        using var factory = new DelayedAccounts(profile, agent);
        Services.AddSingleton(new SecretVaultApi(factory));
        Services.AddMudServices(options => options.PopoverOptions.CheckForPopoverProvider = false);
        JSInterop.Mode = JSRuntimeMode.Loose;
        var writes = 0;
        var cut = Render<ExecutionAccountPicker>(p => p.Add(c => c.TenantId, 1).Add(c => c.AgentId, agent)
            .Add(c => c.ForTerminal, terminal).Add(c => c.Value, profile).Add(c => c.OnChanged, _ => { writes++; }));
        string? Label() => cut.Find("input").GetAttribute("value");
        cut.WaitForAssertion(() => Assert.Equal("Loading saved account…", Label()));
        cut.Render(p => p.Add(c => c.TenantId, 2));
        cut.WaitForAssertion(() => Assert.Equal("Saved account unavailable", Label()));
        cut.Render(p => p.Add(c => c.TenantId, 1));
        cut.WaitForAssertion(() => Assert.Equal("Current account", Label()));
        var before = cut.RenderCount;
        factory.First.SetResult(factory.Response("Previous account"));
        cut.WaitForAssertion(() => Assert.True(cut.RenderCount > before));
        Assert.Equal("Current account", Label());
        Assert.DoesNotContain("Previous account", cut.Markup);
        Assert.Equal(0, writes);
    }

    private sealed class DelayedAccounts(Guid profile, Guid agent) : HttpMessageHandler, IHttpClientFactory
    {
        private int _reads;
        public TaskCompletionSource<HttpResponseMessage> First { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public HttpClient CreateClient(string name) => new(this, false) { BaseAddress = new("https://api.example.test") };
        public HttpResponseMessage Response(string? name)
        {
            ExecutionAccountOption[] options = name is null ? [] : [new(profile, name, ExecutionIdentityMode.WindowsPassword, [agent])];
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(options) };
        }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            ++_reads == 1 ? First.Task : Task.FromResult(Response(request.RequestUri!.AbsolutePath.Contains("/1/", StringComparison.Ordinal)
                ? "Current account" : null));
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
