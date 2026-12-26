namespace HvRDP.Protocol;

internal readonly record struct SurfaceBitsCommand(
    int DestLeft,
    int DestTop,
    int DestRight,
    int DestBottom,
    byte BitsPerPixel,
    byte CodecId,
    int Width,
    int Height,
    ReadOnlyMemory<byte> BitmapData);
