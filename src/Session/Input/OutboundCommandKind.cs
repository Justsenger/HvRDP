namespace HvRDP.Memory;

internal enum OutboundCommandKind : byte
{
    ScanCode = 1,
    AbsolutePointer = 2,
    DisplayResize = 3,
    ClipboardPayload = 4,
    KeyboardSync = 5,
    PauseKey = 6,
    AudioInputPcm = 7,
    UnicodeKey = 9,
    RelativePointer = 10,
    RawChannelWrite = 20,
    GfxFrameAck = 21,
    ChangeQuality,
    ReleasePointers,
}
