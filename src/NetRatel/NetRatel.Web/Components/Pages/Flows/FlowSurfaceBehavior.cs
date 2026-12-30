using Microsoft.JSInterop;
using VeloxDev.WorkflowSystem.AttachedBehaviors;

namespace NetRatel.Web.Components.Pages.Flows;

/// <summary>Keep the installed native surface's JS initialization alive until its teardown can safely run.</summary>
public sealed class FlowSurfaceBehavior : WorkflowSurfaceBehavior, IAsyncDisposable
{
    private Task _render = Task.CompletedTask;
    private bool _disposing;

    protected override bool ShouldRender() => !_disposing && base.ShouldRender();

    protected override Task OnAfterRenderAsync(bool firstRender) => _render = RenderAsync(_render, firstRender);

    private async Task RenderAsync(Task previous, bool firstRender)
    {
        await previous;
        if (_disposing) return;
        try { await base.OnAfterRenderAsync(firstRender); }
        catch (Exception error) when (_disposing && IsInterruptedInterop(error))
        {
            // Closing a tab can interrupt an import that teardown is waiting for.
        }
    }

    public new async ValueTask DisposeAsync()
    {
        _disposing = true;
        try
        {
            try { await _render; }
            finally { await base.DisposeAsync(); }
        }
        catch (Exception error) when (IsInterruptedInterop(error))
        {
            // The browser may have gone away just before teardown began.
        }
    }

    private static bool IsInterruptedInterop(Exception error) => error is OperationCanceledException or JSDisconnectedException;
}
