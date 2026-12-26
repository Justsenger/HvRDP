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
    public ulong DynamicBinding;
    public bool Fragment;
    public bool ShowProtocol;
    public ushort ChannelId;
    public byte[]? Payload;

    // Small acknowledgements travel by value. A queue reset needs no pool ownership transfer.
    [System.Runtime.CompilerServices.InlineArray(64)]
    internal struct SmallPacket
    {
        private byte _first;
    }

    internal SmallPacket Inline;
    internal int InlineLength;

    public static implicit operator OutboundItem(OutboundCommand input) => new() { Input = input };
}
