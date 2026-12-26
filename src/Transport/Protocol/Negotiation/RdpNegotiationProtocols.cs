namespace HvRDP.Protocol;

internal static class RdpNegotiationProtocols
{
    public const uint ProtocolRdp = 0x00000000u;
    public const uint ProtocolSsl = 0x00000001u;
    public const uint ProtocolHybrid = 0x00000002u;
    public const uint ProtocolRdsTls = 0x00000004u;
    public const uint ProtocolHybridEx = 0x00000008u;
}
