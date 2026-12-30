using System.Net;
using System.Net.Http.Json;
using AwesomeAssertions;
using Bunit;
using Microsoft.Extensions.DependencyInjection;
using NetRatel.Shared.Contracts.Secrets;
using NetRatel.Web.Components.Shared.Secrets;
using Xunit;

namespace NetRatel.Web.ComponentTests;

public sealed class SecretReferenceCaptionTests : AsyncBunitContext
{
    [Fact]
    public void A_pinned_reference_keeps_its_locator_and_field_and_drops_the_name_on_tenant_change()
    {
        using var api = new MetadataApi();
        Services.AddSingleton<IHttpClientFactory>(api);
        var reference = new SecretReference(SecretReference.CurrentSchemaVersion, Guid.NewGuid(), "22",
            "login", SecretVersionMode.Pinned, "v3");
        var view = Render<SecretReferenceCaption>(p => p.Add(x => x.TenantId, 7).Add(x => x.Reference, reference));
        view.WaitForAssertion(() => view.Find("[role=status]").TextContent.Should().Contain("Build account · 22 · login · v3"));
        view.Render(p => p.Add(x => x.TenantId, 7).Add(x => x.Reference, reference with { }));
        api.Reads.Should().Be(1);

        foreach (var tenant in new[] { 8, 9 })
        {
            view.Render(p => p.Add(x => x.TenantId, tenant).Add(x => x.Reference, reference));
            view.WaitForAssertion(() => view.Find("[role=status]").TextContent.Should()
                .Contain("Name unavailable · 22 · login · v3").And.NotContain("Build account"));
        }
        api.Reads.Should().Be(3);
    }

    private sealed class MetadataApi : HttpMessageHandler, IHttpClientFactory
    {
        public int Reads { get; private set; }

        public HttpClient CreateClient(string name) => new(this, false) { BaseAddress = new Uri("https://example.invalid") };

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Reads++;
            request.Method.Should().Be(HttpMethod.Get);
            var uri = request.RequestUri!;
            uri.AbsolutePath.Should().EndWith("/entry");
            uri.Query.Should().Be("?locator=22&version=v3");
            if (uri.AbsolutePath.Contains("/tenants/8/", StringComparison.Ordinal))
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Forbidden));
            var locator = uri.AbsolutePath.Contains("/tenants/7/", StringComparison.Ordinal) ? "22" : "23";
            var entry = new SecretEntryMetadata(locator, "Build account", false, "v3", "v3", Enabled: true);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = JsonContent.Create(new SecretEntryDetails(entry, [], ["v3"], false, []))
            });
        }
    }
}
