using NetRatel.Shared.Contracts.RemoteSupport;

namespace NetRatel.API.Services.RemoteSupport;

internal sealed class RemoteSupportV3AdaptiveQuality
{
    private int _evidence;
    public RemoteSupportV3Quality Current { get; private set; } = RemoteSupportV3Quality.Balanced;

    public void Observe(double roundTripMilliseconds, int jpegBytes)
    {
        var settings = RemoteSupportV3QualitySettings.For(Current);
        var constrained = roundTripMilliseconds >= 350 || jpegBytes > settings.BytesPerSecond / 2;
        var headroom = roundTripMilliseconds <= 160 && jpegBytes <= settings.BytesPerSecond / 5;
        _evidence = constrained ? Math.Min(0, _evidence) - 1 : headroom ? Math.Max(0, _evidence) + 1 : 0;

        if (_evidence <= -2 && Current > RemoteSupportV3Quality.LowBandwidth)
        {
            Current--;
            _evidence = 0;
        }
        if (_evidence >= 6 && Current < RemoteSupportV3Quality.HighClarity)
        {
            Current++;
            _evidence = 0;
        }
        _evidence = Math.Clamp(_evidence, -2, 6);
    }
}
