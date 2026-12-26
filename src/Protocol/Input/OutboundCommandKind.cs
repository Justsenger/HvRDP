namespace HvRDP.Memory;

internal enum OutboundCommandKind : byte
{
    ScanCode = 1,
    AbsolutePointer = 2,
    KeyboardSync = 5,
    PauseKey = 6,
    UnicodeKey = 9,
    RelativePointer = 10,
}
