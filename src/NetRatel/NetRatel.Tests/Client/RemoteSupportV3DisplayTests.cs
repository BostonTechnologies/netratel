using NetRatel.Client.Service.RemoteSupport.V3;
using Xunit;

namespace NetRatel.Tests.Client;

public sealed class RemoteSupportV3DisplayTests
{
    private static readonly WindowsSupportDisplay Primary = new("DISPLAY1", "panel-a", new(0, 0, 1920, 1080), true, 0, 96, 96);
    private static readonly WindowsSupportDisplay Secondary = new("DISPLAY2", "panel-b", new(-1440, -320, 1440, 2560), false, 1, 144, 144);

    [Fact]
    public void SelectionAndHotplugFenceInputAndPreserveTheAuthorizedIdentity()
    {
        var state = new WindowsSupportDisplayState([Primary, Secondary], allowMultiple: true);
        var start = state.Update([Primary, Secondary], new());
        Assert.Equal(1u, start.Topology!.ActiveId);
        var selected = state.Update([Primary, Secondary], new() { Generation = start.Generation, Id = 2 });
        Assert.Equal(2u, selected.Topology!.ActiveId);
        Assert.Throws<WindowsSupportDisplayChangedException>(() => state.RequireCurrent([Primary, Secondary], start.Generation));

        var rotated = Secondary with { Device = "DISPLAY3", Bounds = new(-2560, -320, 2560, 1440), Rotation = 0, DpiX = 120, DpiY = 120 };
        Assert.Throws<WindowsSupportDisplayChangedException>(() => state.RequireCurrent([Primary, rotated], selected.Generation));
        var changed = state.Update([Primary, rotated], new() { Generation = selected.Generation, Id = 1 });
        Assert.Equal(2u, changed.Topology!.ActiveId);
        Assert.Equal(rotated, state.RequireCurrent([Primary, rotated], changed.Generation).Display);

        var replacement = Secondary with { MonitorInterface = "panel-c" };
        var fallback = state.Update([Primary, replacement], new());
        Assert.True(fallback.Generation > changed.Generation);
        Assert.Equal(1u, fallback.Topology!.ActiveId);
        Assert.Collection(fallback.Topology.Displays, display => Assert.Equal(1u, display.Id));
        var reconnect = state.Update([Primary, Secondary], new());
        Assert.Equal(2u, reconnect.Topology!.Displays[1].Id);
        Assert.Equal(1u, reconnect.Topology.ActiveId);
    }

    [Fact]
    public void NewlyConnectedPrimaryRequiresFreshConsentWhenTheSelectedDisplayDisappears()
    {
        var state = new WindowsSupportDisplayState([Primary, Secondary], allowMultiple: true);
        var start = state.Update([Primary, Secondary], new());
        state.Update([Primary, Secondary], new() { Generation = start.Generation, Id = 2 });
        var newPrimary = Primary with { MonitorInterface = "panel-c" };
        Assert.Throws<IOException>(() => state.Update([newPrimary], new()));
    }

    [Theory]
    [InlineData(0, 0, -1440, -320)]
    [InlineData(32768, 32768, -720, 960)]
    [InlineData(65535, 65535, -1, 2239)]
    public void PortraitMonitorWithNegativeOriginMapsToPhysicalDesktopPixels(int x, int y, int physicalX, int physicalY)
    {
        var state = new WindowsSupportDisplayState([Primary, Secondary], allowMultiple: true);
        var start = state.Update([Primary, Secondary], new());
        var display = state.Update([Primary, Secondary], new() { Generation = start.Generation, Id = 2 });
        var desktop = display.Desktop;
        var (mappedX, mappedY) = display.Display.Bounds.MapPointer(x, y, desktop);
        Assert.Equal(physicalX, desktop.Left + (mappedX * desktop.Width >> 16));
        Assert.Equal(physicalY, desktop.Top + (mappedY * desktop.Height >> 16));
    }
}
