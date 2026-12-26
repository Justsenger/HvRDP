namespace HvRDP.Graphics;

internal static class RdpgfxObservedCodecBits
{
    public const uint Uncompressed = 0x01u;
    public const uint ClearCodec = 0x02u;
    public const uint Progressive = 0x04u;
    public const uint Planar = 0x08u;
    public const uint CaVideo = 0x10u;
    public const uint Avc420 = 0x20u;
    public const uint Avc444 = 0x40u;
    public const uint Hevc420 = 0x80u;
    public const uint NsCodec = 0x100u;
}
