namespace MQVirtualDesktop;

internal readonly record struct Canvas(string Name, int Width, int Height)
{
    public static Canvas For(string name) => name switch
    {
        "single" => new(name, 1920, 1080),
        "dual" => new(name, Common.CanvasWidth, Common.TileHeight + Common.TileGap * 2 + Common.TaskbarAllowance),
        "quad" => new(name, Common.CanvasWidth, Common.CanvasHeight),
        _ => throw new ArgumentOutOfRangeException(nameof(name))
    };
}
