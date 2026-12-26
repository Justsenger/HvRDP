namespace HvRDP.Memory;

internal struct OutboundItem
{
    internal enum Operation { Input, DisplayResize, RawChannelWrite, DynamicChannelWrite, ChangeQuality, ReleasePointers }

    public Operation Kind;
    public OutboundCommand Input;
    public int Width;
    public int Height;
    public uint Scale;
    public uint DynamicId;
    public bool Fragment;
    public bool ShowProtocol;
    public ushort ChannelId;
    public byte[]? Payload;

    public static implicit operator OutboundItem(OutboundCommand input) => new() { Input = input };
}
