using System.Buffers;
using System.Buffers.Binary;

namespace HvRDP.Protocol;

internal enum McsDomainPduType : byte
{
    ErectDomainRequest = 1,
    DisconnectProviderUltimatum = 8,
    AttachUserRequest = 10,
    AttachUserConfirm = 11,
    ChannelJoinRequest = 14,
    ChannelJoinConfirm = 15,
    SendDataRequest = 25,
    SendDataIndication = 26,
}

internal readonly record struct McsSendDataIndication(
    ushort InitiatorUserId,
    ushort ChannelId,
    ReadOnlyMemory<byte> Payload);

/// <summary>
/// Sans-I/O T.125 MCS Connect-Initial / Connect-Response, ErectDomain, AttachUser, ChannelJoin,
/// SendDataRequest, SendDataIndication, and DisconnectProviderUltimatum codec (<c>MS-RDPBCGR §2.2.1.3–§2.2.1.8</c>).
/// </summary>
internal static class McsSession
{
    private const byte McsTypeConnectInitial = 101;
    private const byte McsTypeConnectResponse = 102;
    private const ushort McsUserChannelBase = 1001;

    public static byte[] BuildConnectInitialTpkt(ReadOnlySpan<byte> gccConferenceCreateRequest)
    {
        var body = new ArrayBufferWriter<byte>(gccConferenceCreateRequest.Length + 128);

        // callingDomainSelector = { 0x01 }, calledDomainSelector = { 0x01 }, upwardFlag = TRUE
        BerPerCodec.WriteBerOctetString(body, [0x01]);
        BerPerCodec.WriteBerOctetString(body, [0x01]);
        BerPerCodec.WriteBerBoolean(body, true);

        // targetParameters, minimumParameters, maximumParameters
        WriteDomainParameters(body, maxChannelIds: 34, maxUserIds: 2, maxTokenIds: 0, maxMcsPduSize: 65535);
        WriteDomainParameters(body, maxChannelIds: 1, maxUserIds: 1, maxTokenIds: 1, maxMcsPduSize: 1056);
        WriteDomainParameters(body, maxChannelIds: 65535, maxUserIds: 64535, maxTokenIds: 65535, maxMcsPduSize: 65535);

        // userData OCTET STRING
        BerPerCodec.WriteBerOctetString(body, gccConferenceCreateRequest);

        var mcs = new ArrayBufferWriter<byte>(body.WrittenCount + 16);
        BerPerCodec.WriteBerApplicationHeader(mcs, McsTypeConnectInitial, body.WrittenCount);
        var dest = mcs.GetSpan(body.WrittenCount);
        body.WrittenSpan.CopyTo(dest);
        mcs.Advance(body.WrittenCount);

        return TpktFastPathFramer.WrapX224DataTpkt(mcs.WrittenSpan);
    }

    public static bool TryParseConnectResponseTpkt(ReadOnlySpan<byte> tpktFrame, out ServerGccConferenceInfo gccInfo)
    {
        gccInfo = default;
        if (!TpktFastPathFramer.TryUnwrapX224DataTpkt(tpktFrame, out var mcsPayload))
            return false;

        if (!BerPerCodec.TryReadBerApplicationTag(ref mcsPayload, McsTypeConnectResponse, out var seq))
            return false;

        if (!BerPerCodec.TryReadBerEnumerated(ref seq, out byte mcsResult) || mcsResult != 0)
            return false;

        if (!BerPerCodec.TryReadBerInteger(ref seq, out _)) // calledConnectId
            return false;

        if (!TrySkipDomainParameters(ref seq))
            return false;

        if (!BerPerCodec.TryReadBerOctetString(ref seq, out var gccPayload))
            return false;

        return GccConference.TryParseConferenceCreateResponse(gccPayload, out gccInfo);
    }

    public static byte[] BuildErectDomainRequestTpkt()
    {
        // DomainMCSPDU = ErectDomainRequest (1 << 2 = 0x04), subHeight = 0 (PER int: 0x01, 0x00), subInterval = 0 (0x01, 0x00)
        ReadOnlySpan<byte> mcs = [(byte)((byte)McsDomainPduType.ErectDomainRequest << 2), 0x01, 0x00, 0x01, 0x00];
        return TpktFastPathFramer.WrapX224DataTpkt(mcs);
    }

    public static byte[] BuildAttachUserRequestTpkt()
    {
        ReadOnlySpan<byte> mcs = [(byte)((byte)McsDomainPduType.AttachUserRequest << 2)];
        return TpktFastPathFramer.WrapX224DataTpkt(mcs);
    }

    public static bool TryParseAttachUserConfirmTpkt(ReadOnlySpan<byte> tpktFrame, out ushort userChannelId)
    {
        userChannelId = 0;
        if (!TpktFastPathFramer.TryUnwrapX224DataTpkt(tpktFrame, out var s) || s.Length < 2)
            return false;

        byte choice = s[0];
        if ((McsDomainPduType)(choice >> 2) != McsDomainPduType.AttachUserConfirm)
            return false;

        bool initiatorPresent = (choice & 0x02) != 0;
        byte result = s[1];
        if (result != 0)
            return false;

        s = s[2..];
        if (!initiatorPresent)
            return false;

        return BerPerCodec.TryReadPerInteger16(ref s, McsUserChannelBase, out userChannelId);
    }

    public static byte[] BuildChannelJoinRequestTpkt(ushort userChannelId, ushort targetChannelId)
    {
        if (userChannelId < McsUserChannelBase)
            throw new ArgumentOutOfRangeException(nameof(userChannelId));

        Span<byte> mcs = stackalloc byte[5];
        mcs[0] = (byte)((byte)McsDomainPduType.ChannelJoinRequest << 2);
        BinaryPrimitives.WriteUInt16BigEndian(mcs[1..3], (ushort)(userChannelId - McsUserChannelBase));
        BinaryPrimitives.WriteUInt16BigEndian(mcs[3..5], targetChannelId);
        return TpktFastPathFramer.WrapX224DataTpkt(mcs);
    }

    public static bool TryParseChannelJoinConfirmTpkt(ReadOnlySpan<byte> tpktFrame, out ushort joinedChannelId)
    {
        joinedChannelId = 0;
        if (!TpktFastPathFramer.TryUnwrapX224DataTpkt(tpktFrame, out var s) || s.Length < 6)
            return false;

        byte choice = s[0];
        if ((McsDomainPduType)(choice >> 2) != McsDomainPduType.ChannelJoinConfirm)
            return false;

        byte result = s[1];
        if (result != 0)
            return false;

        ushort requested = BinaryPrimitives.ReadUInt16BigEndian(s[4..6]);
        if ((choice & 0x02) != 0 && s.Length >= 8)
            joinedChannelId = BinaryPrimitives.ReadUInt16BigEndian(s[6..8]);
        else
            joinedChannelId = requested;

        return true;
    }

    public static byte[] BuildSendDataRequestTpkt(ushort userChannelId, ushort channelId, ReadOnlySpan<byte> payload)
    {
        if (userChannelId < McsUserChannelBase)
            throw new ArgumentOutOfRangeException(nameof(userChannelId));
        if (payload.Length > 0x3FFF)
            throw new ArgumentOutOfRangeException(nameof(payload), payload.Length, "MCS SendDataRequest payload exceeds 16383 bytes.");

        int perLenSize = payload.Length > 0x7F ? 2 : 1;
        int mcsLen = 6 + perLenSize + payload.Length;
        byte[] tpkt = new byte[7 + mcsLen];
        TpktFastPathFramer.WriteTpktHeader(tpkt, tpkt.Length);
        tpkt[4] = 0x02;
        tpkt[5] = 0xF0;
        tpkt[6] = 0x80;

        Span<byte> mcs = tpkt.AsSpan(7);
        mcs[0] = (byte)((byte)McsDomainPduType.SendDataRequest << 2);
        BinaryPrimitives.WriteUInt16BigEndian(mcs[1..3], (ushort)(userChannelId - McsUserChannelBase));
        BinaryPrimitives.WriteUInt16BigEndian(mcs[3..5], channelId);
        mcs[5] = 0x70; // dataPriority = high (1 << 6 = 0x40) | segmentation = begin|end (0x30) => 0x70

        if (perLenSize == 1)
        {
            mcs[6] = (byte)payload.Length;
            payload.CopyTo(mcs[7..]);
        }
        else
        {
            BinaryPrimitives.WriteUInt16BigEndian(mcs[6..8], (ushort)(0x8000 | payload.Length));
            payload.CopyTo(mcs[8..]);
        }

        return tpkt;
    }

    public static bool TryInspectDomainPduTpkt(
        ReadOnlyMemory<byte> tpktFrame,
        out McsDomainPduType pduType,
        out McsSendDataIndication sendData,
        out ushort disconnectReason)
    {
        pduType = default;
        sendData = default;
        disconnectReason = 0;

        ReadOnlySpan<byte> span = tpktFrame.Span;
        if (!TpktFastPathFramer.TryUnwrapX224DataTpkt(span, out var mcsSpan) || mcsSpan.IsEmpty)
            return false;

        int mcsOffset = span.Length - mcsSpan.Length;
        byte choice = mcsSpan[0];
        pduType = (McsDomainPduType)(choice >> 2);

        if (pduType == McsDomainPduType.DisconnectProviderUltimatum)
        {
            if (mcsSpan.Length >= 2)
                disconnectReason = (ushort)(((choice & 0x01) << 1) | (mcsSpan[1] >> 7));
            return true;
        }

        if (pduType != McsDomainPduType.SendDataIndication)
            return true;

        if (mcsSpan.Length < 7)
            return false;

        ushort initiator = (ushort)(BinaryPrimitives.ReadUInt16BigEndian(mcsSpan[1..3]) + McsUserChannelBase);
        ushort channelId = BinaryPrimitives.ReadUInt16BigEndian(mcsSpan[3..5]);
        // mcsSpan[5] = dataPriority + segmentation

        var rest = mcsSpan[6..];
        int beforePerLen = rest.Length;
        if (!BerPerCodec.TryReadPerLength(ref rest, out ushort payloadLen) || rest.Length < payloadLen)
            return false;

        int perLenConsumed = beforePerLen - rest.Length;
        int payloadStart = mcsOffset + 6 + perLenConsumed;
        sendData = new McsSendDataIndication(initiator, channelId, tpktFrame.Slice(payloadStart, payloadLen));
        return true;
    }

    private static void WriteDomainParameters(
        IBufferWriter<byte> writer,
        uint maxChannelIds,
        uint maxUserIds,
        uint maxTokenIds,
        uint maxMcsPduSize)
    {
        var seq = new ArrayBufferWriter<byte>(32);
        BerPerCodec.WriteBerInteger(seq, maxChannelIds);
        BerPerCodec.WriteBerInteger(seq, maxUserIds);
        BerPerCodec.WriteBerInteger(seq, maxTokenIds);
        BerPerCodec.WriteBerInteger(seq, 1); // numPriorities = 1
        BerPerCodec.WriteBerInteger(seq, 0); // minThroughput = 0
        BerPerCodec.WriteBerInteger(seq, 1); // maxHeight = 1
        BerPerCodec.WriteBerInteger(seq, maxMcsPduSize);
        BerPerCodec.WriteBerInteger(seq, 2); // protocolVersion = 2

        var hdr = writer.GetSpan(1);
        hdr[0] = 0x30;
        writer.Advance(1);
        BerPerCodec.WriteBerLength(writer, seq.WrittenCount);
        var body = writer.GetSpan(seq.WrittenCount);
        seq.WrittenSpan.CopyTo(body);
        writer.Advance(seq.WrittenCount);
    }

    private static bool TrySkipDomainParameters(ref ReadOnlySpan<byte> span)
    {
        if (!BerPerCodec.TryReadBerSequence(ref span, out var body))
            return false;

        for (int i = 0; i < 8; i++)
        {
            if (!BerPerCodec.TryReadBerInteger(ref body, out _))
                return false;
        }
        return true;
    }
}
