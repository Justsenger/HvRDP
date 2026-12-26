namespace HvRDP;

/// <summary>
/// Optional observer receiving raw protocol packets and committed desktop frames for diagnostics or testing.
/// </summary>
public interface IHvRdpPacketTap
{
    /// <summary>Called synchronously when a packet is sent or received at the indicated protocol layer.</summary>
    void OnPacket(HvRdpPacketDirection direction, HvRdpPacketLayer layer, string channelOrTag, ReadOnlySpan<byte> payload);
    /// <summary>Called when a CPU desktop frame is committed to the frame compositor.</summary>
    void OnFrameCommitted(long sequence, int width, int height, ReadOnlySpan<byte> bgraPixels);
}
