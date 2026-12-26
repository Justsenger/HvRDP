namespace HvRDP.Protocol;

internal readonly record struct LegacyBitmapRectUpdate(
    int DestLeft,
    int DestTop,
    int DestRight,
    int DestBottom,
    int Width,
    int Height,
    int BitsPerPixel,
    bool IsCompressed,
    bool NoCompressionHeader,
    ReadOnlyMemory<byte> BitmapData);
