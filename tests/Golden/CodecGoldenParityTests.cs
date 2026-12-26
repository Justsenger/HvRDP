using System.Buffers;
using System.Buffers.Binary;
using HvRDP.Codecs;

namespace HvRDP.Tests;

/// <summary>
/// Golden SHA-256 zero-byte-error parity suite across all 5 software codecs (<c>RLE</c>, <c>Planar</c>,
/// <c>NSCodec</c>, <c>ClearCodec</c>, and <c>RemoteFX / RFX Progressive</c> including <c>TILE_FIRST</c> + <c>TILE_UPGRADE</c>
/// and reduce-extrapolate IDWT), serialized and replayed through <see cref="HvRdpCaptureFormat"/> (<c>.hvcap</c>).
/// </summary>
[TestClass]
public sealed partial class CodecGoldenParityTests
{
    [TestMethod]
    public void HvcapGoldenSuite_AllFiveSoftwareCodecs_Achieve100PercentSha256ZeroByteErrorParity()
    {
        // Build deterministic wire packets & independently calculated BGRA32 frames for all 5 codec families
        byte[] rlePacket = BuildDeterministicRle16Packet(out byte[] expectedRleBgra);
        byte[] planarPacket = BuildDeterministicPlanarYCoCgRlePacket(out byte[] expectedPlanarBgra);
        byte[] nscPacket = BuildDeterministicNsCodec420RlePacket(out byte[] expectedNscBgra);
        byte[] clearPacket = BuildDeterministicClearCodec3LayerPacket(out byte[] expectedClearBgra);
        (byte[] progFirst, byte[] progUpgrade) = BuildDeterministicProgressiveExtrapolatedUpgradePackets(
            out byte[] expectedProgPass1Bgra,
            out byte[] expectedProgPass2Bgra);
        byte[] rfxPacket = BuildDeterministicClassicRfxRlgr3Packet(out byte[] expectedRfxBgra);

        var doc = new HvRdpCaptureFormat.CaptureDocument(
            Description: "M3 All-5-Codecs Golden SHA-256 Zero-Byte-Error Vector Suite",
            InitialWidth: 64,
            InitialHeight: 64,
            EnhancedMode: true,
            Packets:
            [
                new(HvRdpPacketDirection.Inbound, HvRdpPacketLayer.Transport, "RLE16_16x16", rlePacket),
                new(HvRdpPacketDirection.Inbound, HvRdpPacketLayer.DynamicChannel, "PLANAR_YCOCG_17x9", planarPacket),
                new(HvRdpPacketDirection.Inbound, HvRdpPacketLayer.Transport, "NSCODEC_420_19x11", nscPacket),
                new(HvRdpPacketDirection.Inbound, HvRdpPacketLayer.DynamicChannel, "CLEARCODEC_16x16", clearPacket),
                new(HvRdpPacketDirection.Inbound, HvRdpPacketLayer.DynamicChannel, "PROGRESSIVE_FIRST_64x64", progFirst),
                new(HvRdpPacketDirection.Inbound, HvRdpPacketLayer.DynamicChannel, "PROGRESSIVE_UPGRADE_64x64", progUpgrade),
                new(HvRdpPacketDirection.Inbound, HvRdpPacketLayer.DynamicChannel, "REMOTEFX_RLGR3_64x64", rfxPacket),
            ],
            FrameHashes:
            [
                new(1, 16, 16, HvRdpCaptureFormat.ComputeBgraSha256(expectedRleBgra)),
                new(2, 17, 9, HvRdpCaptureFormat.ComputeBgraSha256(expectedPlanarBgra)),
                new(3, 19, 11, HvRdpCaptureFormat.ComputeBgraSha256(expectedNscBgra)),
                new(4, 16, 16, HvRdpCaptureFormat.ComputeBgraSha256(expectedClearBgra)),
                new(5, 64, 64, HvRdpCaptureFormat.ComputeBgraSha256(expectedProgPass1Bgra)),
                new(6, 64, 64, HvRdpCaptureFormat.ComputeBgraSha256(expectedProgPass2Bgra)),
                new(7, 64, 64, HvRdpCaptureFormat.ComputeBgraSha256(expectedRfxBgra)),
            ]);

        using var ms = new MemoryStream();
        HvRdpCaptureFormat.Write(ms, doc);
        ms.Position = 0;
        HvRdpCaptureFormat.CaptureDocument loaded = HvRdpCaptureFormat.Read(ms);
        Assert.HasCount(7, loaded.Packets);
        Assert.HasCount(7, loaded.FrameHashes);

        // 1) Replay RLE16
        byte[] actualRle = new byte[16 * 16 * 4];
        Assert.IsTrue(new RleBitmapDecoder().TryDecompressToBgra32(loaded.Packets[0].Payload, 16, 16, 16, actualRle, 64, 0, 0, 16, 16, flipVertical: true));
        AssertExactSha256("RLE16", loaded.FrameHashes[0].Sha256, actualRle);

        // 2) Replay Planar YCoCg + RLE + CS (odd dimensions 17x9 exercising SIMD + scalar tail + 2x2 subsample expansion)
        byte[] actualPlanar = new byte[17 * 9 * 4];
        Assert.IsTrue(new PlanarDecoder().TryDecompress(loaded.Packets[1].Payload, 17, 9, actualPlanar, 17 * 4, 0, 0, 17, 9, dstHasAlpha: true, flipVertical: false));
        AssertExactSha256("Planar_YCoCg_RLE_CS", loaded.FrameHashes[1].Sha256, actualPlanar);

        // 3) Replay NSCodec 4:2:0 + RLE (odd dimensions 19x11 exercising roundUp(19,8)=24, roundUp(11,2)=12, SIMD + tail)
        byte[] actualNsc = new byte[19 * 11 * 4];
        Assert.IsTrue(new NsCodecDecoder().TryDecompress(loaded.Packets[2].Payload, 19, 11, actualNsc, 19 * 4, 0, 0, 19, 11, dstHasAlpha: true, flipVertical: false));
        AssertExactSha256("NSCodec_420_RLE", loaded.FrameHashes[2].Sha256, actualNsc);

        // 4) Replay ClearCodec 3-layer (Residual + V-Bar + Raw BGR24 + RLEX)
        byte[] actualClear = new byte[16 * 16 * 4];
        Assert.IsTrue(new ClearCodecDecoder().TryDecompress(loaded.Packets[3].Payload, 16, 16, actualClear, 64, dstHasAlpha: false, 0, 0, 16, 16));
        AssertExactSha256("ClearCodec_3Layer", loaded.FrameHashes[3].Sha256, actualClear);

        // 5 & 6) Replay RFX Progressive extrapolated TILE_FIRST (pass 1) -> TILE_UPGRADE SRL+RAW (pass 2)
        var prog = new ProgressiveDecoder();
        prog.CreateSurfaceContext(0, 64, 64);
        byte[] actualProg = new byte[64 * 64 * 4];
        var invalid = new Region16();
        Assert.IsTrue(prog.TryDecompress(0, frameId: 1, loaded.Packets[4].Payload, actualProg, 256, dstHasAlpha: false, 64, 64, 0, 0, invalid));
        AssertExactSha256("Progressive_Extrapolated_TileFirst", loaded.FrameHashes[4].Sha256, actualProg);

        Assert.IsTrue(prog.TryDecompress(0, frameId: 2, loaded.Packets[5].Payload, actualProg, 256, dstHasAlpha: false, 64, 64, 0, 0, invalid));
        AssertExactSha256("Progressive_Extrapolated_TileUpgrade", loaded.FrameHashes[5].Sha256, actualProg);

        // 7) Replay Classic RemoteFX with RLGR3
        byte[] actualRfx = new byte[64 * 64 * 4];
        Assert.IsTrue(new RemoteFxDecoder().TryDecode(loaded.Packets[6].Payload, actualRfx, 256, dstHasAlpha: false, 64, 64, 0, 0, invalid));
        AssertExactSha256("RemoteFX_RLGR3", loaded.FrameHashes[6].Sha256, actualRfx);
    }

    private static void AssertExactSha256(string codecName, ReadOnlySpan<byte> expectedSha256, ReadOnlySpan<byte> actualPixels)
    {
        byte[] actualSha256 = HvRdpCaptureFormat.ComputeBgraSha256(actualPixels);
        Assert.IsTrue(
            expectedSha256.SequenceEqual(actualSha256),
            $"{codecName} SHA-256 mismatch! Expected={Convert.ToHexString(expectedSha256)}, Actual={Convert.ToHexString(actualSha256)}");
    }

    private static byte[] BuildDeterministicClassicRfxRlgr3Packet(out byte[] expectedBgra)
    {
        // Classic message using RLGR3 (properties entropy = 0x04 << 9 = 0x0800):
        // All-zero high bands + DC LL3[0] (at index 4032): in RL mode (initial k=1), RLGR1 and RLGR3 share identical RL-mode bit syntax!
        short[] yC = new short[4096];
        short[] cbC = new short[4096];
        short[] crC = new short[4096];
        yC[4032] = 24;
        cbC[4032] = -10;
        crC[4032] = 18;

        byte[] yBits = ProgressiveTestEncoder.EncodeRlgr1Simple(yC);
        byte[] cbBits = ProgressiveTestEncoder.EncodeRlgr1Simple(cbC);
        byte[] crBits = ProgressiveTestEncoder.EncodeRlgr1Simple(crC);

        // Compute oracle: differential decode on 4032..4095 propagates [4032] across all 64 LL3 elements, then << (6-1) = << 5, then standard DWT!
        short[] yOr = (short[])yC.Clone();
        short[] cbOr = (short[])cbC.Clone();
        short[] crOr = (short[])crC.Clone();
        short[] temp = new short[4096];
        RfxMathPrimitives.DifferentialDecode(yOr.AsSpan(4032, 64));
        RfxMathPrimitives.DifferentialDecode(cbOr.AsSpan(4032, 64));
        RfxMathPrimitives.DifferentialDecode(crOr.AsSpan(4032, 64));
        RfxMathPrimitives.LeftShiftInPlace(yOr, 5);
        RfxMathPrimitives.LeftShiftInPlace(cbOr, 5);
        RfxMathPrimitives.LeftShiftInPlace(crOr, 5);
        RfxMathPrimitives.Dwt2DDecodeStandard(yOr, temp);
        RfxMathPrimitives.Dwt2DDecodeStandard(cbOr, temp);
        RfxMathPrimitives.Dwt2DDecodeStandard(crOr, temp);

        expectedBgra = new byte[64 * 64 * 4];
        RfxMathPrimitives.YCbCrToBgra64x64(yOr, cbOr, crOr, expectedBgra);

        var w = new ArrayBufferWriter<byte>(256);
        WriteProgBlock(w, 0xCCC0, [0xCA, 0xAC, 0xCC, 0xCA, 0x00, 0x01]);     // WBT_SYNC
        WriteProgBlock(w, 0xCCC1, [0x01, 0x01, 0x00, 0x01]);                 // WBT_CODEC_VERSIONS
        WriteProgBlock(w, 0xCCC2, [0x01, 0x00, 64, 0, 64, 0]);               // WBT_CHANNELS (64x64)
        WriteProgBlock(w, 0xCCC3, [0x01, 0xFF, 0x00, 0x40, 0x00, 0x02, 0x08]); // WBT_CONTEXT (RLGR3 = 0x04 << 9 = 0x0800 -> LE [0x02, 0x08])
        WriteProgBlock(w, 0xCCC4, [0x01, 0x00, 0, 0, 0, 0, 1, 0]);           // WBT_FRAME_BEGIN
        WriteProgBlock(w, 0xCCC6, [0x01, 0x00, 0, 1, 0, 0, 0, 0, 0, 64, 0, 64, 0, 0xC1, 0xCA, 1, 0]); // WBT_REGION

        uint cbtTileLen = (uint)(6 + 13 + yBits.Length + cbBits.Length + crBits.Length);
        var ext = new ArrayBufferWriter<byte>(128);
        Span<byte> eh = ext.GetSpan(2 + 14 + 5 + 19);
        eh[0] = 0x01; eh[1] = 0x00; // codecId=1, channelId=0
        BinaryPrimitives.WriteUInt16LittleEndian(eh[2..4], 0xCAC2); // CBT_TILESET
        BinaryPrimitives.WriteUInt16LittleEndian(eh[4..6], 0);
        BinaryPrimitives.WriteUInt16LittleEndian(eh[6..8], 0);
        eh[8] = 1;    // numQuant = 1
        eh[9] = 0x40; // tileSize = 64
        BinaryPrimitives.WriteUInt16LittleEndian(eh[10..12], 1); // numTiles = 1
        BinaryPrimitives.WriteUInt32LittleEndian(eh[12..16], cbtTileLen);
        for (int i = 0; i < 5; i++) eh[16 + i] = 0x66;
        BinaryPrimitives.WriteUInt16LittleEndian(eh[21..23], 0xCAC3); // CBT_TILE
        BinaryPrimitives.WriteUInt32LittleEndian(eh[23..27], cbtTileLen);
        eh[27] = 0; eh[28] = 0; eh[29] = 0;
        BinaryPrimitives.WriteUInt16LittleEndian(eh[30..32], 0);
        BinaryPrimitives.WriteUInt16LittleEndian(eh[32..34], 0);
        BinaryPrimitives.WriteUInt16LittleEndian(eh[34..36], (ushort)yBits.Length);
        BinaryPrimitives.WriteUInt16LittleEndian(eh[36..38], (ushort)cbBits.Length);
        BinaryPrimitives.WriteUInt16LittleEndian(eh[38..40], (ushort)crBits.Length);
        ext.Advance(40);
        yBits.CopyTo(ext.GetSpan(yBits.Length)); ext.Advance(yBits.Length);
        cbBits.CopyTo(ext.GetSpan(cbBits.Length)); ext.Advance(cbBits.Length);
        crBits.CopyTo(ext.GetSpan(crBits.Length)); ext.Advance(crBits.Length);

        WriteProgBlock(w, 0xCCC7, ext.WrittenSpan); // WBT_EXTENSION
        WriteProgBlock(w, 0xCCC5, [0x01, 0x00]);    // WBT_FRAME_END
        return w.WrittenSpan.ToArray();
    }

    private static void WriteProgBlock(IBufferWriter<byte> writer, ushort type, ReadOnlySpan<byte> body)
    {
        Span<byte> s = writer.GetSpan(6 + body.Length);
        BinaryPrimitives.WriteUInt16LittleEndian(s[0..2], type);
        BinaryPrimitives.WriteUInt32LittleEndian(s[2..6], (uint)(6 + body.Length));
        body.CopyTo(s[6..]);
        writer.Advance(6 + body.Length);
    }

    private static void SetPixel(Span<byte> buf, int width, int x, int y, byte b, byte g, byte r)
    {
        int off = (y * width + x) * 4;
        buf[off + 0] = b;
        buf[off + 1] = g;
        buf[off + 2] = r;
        buf[off + 3] = 0xFF;
    }

    private static byte ClampByte(int v) => v < 0 ? (byte)0 : (v > 255 ? (byte)255 : (byte)v);
}
