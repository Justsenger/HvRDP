namespace HvRDP;

/// <summary>
/// Negotiated session capabilities reported when connection activation completes.
/// </summary>
/// <param name="EnhancedMode">Indicates whether the session is running in enhanced mode.</param>
/// <param name="SupportsUnicodeInput">Indicates whether fast-path Unicode keyboard events are accepted.</param>
/// <param name="SupportsRelativePointer">Indicates whether relative pointer movement events are accepted.</param>
/// <param name="SelectedProtocol">Inner X.224 security protocol selected by the virtual machine.</param>
public readonly record struct HvRdpConnectedInfo(
    bool EnhancedMode,
    bool SupportsUnicodeInput,
    bool SupportsRelativePointer,
    uint SelectedProtocol);

/// <summary>
/// Final termination details reported when a session disconnects.
/// </summary>
/// <param name="ErrorCode">High-level session error classification.</param>
/// <param name="NativeSubCode">Protocol or server-reported error subcode, or <c>0</c> when none was sent.</param>
/// <param name="Message">Optional diagnostic description.</param>
/// <param name="CancelledByCaller">Indicates whether disconnection was initiated locally by disposing the session.</param>
public readonly record struct HvRdpDisconnectInfo(
    HvRdpErrorCode ErrorCode,
    uint NativeSubCode,
    string? Message,
    bool CancelledByCaller);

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
