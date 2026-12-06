using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using NetRatel.AgentGateway.Contracts.V1;
using NetRatel.Shared.Contracts.RemoteSupport;

namespace NetRatel.Client.Service.RemoteSupport.V3;

internal readonly record struct WindowsDisplayBounds(int Left, int Top, int Width, int Height)
{
    public (int X, int Y) MapPointer(int x, int y, WindowsDisplayBounds desktop) =>
        (MapAxis(x, Left, Width, desktop.Left, desktop.Width), MapAxis(y, Top, Height, desktop.Top, desktop.Height));

    private static int MapAxis(int normalized, int origin, int size, int desktopOrigin, int desktopSize)
    {
        const long units = RemoteSupportV3ControlProtocol.NormalizedMaximum + 1L;
        var pixel = origin - (long)desktopOrigin + normalized * size / units;
        // SendInput addresses the virtual desktop in 65,536 units. Aim at the centre of the physical pixel.
        return (int)((pixel * units + units / 2) / desktopSize);
    }
}

internal sealed record WindowsSupportDisplay(string Device, string? MonitorInterface, WindowsDisplayBounds Bounds,
    bool Primary, uint? Rotation, uint DpiX, uint DpiY);

internal sealed record WindowsSupportDisplaySnapshot(long Generation, WindowsSupportDisplay Display,
    WindowsDisplayBounds Desktop, RemoteSupportV3DisplayTopology? Topology);

internal sealed class WindowsSupportDisplayChangedException() : IOException("The approved display or topology changed.");

/// <summary>One helper's display scope, fixed before local consent. Its caller serializes capture and input updates.</summary>
internal sealed class WindowsSupportDisplayState
{
    private readonly WindowsSupportDisplay[] _approved;
    private WindowsSupportDisplay[]? _observed;
    private WindowsSupportDisplaySnapshot? _snapshot;
    private long _generation;

    public WindowsSupportDisplayState(WindowsSupportDisplay[] initial, bool allowMultiple)
    {
        var primary = RequirePrimary(initial);
        _approved = [primary, .. initial.Where(display => allowMultiple && !display.Primary && display.MonitorInterface is { } identity &&
            initial.Count(other => string.Equals(other.MonitorInterface, identity, StringComparison.OrdinalIgnoreCase)) == 1)
            .Take(RemoteSupportV3Protocol.MaximumDisplays - 1)];
    }

    public int ApprovedCount => _approved.Length;

    public WindowsSupportDisplaySnapshot Update(WindowsSupportDisplay[] observed, RemoteSupportV3DisplaySelection? selection)
    {
        if (selection is null)
        {
            var primary = RequirePrimary(observed);
            if (primary != _approved[0]) throw new IOException("The approved primary display changed.");
            _snapshot = new(1, primary, primary.Bounds, null);
            return _snapshot;
        }

        var current = _snapshot?.Topology;
        var unchanged = current is not null && SameTopology(observed);
        var requestedId = unchanged && selection.Generation == _snapshot!.Generation ? selection.Id : 0;
        if (unchanged && (requestedId == 0 || requestedId == current!.ActiveId)) return _snapshot!;

        var available = FindApprovedDisplays(observed);
        var selected = available.Find(entry => entry.Id == requestedId)
            ?? available.Find(entry => entry.Id == (current?.ActiveId ?? 1))
            ?? available.Find(entry => entry.Display.Primary)
            ?? throw new IOException("No approved primary display remains for fallback.");
        if (unchanged && selected.Id == current!.ActiveId) return _snapshot!;

        var topology = new RemoteSupportV3DisplayTopology { ActiveId = selected.Id };
        topology.Displays.AddRange(available.Select(entry => new RemoteSupportV3Display
        {
            Id = entry.Id, Width = (uint)entry.Display.Bounds.Width, Height = (uint)entry.Display.Bounds.Height,
            Primary = entry.Display.Primary
        }));
        var desktop = GetVirtualBounds(observed);
        _observed = observed;
        _snapshot = new(checked(++_generation), selected.Display, desktop, topology);
        return _snapshot;
    }

    public WindowsSupportDisplaySnapshot RequireCurrent(WindowsSupportDisplay[] observed, long generation)
    {
        if (_snapshot is not { } snapshot || generation != snapshot.Generation ||
            (snapshot.Topology is null ? RequirePrimary(observed) != snapshot.Display : !SameTopology(observed)))
            throw new WindowsSupportDisplayChangedException();
        return snapshot;
    }

    private bool SameTopology(WindowsSupportDisplay[] observed) =>
        _observed is not null && _observed.AsSpan().SequenceEqual(observed);

    private List<ApprovedDisplay> FindApprovedDisplays(WindowsSupportDisplay[] observed)
    {
        var available = new List<ApprovedDisplay>();
        for (var index = 0; index < _approved.Length; index++)
        {
            var approved = _approved[index];
            var matches = observed.Where(display => approved.MonitorInterface is { } identity
                    ? string.Equals(display.MonitorInterface, identity, StringComparison.OrdinalIgnoreCase)
                    : display.Primary && display == approved)
                .Take(2).ToArray();
            if (matches is [var match]) available.Add(new((uint)(index + 1), match));
        }
        return available;
    }

    private static WindowsDisplayBounds GetVirtualBounds(WindowsSupportDisplay[] displays)
    {
        var left = displays.Min(display => display.Bounds.Left);
        var top = displays.Min(display => display.Bounds.Top);
        var width = displays.Max(display => (long)display.Bounds.Left + display.Bounds.Width) - left;
        var height = displays.Max(display => (long)display.Bounds.Top + display.Bounds.Height) - top;
        if (width is <= 0 or > 65536 || height is <= 0 or > 65536)
            throw new IOException("The virtual desktop dimensions are unsupported.");
        return new(left, top, (int)width, (int)height);
    }

    private static WindowsSupportDisplay RequirePrimary(WindowsSupportDisplay[] displays) =>
        displays.FirstOrDefault(display => display.Primary) ?? throw new IOException("The primary display is unavailable.");

    private sealed record ApprovedDisplay(uint Id, WindowsSupportDisplay Display);
}
