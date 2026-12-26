namespace HvRDP.Memory;

internal struct OutboundItem
{
    internal enum Operation { Input, DisplayResize, RawChannelWrite, ChangeQuality, ReleasePointers }

    public Operation Kind;
    public OutboundCommand Input;
    public uint AuxA;
    public uint AuxB;
    public ushort ChannelId;
    public byte[]? Payload;

    public static implicit operator OutboundItem(OutboundCommand input) => new() { Input = input };
}
