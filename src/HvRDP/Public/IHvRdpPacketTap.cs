namespace HvRDP;

public enum HvRdpPacketDirection : byte
{
    Inbound = 0,
    Outbound = 1,
}

public enum HvRdpPacketLayer : byte
{
    Transport = 0,
    FastPath = 1,
    McsChannel = 2,
    DynamicChannel = 3,
    Rdpgfx = 4,
    FbrSharedMemory = 5,
}

public interface IHvRdpPacketTap
{
    void OnPacket(HvRdpPacketDirection direction, HvRdpPacketLayer layer, string channelOrTag, ReadOnlySpan<byte> payload);
    void OnFrameCommitted(long sequence, int width, int height, ReadOnlySpan<byte> bgraPixels);
}
