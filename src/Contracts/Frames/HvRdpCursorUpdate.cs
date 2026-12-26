namespace HvRDP;

/// <summary>
/// Pointer cursor shape or visibility update in top-down BGRA32 format.
/// </summary>
public sealed class HvRdpCursorUpdate
{
    private readonly byte[] _bgraPixels;

    /// <summary>Creates a cursor update from BGRA32 pixel data and hotspot coordinates.</summary>
    public HvRdpCursorUpdate(int width, int height, int hotX, int hotY, byte[] bgraPixels)
    {
        Width = width;
        Height = height;
        HotX = hotX;
        HotY = hotY;
        _bgraPixels = bgraPixels;
    }

    /// <summary>Represents a hidden cursor.</summary>
    public static HvRdpCursorUpdate Hidden { get; } = new(0, 0, 0, 0, []);

    /// <summary>Cursor width in pixels.</summary>
    public int Width { get; }
    /// <summary>Cursor height in pixels.</summary>
    public int Height { get; }
    /// <summary>Horizontal hotspot offset in pixels.</summary>
    public int HotX { get; }
    /// <summary>Vertical hotspot offset in pixels.</summary>
    public int HotY { get; }
    /// <summary>Indicates whether the cursor should be hidden.</summary>
    public bool IsHidden => Width == 0 || Height == 0 || _bgraPixels.Length == 0;
    /// <summary>Top-down BGRA32 cursor bitmap.</summary>
    public ReadOnlyMemory<byte> Pixels => _bgraPixels;

    /// <summary>Returns <see langword="true"/> when every pixel in <paramref name="bgra"/> has zero alpha.</summary>
    public static bool IsFullyTransparent(ReadOnlySpan<byte> bgra)
    {
        for (int i = 3; i < bgra.Length; i += 4)
        {
            if (bgra[i] != 0)
                return false;
        }
        return true;
    }
}
