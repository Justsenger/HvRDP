namespace HvRDP.Memory;

internal struct OutboundCommand
{
    public OutboundCommandKind Kind;
    public ushort Code;
    public ushort X;
    public ushort Y;
    public short DeltaX;
    public short DeltaY;
    public short Wheel;
    public short HorizontalWheel;
    public HvRdpPointerButton Button;
    public bool Extended;
    public bool Down;
    public uint AuxA;
    public uint AuxB;
    public ushort ChannelId;
    public byte[]? Payload;

    public readonly bool IsPureAbsoluteMove =>
        Kind == OutboundCommandKind.AbsolutePointer &&
        Button == HvRdpPointerButton.None &&
        Wheel == 0 && HorizontalWheel == 0;

    public readonly bool IsPureRelativeMove =>
        Kind == OutboundCommandKind.RelativePointer &&
        Button == HvRdpPointerButton.None &&
        Wheel == 0 && HorizontalWheel == 0;
}
