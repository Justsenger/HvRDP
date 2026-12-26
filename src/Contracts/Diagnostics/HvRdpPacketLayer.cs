namespace HvRDP;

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
