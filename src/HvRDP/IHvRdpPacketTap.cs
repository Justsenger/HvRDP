namespace HvRDP;

/// <summary>
/// Direction of an observed protocol unit.
/// </summary>
public enum HvRdpPacketDirection : byte
{
    /// <summary>Received from VMMS or the virtual machine.</summary>
    Inbound = 0,
    /// <summary>Sent from the local client.</summary>
    Outbound = 1,
}

/// <summary>
/// Protocol layer at which a packet was observed.
/// </summary>
public enum HvRdpPacketLayer : byte
{
    /// <summary>Outer transport, preconnection, TLS, X.224, or MCS framing.</summary>
    Transport = 0,
    /// <summary>Fast-path input or output PDU.</summary>
    FastPath = 1,
    /// <summary>Static MCS virtual channel payload.</summary>
    McsChannel = 2,
    /// <summary>Dynamic virtual channel payload.</summary>
    DynamicChannel = 3,
    /// <summary>Decompressed <c>rdpgfx</c> graphics command.</summary>
    Rdpgfx = 4,
    /// <summary>Basic session shared-memory frame buffer update.</summary>
    FbrSharedMemory = 5,
}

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
