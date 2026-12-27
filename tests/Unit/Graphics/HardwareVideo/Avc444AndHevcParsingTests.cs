using HvRDP.Graphics;
using HvRDP.Tests.MultiplexingGfx;
using static System.Buffers.Binary.BinaryPrimitives;
using static HvRDP.Channels.RdpgfxChannel.ChannelInstance;
using static HvRDP.Graphics.RdpgfxCapVersions;
using static HvRDP.Tests.MultiplexingGfx.Check;
using static HvRDP.Tests.MultiplexingGfx.GfxPdu;

namespace HvRDP.Tests.HardwareVideo;

[TestClass]
public sealed class Avc444AndHevcParsingTests
{
    // Distinct rectangles and quality bytes expose slot swaps and misplaced payload boundaries.
    private static ReadOnlySpan<byte> MainMeta => [1, 0, 0, 0, 0, 0, 0, 0, 16, 0, 16, 0, 26, 100];
    private static ReadOnlySpan<byte> AuxMeta =>
    [
        2, 0, 0, 0,
        2, 0, 4, 0, 8, 0, 10, 0,
        9, 0, 7, 0, 15, 0, 16, 0,
        25, 90, 30, 80
    ];
    private static ReadOnlySpan<byte> MainNal => [0, 0, 1, 0x65, 0x80];
    private static ReadOnlySpan<byte> AuxNal => [0, 0, 0, 1, 0x41, 0x80];
    private static ReadOnlySpan<byte> Lengths => [6, 0, 0, 0, 7, 0, 0, 0];
    private static ReadOnlySpan<byte> HevcNals => [0, 0, 1, 0x46, 1, 0x50, 0, 0, 0, 1, 0x26, 1, 0x80];

    private static byte[] Avc(int lc, int mainLength, ReadOnlySpan<byte> blocks)
    {
        byte[] payload = new byte[4 + blocks.Length];
        WriteUInt32LittleEndian(payload, ((uint)lc << 30) | (uint)mainLength);
        blocks.CopyTo(payload.AsSpan(4));
        return payload;
    }

    private static void RejectAvc(byte[] payload, HvRdpErrorCode code = HvRdpErrorCode.ProtocolViolation) =>
        Reject(() => ParseAvc444Stream(payload, out _, out _, out _, out _, out _), code);

    private static void RejectHevc(byte[] payload, uint version = V112) =>
        Reject(() => ParseHevc420Stream(payload, version, out _, out _));

    [TestMethod]
    [DataRow(0, false)]
    [DataRow(3, true)]
    public void DualBlocksHaveIndependentMetadataAndRetainWireMode(int mode, bool expectedFixed)
    {
        byte[] packet = Avc(mode, 19, [.. MainMeta, .. MainNal, .. AuxMeta, .. AuxNal]);
        ParseAvc444Stream(packet, out byte lc, out bool fixedQuality,
            out var rects0, out var main, out var rects1, out var aux);

        Assert.AreEqual((byte)mode, lc);
        Assert.AreEqual(expectedFixed, fixedQuality);
        Assert.AreEqual(new HvRdpRect(0, 0, 16, 16), rects0.Single());
        Assert.HasCount(2, rects1);
        Assert.AreEqual(new HvRdpRect(2, 4, 8, 10), rects1[0]);
        Assert.AreEqual(new HvRdpRect(9, 7, 15, 16), rects1[1]);
        Assert.IsTrue(main.SequenceEqual(MainNal));
        Assert.IsTrue(aux.SequenceEqual(AuxNal));

        ParseAvc444Stream(packet, out byte originalLc, out var first, out var a, out var second, out var b);
        Assert.AreEqual(lc, originalLc);
        CollectionAssert.AreEqual(rects0, first);
        CollectionAssert.AreEqual(rects1, second);
        Assert.IsTrue(main == a && aux == b);
    }

    [TestMethod]
    [DataRow(1)]
    [DataRow(2)]
    public void SingleBlockUsesSlotZeroEvenForAuxiliaryOnly(int mode)
    {
        byte[] packet = mode == 1
            ? Avc(1, 19, [.. MainMeta, .. MainNal])
            : Avc(2, 0, [.. AuxMeta, .. AuxNal]);
        ParseAvc444Stream(packet, out byte lc, out bool fixedQuality,
            out var rects0, out var stream0, out var rects1, out var stream1);

        Assert.AreEqual((byte)mode, lc);
        Assert.IsFalse(fixedQuality);
        Assert.HasCount(mode == 1 ? 1 : 2, rects0);
        Assert.AreEqual(mode == 1 ? 0 : 2, rects0[0].Left);
        Assert.IsTrue(stream0.SequenceEqual(mode == 1 ? MainNal : AuxNal));
        Assert.IsEmpty(rects1);
        Assert.IsTrue(stream1.IsEmpty);
    }

    [TestMethod]
    [DataRow(1, 0)]
    [DataRow(1, 18)]
    [DataRow(1, 20)]
    [DataRow(2, 1)]
    [DataRow(2, 19)]
    [DataRow(2, 20)]
    public void SingleBlockRejectsIncorrectDeclaredMainLength(int mode, int length) =>
        RejectAvc(Avc(mode, length, [.. MainMeta, .. MainNal]));

    [TestMethod]
    [DataRow(0)]
    [DataRow(3)]
    public void DualBlocksCannotBorrowBytesAcrossTheirBoundary(int mode)
    {
        byte[] blocks = [.. MainMeta, .. MainNal, .. AuxMeta, .. AuxNal];
        foreach (int length in new[] { 0, 1, 3, 4, 13, blocks.Length, blocks.Length + 1, 0x3FFFFFFF })
            RejectAvc(Avc(mode, length, blocks));

        for (int i = 0; i < AuxMeta.Length; i++)
            RejectAvc(Avc(mode, 19, blocks.AsSpan(0, 19 + i)));
        RejectAvc(Avc(mode, 19, [.. MainMeta, .. MainNal, 1, 16, 0, 0]), HvRdpErrorCode.QuotaExceeded);
    }

    [TestMethod]
    public void HeaderAndSingleBlockTruncationUseProtocolErrors()
    {
        for (int i = 0; i < 4; i++)
            RejectAvc(new byte[i]);
        for (int i = 0; i < MainMeta.Length; i++)
        {
            RejectAvc(Avc(1, i, MainMeta[..i]));
            RejectAvc(Avc(2, 0, MainMeta[..i]));
        }
        RejectAvc(Avc(1, 4, [1, 16, 0, 0]), HvRdpErrorCode.QuotaExceeded);
    }

    [TestMethod]
    [DataRow(0, true)]
    [DataRow(0, false)]
    [DataRow(3, true)]
    [DataRow(3, false)]
    public void MetadataOnlyBlockDoesNotMoveTheOtherVideo(int mode, bool emptyMain)
    {
        byte[] packet = emptyMain
            ? Avc(mode, 14, [.. MainMeta, .. AuxMeta, .. AuxNal])
            : Avc(mode, 19, [.. MainMeta, .. MainNal, .. AuxMeta]);
        ParseAvc444Stream(packet, out byte lc, out _, out var main, out _, out var aux);

        Assert.AreEqual((byte)mode, lc);
        Assert.IsTrue(emptyMain ? main.IsEmpty : main.SequenceEqual(MainNal));
        Assert.IsTrue(emptyMain ? aux.SequenceEqual(AuxNal) : aux.IsEmpty);
    }

    [TestMethod]
    [DataRow(V112, -1)]
    [DataRow(V113, 0)]
    [DataRow(V113, 1)]
    [DataRow(V115, 0)]
    [DataRow(V115, 1)]
    [DataRow(V113, 2)]
    [DataRow(V115, 128)]
    [DataRow(V115, 255)]
    public void HevcReturnsExactTableSampleAndOptionalRawAttribute(uint version, int attribute)
    {
        byte[] packet = attribute < 0
            ? [.. MainMeta, 8, 0, 0, 0, .. Lengths, .. HevcNals]
            : [.. MainMeta, 8, 0, 0, 0, .. Lengths, (byte)attribute, .. HevcNals];
        ParseHevc420Stream(packet, version, out var rects, out var video, out var lengths,
            out bool present, out byte value);

        Assert.AreEqual(new HvRdpRect(0, 0, 16, 16), rects.Single());
        Assert.AreEqual(attribute >= 0, present);
        Assert.AreEqual((byte)Math.Max(0, attribute), value);
        Assert.IsTrue(lengths.SequenceEqual(Lengths));
        Assert.IsTrue(video.SequenceEqual(HevcNals));
        Assert.IsTrue(lengths == packet.AsSpan(18, 8));
        Assert.IsTrue(video == packet.AsSpan(present ? 27 : 26));

        ParseHevc420Stream(packet, version, out var oldRects, out var oldVideo);
        CollectionAssert.AreEqual(rects, oldRects);
        Assert.IsTrue(video == oldVideo);
    }

    [TestMethod]
    [DataRow(4)]
    [DataRow(2044)]
    [DataRow(2048)]
    public void HevcTableLimitIsInBytesAndInclusive(int size)
    {
        byte[] packet = new byte[8 + size + size / 4];
        WriteInt32LittleEndian(packet.AsSpan(4), size);
        for (int i = 8; i < 8 + size; i += 4)
            WriteUInt32LittleEndian(packet.AsSpan(i), 1);

        ParseHevc420Stream(packet, V112, out var rects, out var video, out var lengths, out _, out _);
        Assert.IsEmpty(rects);
        Assert.AreEqual(size, lengths.Length);
        Assert.AreEqual(size / 4, video.Length);
    }

    [TestMethod]
    [DataRow(0u)]
    [DataRow(1u)]
    [DataRow(3u)]
    [DataRow(6u)]
    [DataRow(2049u)]
    [DataRow(2052u)]
    [DataRow(uint.MaxValue)]
    public void HevcRejectsInvalidTableSize(uint declared)
    {
        byte[] packet = new byte[8 + (declared > 2052 ? 0 : (int)declared)];
        WriteUInt32LittleEndian(packet.AsSpan(4), declared);
        RejectHevc(packet);
    }

    [TestMethod]
    public void HevcRejectsTruncationWrongLayoutAndLengthSumOverflow()
    {
        byte[] packet = [.. MainMeta, 8, 0, 0, 0, .. Lengths, .. HevcNals];
        for (int i = 0; i < packet.Length; i++)
            RejectHevc(packet[..i]);

        RejectHevc([.. packet, 0]);
        RejectHevc(packet, V113);
        RejectHevc(packet, V115);
        RejectHevc([.. MainMeta, 8, 0, 0, 0, .. Lengths, 1, .. HevcNals]);
        // A 32-bit sum would wrap to one and accept the trailing byte.
        RejectHevc([.. MainMeta, 8, 0, 0, 0, 255, 255, 255, 255, 2, 0, 0, 0, 0x80]);
    }

    [TestMethod]
    [DataRow(V113)]
    [DataRow(V115)]
    public void HevcRequiresAttributeEvenWithNoVideo(uint version)
    {
        RejectHevc([.. MainMeta, 4, 0, 0, 0, 0, 0, 0, 0], version);
        RejectHevc([.. MainMeta, 8, 0, 0, 0, .. Lengths, 0, .. HevcNals, 0], version);
    }

    [TestMethod]
    public void MetadataAloneDoesNotReachAnyVideoPipelineEntry()
    {
        using var rig = new GraphicsRig();
        rig.OfferVideo(HvRdpQualityMode.Balanced);
        rig.Confirm(V115, RdpgfxCapsFlags.HevcEnable);
        rig.Receive(
            Wire(RdpgfxCodecIds.Avc420, 16, 16, MainMeta.ToArray()),
            Wire(RdpgfxCodecIds.Avc444, 16, 16, Avc(0, 14, [.. MainMeta, .. AuxMeta])),
            Wire(RdpgfxCodecIds.Avc444V2, 16, 16, Avc(1, 14, MainMeta)),
            Wire(RdpgfxCodecIds.Avc444, 16, 16, Avc(2, 0, AuxMeta)),
            Wire(RdpgfxCodecIds.Avc444V2, 16, 16, Avc(3, 14, [.. MainMeta, .. AuxMeta])),
            Wire(RdpgfxCodecIds.Hevc420, 16, 16, [.. MainMeta, 4, 0, 0, 0, 0, 0, 0, 0, 1]));
        Assert.AreEqual(0u, rig.CodecMask);

        rig.Receive(Wire(RdpgfxCodecIds.Avc420, 16, 16, [.. MainMeta, .. MainNal]));
        Assert.AreEqual(RdpgfxObservedCodecBits.Avc420, rig.CodecMask);
    }

    [TestMethod]
    [DataRow(RdpgfxCodecIds.Avc444, 0)]
    [DataRow(RdpgfxCodecIds.Avc444, 1)]
    [DataRow(RdpgfxCodecIds.Avc444, 2)]
    [DataRow(RdpgfxCodecIds.Avc444, 3)]
    [DataRow(RdpgfxCodecIds.Avc444V2, 0)]
    [DataRow(RdpgfxCodecIds.Avc444V2, 1)]
    [DataRow(RdpgfxCodecIds.Avc444V2, 2)]
    [DataRow(RdpgfxCodecIds.Avc444V2, 3)]
    public void NegotiatedAvc444DispatchesOnlyCompleteBlocks(ushort codec, int lc)
    {
        using var rig = new GraphicsRig();
        rig.OfferVideo(HvRdpQualityMode.Balanced);
        rig.Confirm(V115, 0);
        byte[] blocks = lc switch
        {
            1 => [.. MainMeta, .. MainNal],
            2 => [.. AuxMeta, .. AuxNal],
            _ => [.. MainMeta, .. MainNal, .. AuxMeta, .. AuxNal]
        };
        int length = lc == 2 ? 0 : 19;
        Reject(() => rig.Receive(Wire(codec, 16, 16, Avc(lc, lc == 2 ? 1 : 0, blocks))));
        Assert.AreEqual(0u, rig.CodecMask);
        rig.Receive(Wire(codec, 16, 16, Avc(lc, length, blocks)));
        Assert.AreEqual(RdpgfxObservedCodecBits.Avc444, rig.CodecMask);
    }

    [TestMethod]
    [DataRow(V101, RdpgfxCodecIds.Avc444)]
    [DataRow(V103, RdpgfxCodecIds.Avc444V2)]
    public void MainLengthIncludesTheCountEvenWithZeroRectangles(uint version, ushort codec)
    {
        using var rig = new GraphicsRig();
        rig.OfferVideo(HvRdpQualityMode.Balanced);
        rig.Confirm(version, 0);
        byte[] block = [0, 0, 0, 0, 0, 0, 1, 0x65];

        Reject(() => rig.Receive(Wire(codec, 2, 2, Avc(1, 0, block))));
        Assert.AreEqual(0u, rig.CodecMask);
        rig.Receive(Wire(codec, 2, 2, Avc(1, 8, block)));
        Assert.AreEqual(RdpgfxObservedCodecBits.Avc444, rig.CodecMask);
    }

    [TestMethod]
    public void ChannelRecordsFirstUnknownHevcAttributeOnlyAfterValidation()
    {
        using var rig = new GraphicsRig();
        rig.OfferVideo(HvRdpQualityMode.Balanced);
        rig.Confirm(V113, RdpgfxCapsFlags.HevcEnable);
        static byte[] Picture(byte value) =>
            Wire(RdpgfxCodecIds.Hevc420, 16, 16, [.. MainMeta, 8, 0, 0, 0, .. Lengths, value, .. HevcNals]);

        byte[] invalid = [.. MainMeta, 8, 0, 0, 0, .. Lengths, 0x80, .. HevcNals[..^1]];
        Reject(() => rig.Receive(Wire(RdpgfxCodecIds.Hevc420, 16, 16, invalid)));
        Assert.AreEqual(0u, rig.CodecMask);
        rig.Receive(Picture(0), Picture(1));
        Assert.IsNull(rig.Channel.FirstUnknownHevcFrameAttributes);
        rig.Receive(Picture(2), Picture(0xff));
        Assert.AreEqual((byte)2, rig.Channel.FirstUnknownHevcFrameAttributes);
    }
}
