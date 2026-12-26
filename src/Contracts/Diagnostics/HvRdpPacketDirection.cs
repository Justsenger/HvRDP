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
