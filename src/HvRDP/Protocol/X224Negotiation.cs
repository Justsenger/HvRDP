using System.Buffers.Binary;

namespace HvRDP.Protocol;

internal static class RdpNegotiationProtocols
{
    public const uint ProtocolRdp = 0x00000000u;
    public const uint ProtocolSsl = 0x00000001u;
    public const uint ProtocolHybrid = 0x00000002u;
    public const uint ProtocolRdsTls = 0x00000004u;
    public const uint ProtocolHybridEx = 0x00000008u;
}

internal readonly record struct X224ConnectionConfirmResult(
    bool IsSuccess,
    uint SelectedProtocol,
    byte NegotiationFlags,
    uint FailureCode);

/// <summary>
/// Sans-I/O inner X.224 Connection Request / Connection Confirm negotiation (<c>MS-RDPBCGR §2.2.1.1 / §2.2.1.2</c>).
/// Intentionally omits <c>PROTOCOL_HYBRID_EX</c> on VMMS connections and accepts <c>HYBRID</c>, <c>SSL</c>,
/// and standard <c>PROTOCOL_RDP</c> (including <c>li == 6</c> without <c>RDP_NEG_RSP</c> for Linux <c>xrdp</c> guests).
/// </summary>
internal static class X224Negotiation
{
    private const byte TypeRdpNegReq = 0x01;
    private const byte TypeRdpNegRsp = 0x02;
    private const byte TypeRdpNegFailure = 0x03;

    public static byte[] BuildConnectionRequest(uint requestedProtocols = RdpNegotiationProtocols.ProtocolHybrid | RdpNegotiationProtocols.ProtocolSsl)
    {
        // TPKT (4) + X.224 CR fixed (7) + RDP_NEG_REQ (8) = 19 bytes.
        // Never set PROTOCOL_HYBRID_EX when connecting via Hyper-V VMMS.
        requestedProtocols &= ~RdpNegotiationProtocols.ProtocolHybridEx;

        byte[] pdu = new byte[19];
        TpktFastPathFramer.WriteTpktHeader(pdu, 19);

        pdu[4] = 14;   // LI = 19 - 5 = 14
        pdu[5] = 0xE0; // CR | CDT=0
        BinaryPrimitives.WriteUInt16BigEndian(pdu.AsSpan(6, 2), 0); // DST-REF
        BinaryPrimitives.WriteUInt16BigEndian(pdu.AsSpan(8, 2), 0); // SRC-REF
        pdu[10] = 0;   // CLASS 0

        // RDP_NEG_REQ (8 bytes)
        pdu[11] = TypeRdpNegReq;
        pdu[12] = 0x00; // flags
        BinaryPrimitives.WriteUInt16LittleEndian(pdu.AsSpan(13, 2), 8); // length = 8
        BinaryPrimitives.WriteUInt32LittleEndian(pdu.AsSpan(15, 4), requestedProtocols);
        return pdu;
    }

    public static bool TryParseConnectionConfirm(ReadOnlySpan<byte> tpktFrame, out X224ConnectionConfirmResult result)
    {
        result = default;
        if (tpktFrame.Length < 11 || tpktFrame[0] != 0x03)
            return false;

        ushort tpktLen = BinaryPrimitives.ReadUInt16BigEndian(tpktFrame[2..4]);
        if (tpktLen != tpktFrame.Length)
            return false;

        byte li = tpktFrame[4];
        byte code = (byte)(tpktFrame[5] & 0xF0);
        if (code != 0xD0) // X.224 Connection Confirm (0xD0)
            return false;

        if (li < 6 || 5 + li > tpktFrame.Length)
            return false;

        // Legacy/xrdp standard RDP confirm without rdpNegData (li == 6, total 11 bytes).
        if (li == 6 || tpktFrame.Length == 11)
        {
            result = new X224ConnectionConfirmResult(
                IsSuccess: true,
                SelectedProtocol: RdpNegotiationProtocols.ProtocolRdp,
                NegotiationFlags: 0,
                FailureCode: 0);
            return true;
        }

        ReadOnlySpan<byte> ext = tpktFrame[11..(5 + li)];
        if (ext.Length < 8)
            return false;

        byte negType = ext[0];
        byte negFlags = ext[1];
        ushort negLength = BinaryPrimitives.ReadUInt16LittleEndian(ext[2..4]);
        if (negLength != 8)
            return false;

        uint field = BinaryPrimitives.ReadUInt32LittleEndian(ext[4..8]);
        if (negType == TypeRdpNegRsp)
        {
            if (field is not (RdpNegotiationProtocols.ProtocolRdp or RdpNegotiationProtocols.ProtocolSsl or RdpNegotiationProtocols.ProtocolHybrid))
                return false;

            result = new X224ConnectionConfirmResult(
                IsSuccess: true,
                SelectedProtocol: field,
                NegotiationFlags: negFlags,
                FailureCode: 0);
            return true;
        }

        if (negType == TypeRdpNegFailure)
        {
            result = new X224ConnectionConfirmResult(
                IsSuccess: false,
                SelectedProtocol: 0,
                NegotiationFlags: negFlags,
                FailureCode: field);
            return true;
        }

        return false;
    }
}
