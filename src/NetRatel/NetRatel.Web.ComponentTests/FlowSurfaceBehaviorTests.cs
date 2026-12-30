using Bunit;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.JSInterop;
using NetRatel.Web.Components.Pages.Flows;
using NetRatel.Web.Services.Flows;
using Xunit;

namespace NetRatel.Web.ComponentTests;

public sealed class FlowSurfaceBehaviorTests : AsyncBunitContext
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Closing_the_canvas_joins_an_interrupted_surface_import(bool disconnected)
    {
        var browser = new ClosingBrowser();
        Services.AddSingleton<IJSRuntime>(browser);
        await using var adapter = new FlowCanvasAdapter();
        var surface = Render<FlowSurfaceBehavior>(p => p
            .Add(component => component.Tree, adapter.Tree)
            .Add(component => component.IsEnabled, true)
            .Add(component => component.CanvasId, "canvas")
            .Add(component => component.ScrollViewerId, "scroll"));

        await browser.ImportStarted.Task.WaitAsync(TimeSpan.FromSeconds(5), Xunit.TestContext.Current.CancellationToken);
        var closing = surface.Instance.DisposeAsync().AsTask();
        Assert.False(closing.IsCompleted);
        if (disconnected) browser.Import.SetException(new JSDisconnectedException("Tab closed"));
        else browser.Import.SetCanceled();
        await closing.WaitAsync(TimeSpan.FromSeconds(5), Xunit.TestContext.Current.CancellationToken);
    }

    private sealed class ClosingBrowser : IJSRuntime
    {
        public TaskCompletionSource ImportStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<IJSObjectReference> Import { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public ValueTask<T> InvokeAsync<T>(string identifier, object?[]? args) =>
            InvokeAsync<T>(identifier, CancellationToken.None, args);

        public async ValueTask<T> InvokeAsync<T>(string identifier, CancellationToken cancellationToken, object?[]? args)
        {
            Assert.Equal("import", identifier);
            ImportStarted.TrySetResult();
            return (T)(object)await Import.Task.WaitAsync(cancellationToken);
        }
    }
}
