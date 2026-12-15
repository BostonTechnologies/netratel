using Bunit;
using Microsoft.Extensions.DependencyInjection;
using MudBlazor.Services;
using NetRatel.Web.Components.Pages.Flows;
using Xunit;

namespace NetRatel.Web.ComponentTests;

public sealed class IncidentReportDesignerTests : AsyncBunitContext
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Discard_only_reloads_the_library_if_the_original_picker_is_still_active(bool changeSource)
    {
        Services.AddMudServices();
        Services.AddHttpClient();
        JSInterop.Mode = JSRuntimeMode.Loose;
        var module = JSInterop.SetupModule("./js/flows-editor.js");
        module.Mode = JSRuntimeMode.Loose;
        var closing = module.SetupVoid("closeConfigurationDialog", _ => true);
        var reloads = 0;
        var designer = Render<IncidentReportDesigner>(p => p
            .Add(x => x.TenantId, 17)
            .Add(x => x.SourceKind, "monitoring")
            .Add(x => x.Closed, () => reloads++));

        await designer.Find("[aria-label='Close designer']").ClickAsync();
        var discard = designer.Find(".confirm button.danger").ClickAsync();
        await designer.WaitForAssertionAsync(() => Assert.Single(closing.Invocations));
        // Changing the source replaces the keyed picker and disposes its report designer.
        if (changeSource) await designer.InvokeAsync(DisposeComponentsAsync);
        closing.SetVoidResult();
        await discard;
        Assert.Equal(changeSource ? 0 : 1, reloads);
    }
}
