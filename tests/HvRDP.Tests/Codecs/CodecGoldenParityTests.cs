using System.Buffers;
using System.Buffers.Binary;
using HvRDP.Codecs;
using HvRDP.Protocol;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace HvRDP.Tests;

/// <summary>
/// Golden SHA-256 zero-byte-error parity suite across all 5 software codecs (<c>RLE</c>, <c>Planar</c>,
/// <c>NSCodec</c>, <c>ClearCodec</c>, and <c>RemoteFX / RFX Progressive</c> including <c>TILE_FIRST</c> + <c>TILE_UPGRADE</c>
/// and reduce-extrapolate IDWT), serialized and replayed through <see cref="HvRdpCaptureFormat"/> (<c>.hvcap</c>).
/// </summary>
[TestClass]
public sealed class CodecGoldenParityTests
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

    private static byte[] BuildDeterministicRle16Packet(out byte[] expectedBgra)
    {
        // 16x16 16-bpp RGB565 using REGULAR_COLOR_IMAGE (code 0x04, len=0 -> next byte + 32 = 256 pixels -> byte=224)
        ushort[] raw16 = new ushort[256];
        byte[] stream = new byte[2 + 512];
        stream[0] = 0x04 << 5; // REGULAR_COLOR_IMAGE, len=0 escape
        stream[1] = 224;       // 224 + 32 = 256 pixels

        for (int i = 0; i < 256; i++)
        {
            ushort c = (ushort)(((i * 7919) + 0x1357) & 0xFFFF);
            raw16[i] = c;
            BinaryPrimitives.WriteUInt16LittleEndian(stream.AsSpan(2 + i * 2, 2), c);
        }

        expectedBgra = new byte[16 * 16 * 4];
        for (int y = 0; y < 16; y++)
        {
            int srcY = 15 - y; // bottom-up flip
            for (int x = 0; x < 16; x++)
            {
                uint c = raw16[srcY * 16 + x];
                uint r5 = (c >> 11) & 0x1Fu;
                uint g6 = (c >> 5) & 0x3Fu;
                uint b5 = c & 0x1Fu;
                int off = (y * 16 + x) * 4;
                expectedBgra[off + 0] = (byte)Math.Min(255u, (b5 << 3) + (b5 >> 2));
                expectedBgra[off + 1] = (byte)(g6 * 4 + g6 / 16);
                expectedBgra[off + 2] = (byte)Math.Min(255u, (r5 << 3) + (r5 >> 2));
                expectedBgra[off + 3] = 0xFF;
            }
        }

        return stream;
    }

    private static byte[] BuildDeterministicPlanarYCoCgRlePacket(out byte[] expectedBgra)
    {
        // 17x9 YCoCg cll=3 (cllShift=2), CS=1, RLE=1, Alpha=1 (hdr = 0x18 | 0x03 = 0x1B)
        const int w = 17, h = 9;
        const int subW = 9, subH = 5;
        byte[] aPlane = new byte[w * h];
        byte[] yPlane = new byte[w * h];
        byte[] coSub = new byte[subW * subH];
        byte[] cgSub = new byte[subW * subH];

        for (int i = 0; i < w * h; i++)
        {
            aPlane[i] = (byte)(200 + (i % 56));
            yPlane[i] = (byte)(70 + (i * 11) % 130);
        }
        for (int i = 0; i < subW * subH; i++)
        {
            coSub[i] = (byte)(sbyte)(-7 + (i % 15));
            cgSub[i] = (byte)(sbyte)(6 - (i % 13));
        }

        var writer = new ArrayBufferWriter<byte>(1024);
        writer.GetSpan(1)[0] = 0x1B;
        writer.Advance(1);

        WritePlanarRleLiteralPlane(writer, aPlane, w, h);
        WritePlanarRleLiteralPlane(writer, yPlane, w, h);
        WritePlanarRleLiteralPlane(writer, coSub, subW, subH);
        WritePlanarRleLiteralPlane(writer, cgSub, subW, subH);

        expectedBgra = new byte[w * h * 4];
        for (int y = 0; y < h; y++)
        {
            for (int x = 0; x < w; x++)
            {
                short yVal = yPlane[y * w + x];
                int sIdx = (y / 2) * subW + (x / 2);
                short co = (short)(sbyte)(coSub[sIdx] << 2);
                short cg = (short)(sbyte)(cgSub[sIdx] << 2);
                short t = (short)(yVal - cg);
                int off = (y * w + x) * 4;
                // This packet includes the alpha plane, so positive Co adds red.
                expectedBgra[off + 0] = ClampByte(t - co);
                expectedBgra[off + 1] = ClampByte(yVal + cg);
                expectedBgra[off + 2] = ClampByte(t + co);
                expectedBgra[off + 3] = aPlane[y * w + x];
            }
        }

        return writer.WrittenSpan.ToArray();
    }

    private static void WritePlanarRleLiteralPlane(IBufferWriter<byte> writer, ReadOnlySpan<byte> plane, int w, int h)
    {
        for (int y = 0; y < h; y++)
        {
            int x = 0;
            while (x < w)
            {
                int chunk = Math.Min(15, w - x);
                Span<byte> seg = writer.GetSpan(1 + chunk);
                seg[0] = (byte)(chunk << 4); // cRawBytes = chunk, nRunLength = 0
                for (int i = 0; i < chunk; i++)
                {
                    byte cur = plane[y * w + x + i];
                    if (y == 0)
                    {
                        seg[1 + i] = cur;
                    }
                    else
                    {
                        byte prev = plane[(y - 1) * w + x + i];
                        int diff = (sbyte)(cur - prev);
                        seg[1 + i] = diff < 0 ? (byte)(((-diff - 1) << 1) | 1) : (byte)(diff << 1);
                    }
                }
                writer.Advance(1 + chunk);
                x += chunk;
            }
        }
    }

    private static byte[] BuildDeterministicNsCodec420RlePacket(out byte[] expectedBgra)
    {
        const int w = 19, h = 11;
        const int tempW = 24, tempH = 12;
        const byte cll = 2; // shift = 1

        byte[] yPlane = new byte[tempW * h];
        byte[] coPlane = new byte[(tempW >> 1) * (tempH >> 1)];
        byte[] cgPlane = new byte[(tempW >> 1) * (tempH >> 1)];
        byte[] aPlane = new byte[w * h];

        for (int i = 0; i < yPlane.Length; i++)
            yPlane[i] = (byte)(50 + (i * 13) % 160);
        for (int i = 0; i < 12; i++)
            yPlane[i] = 0x77; // compressible run
        for (int i = 0; i < coPlane.Length; i++)
        {
            coPlane[i] = (byte)(sbyte)(-15 + (i * 3) % 30);
            cgPlane[i] = (byte)(sbyte)(14 - (i * 5) % 28);
        }
        for (int i = 0; i < aPlane.Length; i++)
            aPlane[i] = (byte)(180 + (i % 76));

        byte[] yRle = new byte[3 + (yPlane.Length - 12)];
        yRle[0] = 0x77;
        yRle[1] = 0x77;
        yRle[2] = 10; // 10 + 2 = 12
        yPlane.AsSpan(12).CopyTo(yRle.AsSpan(3));

        byte[] pkt = new byte[20 + yRle.Length + coPlane.Length + cgPlane.Length + aPlane.Length];
        BinaryPrimitives.WriteUInt32LittleEndian(pkt.AsSpan(0, 4), (uint)yRle.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(pkt.AsSpan(4, 4), (uint)coPlane.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(pkt.AsSpan(8, 4), (uint)cgPlane.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(pkt.AsSpan(12, 4), (uint)aPlane.Length);
        pkt[16] = cll;
        pkt[17] = 1;

        int pos = 20;
        yRle.CopyTo(pkt.AsSpan(pos)); pos += yRle.Length;
        coPlane.CopyTo(pkt.AsSpan(pos)); pos += coPlane.Length;
        cgPlane.CopyTo(pkt.AsSpan(pos)); pos += cgPlane.Length;
        aPlane.CopyTo(pkt.AsSpan(pos));

        expectedBgra = new byte[w * h * 4];
        for (int y = 0; y < h; y++)
        {
            for (int x = 0; x < w; x++)
            {
                short yVal = yPlane[y * tempW + x];
                short co = (short)(sbyte)(coPlane[(y >> 1) * (tempW >> 1) + (x >> 1)] << 1);
                short cg = (short)(sbyte)(cgPlane[(y >> 1) * (tempW >> 1) + (x >> 1)] << 1);
                int off = (y * w + x) * 4;
                expectedBgra[off + 0] = ClampByte(yVal - co - cg);
                expectedBgra[off + 1] = ClampByte(yVal + cg);
                expectedBgra[off + 2] = ClampByte(yVal + co - cg);
                expectedBgra[off + 3] = aPlane[y * w + x];
            }
        }

        return pkt;
    }

    private static byte[] BuildDeterministicClearCodec3LayerPacket(out byte[] expectedBgra)
    {
        // 16x16 ClearCodec:
        // 1) Residual fills all 256 px with (0x22, 0x33, 0x44)
        // 2) Band at x=2..3, y=1..4 (height=4): col 0 miss (yOn=1,yOff=3 -> 2 BGR px), col 1 SHORT_VBAR_CACHE_HIT(0) with yOn=0
        // 3) Raw BGR24 subcodec (id=0) at (8, 8) size 2x2
        expectedBgra = new byte[16 * 16 * 4];
        for (int i = 0; i < 256; i++)
        {
            expectedBgra[i * 4 + 0] = 0x22;
            expectedBgra[i * 4 + 1] = 0x33;
            expectedBgra[i * 4 + 2] = 0x44;
            expectedBgra[i * 4 + 3] = 0xFF;
        }

        // Apply band col 0 (x=2, y=1..4): bkg=(0x10,0x11,0x12), yOn=1 -> y=1:bkg? Wait: local y=0 (<1) is bkg, local y=1..2 is short pixels, local y=3 is bkg!
        SetPixel(expectedBgra, 16, 2, 1, 0x10, 0x11, 0x12);
        SetPixel(expectedBgra, 16, 2, 2, 0xA1, 0xA2, 0xA3);
        SetPixel(expectedBgra, 16, 2, 3, 0xB1, 0xB2, 0xB3);
        SetPixel(expectedBgra, 16, 2, 4, 0x10, 0x11, 0x12);

        // Apply band col 1 (x=3, y=1..4): SHORT_VBAR_CACHE_HIT(0), yOn=0 -> local y=0..1 short pixels, local y=2..3 bkg!
        SetPixel(expectedBgra, 16, 3, 1, 0xA1, 0xA2, 0xA3);
        SetPixel(expectedBgra, 16, 3, 2, 0xB1, 0xB2, 0xB3);
        SetPixel(expectedBgra, 16, 3, 3, 0x10, 0x11, 0x12);
        SetPixel(expectedBgra, 16, 3, 4, 0x10, 0x11, 0x12);

        // Apply Raw BGR24 2x2 at (8, 8)
        SetPixel(expectedBgra, 16, 8, 8, 0xD0, 0xD1, 0xD2);
        SetPixel(expectedBgra, 16, 9, 8, 0xD3, 0xD4, 0xD5);
        SetPixel(expectedBgra, 16, 8, 9, 0xD6, 0xD7, 0xD8);
        SetPixel(expectedBgra, 16, 9, 9, 0xD9, 0xDA, 0xDB);

        byte[] bands =
        [
            2, 0, 3, 0, 1, 0, 4, 0, 0x10, 0x11, 0x12, // band header (11B)
            0x01, 0x03,                               // miss: yOn=1, yOff=3 (0x0301 LE)
            0xA1, 0xA2, 0xA3, 0xB1, 0xB2, 0xB3,       // 2 BGR pixels (6B)
            0x00, 0x40, 0x00,                         // SHORT_VBAR_CACHE_HIT(0) (0x4000 LE), yOn=0
        ];

        byte[] sub =
        [
            8, 0, 8, 0, 2, 0, 2, 0, 12, 0, 0, 0, 0, // 13B header (subcodecId = 0 Raw BGR24)
            0xD0, 0xD1, 0xD2, 0xD3, 0xD4, 0xD5,
            0xD6, 0xD7, 0xD8, 0xD9, 0xDA, 0xDB,
        ];

        byte[] pkt = new byte[14 + 6 + bands.Length + sub.Length];
        pkt[0] = 0; // flags
        pkt[1] = 0; // seqNumber
        BinaryPrimitives.WriteUInt32LittleEndian(pkt.AsSpan(2, 4), 6u);
        BinaryPrimitives.WriteUInt32LittleEndian(pkt.AsSpan(6, 4), (uint)bands.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(pkt.AsSpan(10, 4), (uint)sub.Length);

        pkt[14] = 0x22; pkt[15] = 0x33; pkt[16] = 0x44; pkt[17] = 0xFF;
        BinaryPrimitives.WriteUInt16LittleEndian(pkt.AsSpan(18, 2), 256);
        bands.CopyTo(pkt.AsSpan(20));
        sub.CopyTo(pkt.AsSpan(20 + bands.Length));
        return pkt;
    }

    private static (byte[] FirstPkt, byte[] UpgradePkt) BuildDeterministicProgressiveExtrapolatedUpgradePackets(
        out byte[] expectedPass1Bgra,
        out byte[] expectedPass2Bgra)
    {
        // Construct an extrapolated (RFX_DWT_REDUCE_EXTRAPOLATE = 0x01) progressive stream:
        // Pass 1 (TILE_FIRST): base quant = 6 across all bands, progQuant[0] = 1 across all bands -> bitPos = 7, shift = 6!
        // Pass 2 (TILE_UPGRADE): quality = 0xFF (progQuant = 0 across all bands) -> bitPos = 6, numBits = 1, shift = 5!
        short[] rawY = new short[4096];
        short[] rawCb = new short[4096];
        short[] rawCr = new short[4096];

        // Populate non-zero coefficients in HL1 (idx 0), LH2 (idx 3280), and LL3 (idx 4015 = DC, 4016 = AC delta)
        rawY[0] = 3; rawY[3280] = -2; rawY[4015] = 18; rawY[4016] = -4;
        rawCb[0] = -1; rawCb[4015] = -8;
        rawCr[0] = 2; rawCr[4015] = 14;

        byte[] yRlgr = ProgressiveTestEncoder.EncodeRlgr1Simple(rawY);
        byte[] cbRlgr = ProgressiveTestEncoder.EncodeRlgr1Simple(rawCb);
        byte[] crRlgr = ProgressiveTestEncoder.EncodeRlgr1Simple(rawCr);

        // Compute exact Pass 1 oracle:
        short[] curY = (short[])rawY.Clone();
        short[] curCb = (short[])rawCb.Clone();
        short[] curCr = (short[])rawCr.Clone();

        RfxMathPrimitives.DifferentialDecode(curY.AsSpan(4015, 81));
        RfxMathPrimitives.DifferentialDecode(curCb.AsSpan(4015, 81));
        RfxMathPrimitives.DifferentialDecode(curCr.AsSpan(4015, 81));

        // shift = (6 + 1) - 1 = 6
        RfxMathPrimitives.LeftShiftInPlace(curY, 6);
        RfxMathPrimitives.LeftShiftInPlace(curCb, 6);
        RfxMathPrimitives.LeftShiftInPlace(curCr, 6);

        short[] dwtY1 = (short[])curY.Clone();
        short[] dwtCb1 = (short[])curCb.Clone();
        short[] dwtCr1 = (short[])curCr.Clone();
        short[] temp = new short[4096];
        RfxMathPrimitives.Dwt2DDecodeExtrapolated(dwtY1, temp);
        RfxMathPrimitives.Dwt2DDecodeExtrapolated(dwtCb1, temp);
        RfxMathPrimitives.Dwt2DDecodeExtrapolated(dwtCr1, temp);

        expectedPass1Bgra = new byte[64 * 64 * 4];
        RfxMathPrimitives.YCbCrToBgra64x64(dwtY1, dwtCb1, dwtCr1, expectedPass1Bgra);

        // Build FirstPkt (SYNC + CONTEXT + FRAME_BEGIN + REGION(extrapolate=1, progQuant=1, TILE_FIRST quality=0) + FRAME_END)
        var w1 = new ArrayBufferWriter<byte>(512);
        WriteProgBlock(w1, 0xCCC0, [0xCA, 0xAC, 0xCC, 0xCA, 0x00, 0x01]); // SYNC
        WriteProgBlock(w1, 0xCCC3, [0x00, 64, 0, 0x01]);                  // CONTEXT (subband diffing)
        WriteProgBlock(w1, 0xCCC1, [0, 0, 0, 0, 1, 0]);                   // FRAME_BEGIN

        uint tileFirstLen = (uint)(6 + 17 + yRlgr.Length + cbRlgr.Length + crRlgr.Length);
        var reg1 = new ArrayBufferWriter<byte>(256);
        Span<byte> rh = reg1.GetSpan(12 + 8 + 5 + 16 + 23);
        rh[0] = 64; // tileSize
        BinaryPrimitives.WriteUInt16LittleEndian(rh[1..3], 1); // numRects = 1
        rh[3] = 1; // numQuant = 1
        rh[4] = 1; // numProgQuant = 1
        rh[5] = 0x01; // RFX_DWT_REDUCE_EXTRAPOLATE
        BinaryPrimitives.WriteUInt16LittleEndian(rh[6..8], 1); // numTiles = 1
        BinaryPrimitives.WriteUInt32LittleEndian(rh[8..12], tileFirstLen);
        // rect (0,0,64,64)
        BinaryPrimitives.WriteUInt16LittleEndian(rh[12..14], 0);
        BinaryPrimitives.WriteUInt16LittleEndian(rh[14..16], 0);
        BinaryPrimitives.WriteUInt16LittleEndian(rh[16..18], 64);
        BinaryPrimitives.WriteUInt16LittleEndian(rh[18..20], 64);
        // quant = 0x66 * 5
        for (int i = 0; i < 5; i++) rh[20 + i] = 0x66;
        // progQuant[0]: quality=50, all nibbles = 1 (0x11 * 15)
        rh[25] = 50;
        for (int i = 0; i < 15; i++) rh[26 + i] = 0x11;
        // TILE_FIRST (0xCCC6)
        int toff = 41;
        BinaryPrimitives.WriteUInt16LittleEndian(rh.Slice(toff, 2), 0xCCC6);
        BinaryPrimitives.WriteUInt32LittleEndian(rh.Slice(toff + 2, 4), tileFirstLen);
        rh[toff + 6] = 0; rh[toff + 7] = 0; rh[toff + 8] = 0; // quantIdx
        BinaryPrimitives.WriteUInt16LittleEndian(rh.Slice(toff + 9, 2), 0);  // xIdx
        BinaryPrimitives.WriteUInt16LittleEndian(rh.Slice(toff + 11, 2), 0); // yIdx
        rh[toff + 13] = 0; // flags
        rh[toff + 14] = 0; // quality idx 0
        BinaryPrimitives.WriteUInt16LittleEndian(rh.Slice(toff + 15, 2), (ushort)yRlgr.Length);
        BinaryPrimitives.WriteUInt16LittleEndian(rh.Slice(toff + 17, 2), (ushort)cbRlgr.Length);
        BinaryPrimitives.WriteUInt16LittleEndian(rh.Slice(toff + 19, 2), (ushort)crRlgr.Length);
        BinaryPrimitives.WriteUInt16LittleEndian(rh.Slice(toff + 21, 2), 0);
        reg1.Advance(toff + 23);
        yRlgr.CopyTo(reg1.GetSpan(yRlgr.Length)); reg1.Advance(yRlgr.Length);
        cbRlgr.CopyTo(reg1.GetSpan(cbRlgr.Length)); reg1.Advance(cbRlgr.Length);
        crRlgr.CopyTo(reg1.GetSpan(crRlgr.Length)); reg1.Advance(crRlgr.Length);

        WriteProgBlock(w1, 0xCCC4, reg1.WrittenSpan);
        WriteProgBlock(w1, 0xCCC2, []); // FRAME_END
        byte[] firstPkt = w1.WrittenSpan.ToArray();

        // Build Pass 2 (TILE_UPGRADE to quality=0xFF => numBits=1, shift=5):
        // With all-zero SRL bytes (64 bytes of 0x00) and RAW bytes = 0xFF (all '1' refinement bits for existing non-zero signs & LL3!),
        // every non-zero non-LL coefficient gets +sign(c)*(1<<5), and every LL3[4015..4095] (81 coeffs) gets +(1<<5) = +32!
        byte[] zeroSrl = new byte[64];
        byte[] onesRaw = new byte[32];
        onesRaw.AsSpan().Fill(0xFF);

        ApplyAllOnesUpgradeRefinement(curY, rawY);
        ApplyAllOnesUpgradeRefinement(curCb, rawCb);
        ApplyAllOnesUpgradeRefinement(curCr, rawCr);

        short[] dwtY2 = (short[])curY.Clone();
        short[] dwtCb2 = (short[])curCb.Clone();
        short[] dwtCr2 = (short[])curCr.Clone();
        RfxMathPrimitives.Dwt2DDecodeExtrapolated(dwtY2, temp);
        RfxMathPrimitives.Dwt2DDecodeExtrapolated(dwtCb2, temp);
        RfxMathPrimitives.Dwt2DDecodeExtrapolated(dwtCr2, temp);

        expectedPass2Bgra = new byte[64 * 64 * 4];
        RfxMathPrimitives.YCbCrToBgra64x64(dwtY2, dwtCb2, dwtCr2, expectedPass2Bgra);

        var w2 = new ArrayBufferWriter<byte>(512);
        WriteProgBlock(w2, 0xCCC1, [1, 0, 0, 0, 1, 0]); // FRAME_BEGIN (frameIndex=1)

        uint tileUpgLen = (uint)(6 + 20 + (zeroSrl.Length + onesRaw.Length) * 3);
        var reg2 = new ArrayBufferWriter<byte>(512);
        Span<byte> rh2 = reg2.GetSpan(12 + 8 + 5 + 26);
        rh2[0] = 64;
        BinaryPrimitives.WriteUInt16LittleEndian(rh2[1..3], 1);
        rh2[3] = 1; // numQuant = 1
        rh2[4] = 0; // numProgQuant = 0 (quality = 0xFF uses full!)
        rh2[5] = 0x01; // extrapolate
        BinaryPrimitives.WriteUInt16LittleEndian(rh2[6..8], 1);
        BinaryPrimitives.WriteUInt32LittleEndian(rh2[8..12], tileUpgLen);
        BinaryPrimitives.WriteUInt16LittleEndian(rh2[12..14], 0);
        BinaryPrimitives.WriteUInt16LittleEndian(rh2[14..16], 0);
        BinaryPrimitives.WriteUInt16LittleEndian(rh2[16..18], 64);
        BinaryPrimitives.WriteUInt16LittleEndian(rh2[18..20], 64);
        for (int i = 0; i < 5; i++) rh2[20 + i] = 0x66;

        int uoff = 25;
        BinaryPrimitives.WriteUInt16LittleEndian(rh2.Slice(uoff, 2), 0xCCC7); // WBT_TILE_UPGRADE
        BinaryPrimitives.WriteUInt32LittleEndian(rh2.Slice(uoff + 2, 4), tileUpgLen);
        rh2[uoff + 6] = 0; rh2[uoff + 7] = 0; rh2[uoff + 8] = 0;
        BinaryPrimitives.WriteUInt16LittleEndian(rh2.Slice(uoff + 9, 2), 0);
        BinaryPrimitives.WriteUInt16LittleEndian(rh2.Slice(uoff + 11, 2), 0);
        rh2[uoff + 13] = 0xFF; // quality = 0xFF (full)
        for (int c = 0; c < 3; c++)
        {
            BinaryPrimitives.WriteUInt16LittleEndian(rh2.Slice(uoff + 14 + c * 4, 2), (ushort)zeroSrl.Length);
            BinaryPrimitives.WriteUInt16LittleEndian(rh2.Slice(uoff + 16 + c * 4, 2), (ushort)onesRaw.Length);
        }
        reg2.Advance(uoff + 26);
        for (int c = 0; c < 3; c++)
        {
            zeroSrl.CopyTo(reg2.GetSpan(zeroSrl.Length)); reg2.Advance(zeroSrl.Length);
            onesRaw.CopyTo(reg2.GetSpan(onesRaw.Length)); reg2.Advance(onesRaw.Length);
        }

        WriteProgBlock(w2, 0xCCC4, reg2.WrittenSpan);
        WriteProgBlock(w2, 0xCCC2, []);
        return (firstPkt, w2.WrittenSpan.ToArray());
    }

    private static void ApplyAllOnesUpgradeRefinement(Span<short> current, ReadOnlySpan<short> initialSign)
    {
        for (int i = 0; i < 4015; i++)
        {
            if (initialSign[i] > 0)
                current[i] = (short)(current[i] + 32);
            else if (initialSign[i] < 0)
                current[i] = (short)(current[i] - 32);
        }
        for (int i = 4015; i < 4096; i++)
            current[i] = (short)(current[i] + 32);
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
