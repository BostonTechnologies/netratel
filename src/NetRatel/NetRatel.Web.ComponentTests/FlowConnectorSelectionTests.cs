using Bunit;
using Microsoft.AspNetCore.Components.Web;
using MudBlazor.Services;
using NetRatel.Shared.Contracts.Flows;
using NetRatel.Web.Components.Pages.Flows;
using Xunit;

namespace NetRatel.Web.ComponentTests;

public sealed class FlowConnectorSelectionTests : AsyncBunitContext
{
    [Fact]
    public async Task Saved_disabled_connector_explains_the_block_only_while_visible_in_this_tenant()
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        Services.AddMudServices();
        var saved = new FlowConnectorReferenceDto(Guid.NewGuid(), 17, "Regional helpdesk", false, false, Revision: 4);
        var picker = Render<FlowConnectorSelection>(p => p.Add(x => x.TenantId, 17)
            .Add(x => x.SelectedId, saved.Id).Add(x => x.Revision, 4L).Add(x => x.Targets, [saved])
            .Add(x => x.LauncherId, "connection-picker"));

        await picker.Find("[data-testid=connection-picker]").ClickAsync(new MouseEventArgs());
        Assert.Contains("Saved connection disabled (Regional helpdesk).", picker.Find("p[role=status]").TextContent);
        Assert.True(picker.Find("[data-testid=flow-configuration-apply]").HasAttribute("disabled"));

        picker.Render(p => p.Add(x => x.Targets, [saved with { TenantId = 18 }]));
        Assert.Contains("Saved connection unavailable.", picker.Find("p[role=status]").TextContent);
        Assert.DoesNotContain("Regional helpdesk", picker.Markup);
        Assert.True(picker.Find("[data-testid=flow-configuration-apply]").HasAttribute("disabled"));
    }

    [Fact]
    public async Task Refreshed_catalogue_requires_reviewing_the_new_configuration_before_apply()
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        Services.AddMudServices();
        var id = Guid.NewGuid();
        var reviewed = new FlowConnectorReferenceDto(id, 17, "Infrastructure helpdesk", true, true, Revision: 4);
        FlowConnectorReferenceDto? applied = null;
        var picker = Render<FlowConnectorSelection>(p => p.Add(x => x.TenantId, 17)
            .Add(x => x.SelectedId, id).Add(x => x.Revision, 2L).Add(x => x.Targets, [reviewed])
            .Add(x => x.LauncherId, "connection-picker").Add(x => x.Changed, target => applied = target));

        await picker.Find("[data-testid=connection-picker]").ClickAsync(new MouseEventArgs());
        await picker.Find("[data-testid=flow-connector-choice]").ClickAsync(new MouseEventArgs());
        Assert.False(picker.Find("[data-testid=flow-configuration-apply]").HasAttribute("disabled"));

        picker.Render(p => p.Add(x => x.Targets, [reviewed with { Revision = 5 }]));
        Assert.True(picker.Find("[data-testid=flow-configuration-apply]").HasAttribute("disabled"));
        Assert.Null(applied);

        await picker.Find("[data-testid=flow-connector-choice]").ClickAsync(new MouseEventArgs());
        await picker.Find("[data-testid=flow-configuration-apply]").ClickAsync(new MouseEventArgs());
        Assert.Equal(5, applied!.Revision);
    }
}
