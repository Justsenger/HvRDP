namespace HvRDP;

public readonly record struct HvRdpConnectedInfo(
    bool EnhancedMode,
    bool SupportsUnicodeInput,
    bool SupportsRelativePointer,
    uint SelectedProtocol);

public readonly record struct HvRdpDisconnectInfo(
    HvRdpErrorCode ErrorCode,
    uint NativeSubCode,
    string? Message,
    bool CancelledByCaller);

public sealed class HvRdpCursorUpdate
{
    private readonly byte[] _bgraPixels;

    public HvRdpCursorUpdate(int width, int height, int hotX, int hotY, byte[] bgraPixels)
    {
        Width = width;
        Height = height;
        HotX = hotX;
        HotY = hotY;
        _bgraPixels = bgraPixels;
    }

    public static HvRdpCursorUpdate Hidden { get; } = new(0, 0, 0, 0, []);

    public int Width { get; }
    public int Height { get; }
    public int HotX { get; }
    public int HotY { get; }
    public bool IsHidden => Width == 0 || Height == 0 || _bgraPixels.Length == 0;
    public ReadOnlyMemory<byte> Pixels => _bgraPixels;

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
