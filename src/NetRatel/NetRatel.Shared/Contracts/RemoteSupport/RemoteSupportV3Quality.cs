namespace NetRatel.Shared.Contracts.RemoteSupport;

public enum RemoteSupportV3Quality : byte
{
    Automatic,
    LowBandwidth,
    Balanced,
    HighClarity
}

public readonly record struct RemoteSupportV3QualitySettings(int Width, int Height, long JpegQuality,
    int FramesPerSecond, int BytesPerSecond)
{
    public static RemoteSupportV3QualitySettings For(RemoteSupportV3Quality quality) => quality switch
    {
        RemoteSupportV3Quality.LowBandwidth => new(1280, 720, 55, 5, 160_000),
        RemoteSupportV3Quality.Balanced => new(1600, 900, 70, 8, 375_000),
        RemoteSupportV3Quality.HighClarity => new(1920, 1080, 82, 8, 750_000),
        _ => new(1920, 1080, 70, 5, 1_000_000)
    };
}
