namespace HvRDP;

[Flags]
public enum HvRdpKeyboardToggleState : uint
{
    None = 0,
    ScrollLock = 1,
    NumLock = 2,
    CapsLock = 4,
    KanaLock = 8,
}

public enum HvRdpPointerButton : byte
{
    None = 0,
    Left = 1,
    Right = 2,
    Middle = 4,
    XButton1 = 8,
    XButton2 = 16,
}

public readonly record struct HvRdpKeyEvent(ushort ScanCode, bool Extended, bool Down);

public interface IHvRdpInputSink
{
    bool SupportsRelativePointer { get; }
    bool SupportsUnicodeInput { get; }
    bool NativeCursorMode { get; set; }

    bool SendScanCode(ushort scanCode, bool extended, bool down);
    bool SendScanCodes(ReadOnlySpan<HvRdpKeyEvent> events);
    bool SendUnicodeKey(ushort utf16CodeUnit, bool down);
    bool SendPause();
    bool SynchronizeKeyboard(HvRdpKeyboardToggleState toggles);

    bool SendPointer(ushort x, ushort y, HvRdpPointerButton button = HvRdpPointerButton.None, bool down = false, short wheel = 0, short horizontalWheel = 0);
    bool SendRelativePointer(short dx, short dy, HvRdpPointerButton button = HvRdpPointerButton.None, bool down = false, short wheel = 0, short horizontalWheel = 0);
    bool RequestResize(int width, int height, uint desktopScale = 100);
}
