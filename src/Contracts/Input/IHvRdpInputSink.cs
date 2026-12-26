namespace HvRDP;

/// <summary>
/// Keyboard, pointer, and dynamic display layout input sink for an active <see cref="HvRdpSession"/>.
/// </summary>
public interface IHvRdpInputSink
{
    /// <summary>Indicates whether the virtual machine negotiated relative mouse movement support.</summary>
    bool SupportsRelativePointer { get; }
    /// <summary>Indicates whether the virtual machine negotiated Unicode keyboard input support.</summary>
    bool SupportsUnicodeInput { get; }
    /// <summary>Controls whether pointer cursors are reported out-of-band instead of drawn onto CPU frames.</summary>
    bool NativeCursorMode { get; set; }

    /// <summary>Queues a single PC/AT scan-code event.</summary>
    bool SendScanCode(ushort scanCode, bool extended, bool down);
    /// <summary>Queues a batch of PC/AT scan-code events atomically.</summary>
    bool SendScanCodes(ReadOnlySpan<HvRdpKeyEvent> events);
    /// <summary>Queues a UTF-16 code unit keyboard event in enhanced mode.</summary>
    bool SendUnicodeKey(ushort utf16CodeUnit, bool down);
    /// <summary>Queues a hardware <c>Pause/Break</c> scan-code sequence.</summary>
    bool SendPause();
    /// <summary>Synchronizes keyboard lock-key indicator states.</summary>
    bool SynchronizeKeyboard(HvRdpKeyboardToggleState toggles);

    /// <summary>Queues an absolute pointer event in desktop pixel coordinates.</summary>
    bool SendPointer(ushort x, ushort y, HvRdpPointerButton button = HvRdpPointerButton.None, bool down = false, short wheel = 0, short horizontalWheel = 0);
    /// <summary>Queues a relative pointer delta event in enhanced mode.</summary>
    bool SendRelativePointer(short dx, short dy, HvRdpPointerButton button = HvRdpPointerButton.None, bool down = false, short wheel = 0, short horizontalWheel = 0);
    /// <summary>Requests a dynamic desktop resolution and DPI scale change in enhanced mode.</summary>
    bool RequestResize(int width, int height, uint desktopScale = 100);
}
