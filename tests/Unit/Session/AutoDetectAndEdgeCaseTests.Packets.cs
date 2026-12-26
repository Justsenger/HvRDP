using System.Buffers;
using System.Buffers.Binary;
using System.Text;
using HvRDP.Channels;
using HvRDP.Protocol;

namespace HvRDP.Tests;

public sealed partial class AutoDetectAndEdgeCaseTests
{
    private static ReadOnlySpan<byte> ExtractClientGccUserDataBlocks(ReadOnlySpan<byte> gccReq)
    {
        // Skip Key (1 + 6 = 7 bytes) + connectPDU PER length + fixed 12-byte ConferenceCreateRequest+"Duca" header
        ReadOnlySpan<byte> s = gccReq[7..];
        Assert.IsTrue(BerPerCodec.TryReadPerLength(ref s, out _));
        s = s[12..]; // 0x00, 0x08, 0x00, 0x10, 0x00, 0x01, 0xC0, 0x00, 'D','u','c','a'
        Assert.IsTrue(BerPerCodec.TryReadPerLength(ref s, out ushort userDataLen));
        return s[..userDataLen];
    }

    private delegate void UserDataBlockVisitor(ushort blockType, ReadOnlySpan<byte> body);

    private static void WalkUserDataBlocks(ReadOnlySpan<byte> blocks, UserDataBlockVisitor visitor)
    {
        while (!blocks.IsEmpty)
        {
            Assert.IsGreaterThanOrEqualTo(4, blocks.Length);
            ushort type = BinaryPrimitives.ReadUInt16LittleEndian(blocks[0..2]);
            ushort len = BinaryPrimitives.ReadUInt16LittleEndian(blocks[2..4]);
            Assert.IsGreaterThanOrEqualTo(4, (int)len);
            Assert.IsLessThanOrEqualTo(blocks.Length, len);
            visitor(type, blocks.Slice(4, len - 4));
            blocks = blocks[len..];
        }
    }

    private static byte[] BuildServerGccResponse(uint earlyCaps, ushort ioChannelId, ReadOnlySpan<ushort> staticChannels, ushort messageChannelId)
    {
        var blocks = new ArrayBufferWriter<byte>(128);

        // SC_CORE (0x0C01, 16 bytes)
        Span<byte> scCore = blocks.GetSpan(16);
        scCore[..16].Clear();
        BinaryPrimitives.WriteUInt16LittleEndian(scCore[0..2], 0x0C01);
        BinaryPrimitives.WriteUInt16LittleEndian(scCore[2..4], 16);
        BinaryPrimitives.WriteUInt32LittleEndian(scCore[4..8], 0x00080004u);
        BinaryPrimitives.WriteUInt32LittleEndian(scCore[8..12], RdpNegotiationProtocols.ProtocolHybrid);
        BinaryPrimitives.WriteUInt32LittleEndian(scCore[12..16], earlyCaps);
        blocks.Advance(16);

        // SC_SECURITY (0x0C02, 12 bytes, no Standard RDP encryption)
        Span<byte> scSec = blocks.GetSpan(12);
        scSec[..12].Clear();
        BinaryPrimitives.WriteUInt16LittleEndian(scSec[0..2], 0x0C02);
        BinaryPrimitives.WriteUInt16LittleEndian(scSec[2..4], 12);
        blocks.Advance(12);

        // SC_NET (0x0C03)
        int netLen = 8 + staticChannels.Length * 2;
        if ((netLen & 3) != 0)
            netLen += 2;
        Span<byte> scNet = blocks.GetSpan(netLen);
        scNet[..netLen].Clear();
        BinaryPrimitives.WriteUInt16LittleEndian(scNet[0..2], 0x0C03);
        BinaryPrimitives.WriteUInt16LittleEndian(scNet[2..4], (ushort)netLen);
        BinaryPrimitives.WriteUInt16LittleEndian(scNet[4..6], ioChannelId);
        BinaryPrimitives.WriteUInt16LittleEndian(scNet[6..8], (ushort)staticChannels.Length);
        for (int i = 0; i < staticChannels.Length; i++)
            BinaryPrimitives.WriteUInt16LittleEndian(scNet.Slice(8 + i * 2, 2), staticChannels[i]);
        blocks.Advance(netLen);

        // SC_MCS_MSGCHANNEL (0x0C04, 6 bytes)
        if (messageChannelId != 0)
        {
            Span<byte> scMsg = blocks.GetSpan(6);
            BinaryPrimitives.WriteUInt16LittleEndian(scMsg[0..2], 0x0C04);
            BinaryPrimitives.WriteUInt16LittleEndian(scMsg[2..4], 6);
            BinaryPrimitives.WriteUInt16LittleEndian(scMsg[4..6], messageChannelId);
            blocks.Advance(6);
        }

        return WrapServerGccBlocks(blocks.WrittenSpan);
    }

    private static byte[] BuildServerGccResponseWithRawExtraBlock(ReadOnlySpan<byte> extraBlock)
    {
        var blocks = new ArrayBufferWriter<byte>(32);
        Span<byte> scCore = blocks.GetSpan(8);
        BinaryPrimitives.WriteUInt16LittleEndian(scCore[0..2], 0x0C01);
        BinaryPrimitives.WriteUInt16LittleEndian(scCore[2..4], 8);
        BinaryPrimitives.WriteUInt32LittleEndian(scCore[4..8], 0x00080004u);
        blocks.Advance(8);

        Span<byte> ext = blocks.GetSpan(extraBlock.Length);
        extraBlock.CopyTo(ext);
        blocks.Advance(extraBlock.Length);
        return WrapServerGccBlocks(blocks.WrittenSpan);
    }

    private static byte[] WrapServerGccBlocks(ReadOnlySpan<byte> serverBlocks)
    {
        var pdu = new ArrayBufferWriter<byte>(serverBlocks.Length + 32);
        Span<byte> choice = pdu.GetSpan(3);
        choice[0] = 0x14; // conferenceCreateResponse
        BinaryPrimitives.WriteUInt16BigEndian(choice[1..3], 0x79F3 - 1001); // nodeID (uint16 PER, base 1001)
        pdu.Advance(3);

        // tag (PER integer: length=1, value=1)
        Span<byte> tag = pdu.GetSpan(2);
        tag[0] = 0x01;
        tag[1] = 0x01;
        pdu.Advance(2);

        // result=0, numSets=1, userChoice=0xC0, keyLen=0, "McDn"
        ReadOnlySpan<byte> hdr = [0x00, 0x01, 0xC0, 0x00, (byte)'M', (byte)'c', (byte)'D', (byte)'n'];
        hdr.CopyTo(pdu.GetSpan(hdr.Length));
        pdu.Advance(hdr.Length);

        BerPerCodec.WritePerLength(pdu, serverBlocks.Length);
        serverBlocks.CopyTo(pdu.GetSpan(serverBlocks.Length));
        pdu.Advance(serverBlocks.Length);

        var outer = new ArrayBufferWriter<byte>(pdu.WrittenCount + 16);
        ReadOnlySpan<byte> oid = [0x00, 0x05, 0x00, 0x14, 0x7C, 0x00, 0x01];
        oid.CopyTo(outer.GetSpan(oid.Length));
        outer.Advance(oid.Length);
        BerPerCodec.WritePerLength(outer, pdu.WrittenCount);
        pdu.WrittenSpan.CopyTo(outer.GetSpan(pdu.WrittenCount));
        outer.Advance(pdu.WrittenCount);
        return outer.WrittenSpan.ToArray();
    }

    private static byte[] BuildMcsChannelJoinConfirmTpkt(ushort userChannelId, ushort channelId)
    {
        Span<byte> mcs = stackalloc byte[8];
        mcs[0] = (byte)(((byte)McsDomainPduType.ChannelJoinConfirm << 2) | 0x02);
        mcs[1] = 0x00; // rt-successful
        BinaryPrimitives.WriteUInt16BigEndian(mcs[2..4], (ushort)(userChannelId - 1001));
        BinaryPrimitives.WriteUInt16BigEndian(mcs[4..6], channelId);
        BinaryPrimitives.WriteUInt16BigEndian(mcs[6..8], channelId);
        return TpktFastPathFramer.WrapX224DataTpkt(mcs);
    }

    private static byte[] BuildMcsSendDataIndicationTpkt(ushort initiatorUserId, ushort channelId, ReadOnlySpan<byte> payload)
    {
        byte[] tpkt = McsSession.BuildSendDataRequestTpkt(initiatorUserId, channelId, payload);
        // Flip DomainMCSPDU choice from SendDataRequest (25 << 2) to SendDataIndication (26 << 2)
        tpkt[7] = (byte)((byte)McsDomainPduType.SendDataIndication << 2);
        return tpkt;
    }

    private static byte[] BuildMcsDisconnectProviderUltimatumTpkt(ushort reason)
    {
        byte choice = (byte)(((byte)McsDomainPduType.DisconnectProviderUltimatum << 2) | ((reason >> 1) & 0x01));
        byte second = (byte)((reason & 0x01) << 7);
        return TpktFastPathFramer.WrapX224DataTpkt([choice, second]);
    }

    private static byte[] WrapBasicSec(ushort secFlags, ReadOnlySpan<byte> body)
    {
        byte[] pkt = new byte[4 + body.Length];
        BinaryPrimitives.WriteUInt16LittleEndian(pkt.AsSpan(0, 2), secFlags);
        body.CopyTo(pkt.AsSpan(4));
        return pkt;
    }

    private static byte[] BuildMinimalDemandActivePdu(uint shareId, ushort width, ushort height)
    {
        ReadOnlySpan<byte> src = "RDP\0"u8;
        // Caps: General (24 bytes) + Bitmap (28 bytes) + Input (88 bytes) -> combinedCaps = 4 + 24 + 28 + 88 = 144
        byte[] caps = new byte[4 + 24 + 28 + 88];
        BinaryPrimitives.WriteUInt16LittleEndian(caps.AsSpan(0, 2), 3); // numberCapabilities = 3

        // General (0x0001, len=24)
        BinaryPrimitives.WriteUInt16LittleEndian(caps.AsSpan(4, 2), 0x0001);
        BinaryPrimitives.WriteUInt16LittleEndian(caps.AsSpan(6, 2), 24);

        // Bitmap (0x0002, len=28)
        int bm = 4 + 24;
        BinaryPrimitives.WriteUInt16LittleEndian(caps.AsSpan(bm, 2), 0x0002);
        BinaryPrimitives.WriteUInt16LittleEndian(caps.AsSpan(bm + 2, 2), 28);
        BinaryPrimitives.WriteUInt16LittleEndian(caps.AsSpan(bm + 4, 2), 32);
        BinaryPrimitives.WriteUInt16LittleEndian(caps.AsSpan(bm + 12, 2), width);
        BinaryPrimitives.WriteUInt16LittleEndian(caps.AsSpan(bm + 14, 2), height);

        // Input (0x000D, len=88)
        int inp = bm + 28;
        BinaryPrimitives.WriteUInt16LittleEndian(caps.AsSpan(inp, 2), 0x000D);
        BinaryPrimitives.WriteUInt16LittleEndian(caps.AsSpan(inp + 2, 2), 88);
        BinaryPrimitives.WriteUInt16LittleEndian(caps.AsSpan(inp + 4, 2), 0x01BD); // Scancodes, extended mouse, fast path, Unicode, relative and horizontal wheel

        int totalLen = 6 + 8 + src.Length + caps.Length + 4;
        byte[] pdu = new byte[totalLen];
        BinaryPrimitives.WriteUInt16LittleEndian(pdu.AsSpan(0, 2), (ushort)totalLen);
        BinaryPrimitives.WriteUInt16LittleEndian(pdu.AsSpan(2, 2), 0x0011); // PDUTYPE_DEMANDACTIVEPDU | TS_PROTOCOL_VERSION
        BinaryPrimitives.WriteUInt16LittleEndian(pdu.AsSpan(4, 2), 0x03EA);
        BinaryPrimitives.WriteUInt32LittleEndian(pdu.AsSpan(6, 4), shareId);
        BinaryPrimitives.WriteUInt16LittleEndian(pdu.AsSpan(10, 2), (ushort)src.Length);
        BinaryPrimitives.WriteUInt16LittleEndian(pdu.AsSpan(12, 2), (ushort)caps.Length);
        src.CopyTo(pdu.AsSpan(14));
        caps.CopyTo(pdu.AsSpan(14 + src.Length));
        return pdu;
    }

    private static byte[] BuildServerShareDataPdu(uint shareId, byte pduType2, ReadOnlySpan<byte> body)
    {
        int totalLen = 18 + body.Length;
        byte[] pdu = new byte[totalLen];
        BinaryPrimitives.WriteUInt16LittleEndian(pdu.AsSpan(0, 2), (ushort)totalLen);
        BinaryPrimitives.WriteUInt16LittleEndian(pdu.AsSpan(2, 2), 0x0017); // PDUTYPE_DATAPDU | TS_PROTOCOL_VERSION
        BinaryPrimitives.WriteUInt16LittleEndian(pdu.AsSpan(4, 2), 0x03EA);
        BinaryPrimitives.WriteUInt32LittleEndian(pdu.AsSpan(6, 4), shareId);
        pdu[11] = 1; // STREAM_LOW
        BinaryPrimitives.WriteUInt16LittleEndian(pdu.AsSpan(12, 2), (ushort)(body.Length + 4));
        pdu[14] = pduType2;
        body.CopyTo(pdu.AsSpan(18));
        return pdu;
    }

    private static byte[] BuildDrdynvcCreateRequestTpkt(ushort userCh, ushort drdynvcCh, byte dvcId, string dvcName)
    {
        byte[] nameBytes = Encoding.ASCII.GetBytes(dvcName + "\0");
        byte[] dvcPdu = new byte[2 + nameBytes.Length];
        dvcPdu[0] = 0x10; // CmdCreate (0x01 << 4) | cbId=0 (1-byte ChannelId)
        dvcPdu[1] = dvcId;
        nameBytes.CopyTo(dvcPdu.AsSpan(2));
        return WrapStaticChannelSingleChunkTpkt(userCh, drdynvcCh, dvcPdu);
    }

    private static byte[] BuildDrdynvcZgfxUncompressedTpkt(ushort userCh, ushort drdynvcCh, byte dvcId, ReadOnlySpan<byte> rdpgfxPdu)
    {
        byte[] dvcPdu = new byte[4 + rdpgfxPdu.Length];
        dvcPdu[0] = 0x30; // CmdData (0x03 << 4) | cbId=0
        dvcPdu[1] = dvcId;
        dvcPdu[2] = 0xE0; // ZGFX SINGLE
        dvcPdu[3] = 0x00; // Uncompressed segment
        rdpgfxPdu.CopyTo(dvcPdu.AsSpan(4));
        return WrapStaticChannelSingleChunkTpkt(userCh, drdynvcCh, dvcPdu);
    }

    private static byte[] WrapStaticChannelSingleChunkTpkt(ushort userCh, ushort staticChannelId, ReadOnlySpan<byte> channelPayload)
    {
        byte[] vc = new byte[8 + channelPayload.Length];
        BinaryPrimitives.WriteUInt32LittleEndian(vc.AsSpan(0, 4), (uint)channelPayload.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(vc.AsSpan(4, 4), StaticChannelMux.ChannelFlagFirst | StaticChannelMux.ChannelFlagLast);
        channelPayload.CopyTo(vc.AsSpan(8));
        return BuildMcsSendDataIndicationTpkt(userCh, staticChannelId, vc);
    }

    private static byte[] BuildRdpgfxCapsConfirmPdu(uint version, uint flags)
    {
        byte[] pdu = new byte[20];
        BinaryPrimitives.WriteUInt16LittleEndian(pdu.AsSpan(0, 2), 0x0013); // RDPGFX_CMDID_CAPSCONFIRM
        BinaryPrimitives.WriteUInt32LittleEndian(pdu.AsSpan(4, 4), 20u);
        BinaryPrimitives.WriteUInt32LittleEndian(pdu.AsSpan(8, 4), version);
        BinaryPrimitives.WriteUInt32LittleEndian(pdu.AsSpan(12, 4), 4u);
        BinaryPrimitives.WriteUInt32LittleEndian(pdu.AsSpan(16, 4), flags);
        return pdu;
    }

    private static byte[] BuildRdpgfxCapsResetPdu()
    {
        byte[] pdu = new byte[8];
        BinaryPrimitives.WriteUInt16LittleEndian(pdu.AsSpan(0, 2), 0x001B); // RDPGFX_CMDID_CAPSRESET
        BinaryPrimitives.WriteUInt32LittleEndian(pdu.AsSpan(4, 4), 8u);
        return pdu;
    }

    private static List<(ushort ChannelId, byte[] Payload)> ParseClientMcsSendDataRequests(ReadOnlySpan<byte> wire)
    {
        var list = new List<(ushort, byte[])>();
        while (!wire.IsEmpty)
        {
            Assert.IsTrue(TpktFastPathFramer.TryInspectFrame(wire, out FramedPduHeader hdr, out _, out _));
            Assert.AreEqual(FramedPduKind.Tpkt, hdr.Kind);
            ReadOnlySpan<byte> tpkt = wire[..hdr.TotalLength];
            wire = wire[hdr.TotalLength..];

            Assert.IsTrue(TpktFastPathFramer.TryUnwrapX224DataTpkt(tpkt, out ReadOnlySpan<byte> mcs));
            Assert.AreEqual(McsDomainPduType.SendDataRequest, (McsDomainPduType)(mcs[0] >> 2));
            ushort chId = BinaryPrimitives.ReadUInt16BigEndian(mcs[3..5]);
            ReadOnlySpan<byte> rest = mcs[6..];
            Assert.IsTrue(BerPerCodec.TryReadPerLength(ref rest, out ushort len));
            list.Add((chId, rest[..len].ToArray()));
        }
        return list;
    }
}
