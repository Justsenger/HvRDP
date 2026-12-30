using System.Buffers;
using System.Buffers.Binary;
using HvRDP.Codecs;
using HvRDP.Graphics;
using HvRDP.Memory;

namespace HvRDP.Tests;

[TestClass]
public sealed class SoftwareCodecTests
{
    [TestMethod]
    public void RleBitmapDecoder_Decodes15Bit16Bit24BitAndRunTransitions()
    {
        var decoder = new RleBitmapDecoder();

        // 1) 24-bpp 4x2 bottom-up bitmap exercising:
        // Row 0 (bottom): REGULAR_COLOR_RUN (2 px BGR 0x11,0x22,0x33) + LITE_DITHERED_RUN (1 pair = 2 px: A=0x44,0x55,0x66, B=0x77,0x88,0x99)
        // Row 1 (top): REGULAR_BG_RUN (len=1 -> copies row0[0]) + follow-on REGULAR_BG_RUN (len=2 -> inserts fgPel XOR row0[1], then copies row0[2]) + SPECIAL_WHITE (1 px)
        byte[] rle24 =
        [
            (byte)((0x03 << 5) | 2), 0x11, 0x22, 0x33,               // REGULAR_COLOR_RUN len=2
            (byte)((0x0E << 4) | 1), 0x44, 0x55, 0x66, 0x77, 0x88, 0x99, // LITE_DITHERED_RUN len=1 (2 px)
            (byte)((0x00 << 5) | 1),                                 // REGULAR_BG_RUN len=1 (sets insertFgPel=true)
            (byte)((0x00 << 5) | 2),                                 // Follow-on REGULAR_BG_RUN len=2 (inserts above^WHITE, then 1 above)
            0xFD,                                                    // SPECIAL_WHITE
        ];

        byte[] dst = new byte[4 * 2 * 4];
        Assert.IsTrue(decoder.TryDecompressToBgra32(rle24, 4, 2, 24, dst, 16, 0, 0, 4, 2, flipVertical: true));

        // Top row (y=0 in top-down output = wire row 1):
        // x=0: copy of row0[0] = (0x11, 0x22, 0x33)
        AssertPixel(dst, 16, 0, 0, 0x11, 0x22, 0x33, 0xFF);
        // x=1: row0[1] ^ 0xFFFFFF = (~0x11, ~0x22, ~0x33) = (0xEE, 0xDD, 0xCC)
        AssertPixel(dst, 16, 1, 0, 0xEE, 0xDD, 0xCC, 0xFF);
        // x=2: copy of row0[2] = (0x44, 0x55, 0x66)
        AssertPixel(dst, 16, 2, 0, 0x44, 0x55, 0x66, 0xFF);
        // x=3: SPECIAL_WHITE = (0xFF, 0xFF, 0xFF)
        AssertPixel(dst, 16, 3, 0, 0xFF, 0xFF, 0xFF, 0xFF);

        // Bottom row (y=1 in top-down output = wire row 0):
        AssertPixel(dst, 16, 0, 1, 0x11, 0x22, 0x33, 0xFF);
        AssertPixel(dst, 16, 2, 1, 0x44, 0x55, 0x66, 0xFF);
        AssertPixel(dst, 16, 3, 1, 0x77, 0x88, 0x99, 0xFF);

        // 2) 16-bpp RGB565 bit replication:
        // r5=19, g6=41, b5=7 -> packed = (19 << 11) | (41 << 5) | 7 = 0x9D27
        ushort rgb565 = (19 << 11) | (41 << 5) | 7;
        byte[] rle16 = [(byte)((0x03 << 5) | 1), (byte)(rgb565 & 0xFF), (byte)(rgb565 >> 8)];
        byte[] dst16 = new byte[4];
        Assert.IsTrue(decoder.TryDecompressToBgra32(rle16, 1, 1, 16, dst16, 4, 0, 0, 1, 1));
        AssertPixel(dst16, 4, 0, 0,
            b: (byte)((7 << 3) + (7 >> 2)),
            g: (byte)((41 << 2) | (41 >> 4)),
            r: (byte)((19 << 3) + (19 >> 2)),
            a: 0xFF);

        // 3) 15-bpp RGB555 standard RGB555.c bit expansion:
        ushort rgb555 = (17 << 10) | (9 << 5) | 25;
        byte[] rle15 = [(byte)((0x03 << 5) | 1), (byte)(rgb555 & 0xFF), (byte)(rgb555 >> 8)];
        byte[] dst15 = new byte[4];
        Assert.IsTrue(decoder.TryDecompressToBgra32(rle15, 1, 1, 15, dst15, 4, 0, 0, 1, 1));
        AssertPixel(dst15, 4, 0, 0,
            b: (byte)((25 << 3) + (25 >> 2)),
            g: (byte)((9 << 3) + (9 >> 2)),
            r: (byte)((17 << 3) + (17 >> 2)),
            a: 0xFF);
    }

    [TestMethod]
    public void PlanarDecoder_DecodesRgbRleDeltaAndSubsampledYCoCg()
    {
        var planar = new PlanarDecoder();

        // 1) YCoCg cll=2 (cllShift=1), CS=1 (subsampled), RLE=0, NA=1 (0x2A), 12x4 (exercises SIMD 8-px loop + 4-px scalar tail!)
        byte hdr = 0x20 | 0x08 | 0x02; // NA | CS | cll=2
        int w = 12, h = 4;
        int subW = 6, subH = 2;
        byte[] pkt = new byte[1 + w * h + subW * subH * 2];
        pkt[0] = hdr;
        int off = 1;
        for (int i = 0; i < w * h; i++)
            pkt[off++] = (byte)(80 + (i * 3) % 120); // Y
        for (int i = 0; i < subW * subH; i++)
            pkt[off++] = (byte)(sbyte)(-12 + i * 2); // Co >> 1
        for (int i = 0; i < subW * subH; i++)
            pkt[off++] = (byte)(sbyte)(10 - i);      // Cg >> 1

        byte[] dst = new byte[w * h * 4];
        Assert.IsTrue(planar.TryDecompress(pkt, w, h, dst, w * 4, 0, 0, w, h, dstHasAlpha: false, flipVertical: false));

        // Verify every single pixel against reference scalar conversion.c scalar formula
        for (int y = 0; y < h; y++)
        {
            for (int x = 0; x < w; x++)
            {
                short yVal = pkt[1 + y * w + x];
                int cIdx = (y / 2) * subW + (x / 2);
                short co = (short)(sbyte)(pkt[1 + w * h + cIdx] << 1);
                short cg = (short)(sbyte)(pkt[1 + w * h + subW * subH + cIdx] << 1);
                short t = (short)(yVal - cg);
                byte expR = ClampByte(t - co);
                byte expG = ClampByte(yVal + cg);
                byte expB = ClampByte(t + co);
                AssertPixel(dst, w * 4, x, y, expB, expG, expR, 0xFF);
            }
        }

        // 2) RLE + Delta scanline RGB mode (cll=0, RLE=1, NA=1 -> 0x30), 4x2
        // Each plane: row0 = 1 raw byte + 3 repeat (ctrl = (1<<4)|3 = 0x13, val),
        // row1 = 1 raw delta (+5 => even delta 10 = 0x0A) + 3 repeat (ctrl = 0x13, 0x0A)
        byte[] rleRgb =
        [
            0x30,
            0x13, 100, 0x13, 10, // R: row0=100, row1=105
            0x13, 150, 0x13, 5,  // G: row0=150, odd delta 5 -> -((5>>1)+1) = -3 -> row1=147
            0x13, 200, 0x13, 0,  // B: row0=200, delta 0 -> row1=200
        ];
        byte[] dstRgb = new byte[4 * 2 * 4];
        Assert.IsTrue(planar.TryDecompress(rleRgb, 4, 2, dstRgb, 16, 0, 0, 4, 2, dstHasAlpha: false, flipVertical: false));
        AssertPixel(dstRgb, 16, 2, 0, 200, 150, 100, 0xFF);
        AssertPixel(dstRgb, 16, 2, 1, 200, 147, 105, 0xFF);
    }

    [TestMethod]
    public void NsCodecDecoder_DecodesSubsampledRleAndChromaPlanes()
    {
        var nsc = new NsCodecDecoder();

        // 13x5 subsampled (tempWidth=16, tempHeight=6 -> Y=16*5=80, Co=8*3=24, Cg=8*3=24, A=0 -> 0xFF fill)
        int w = 13, h = 5;
        int tempW = 16, tempH = 6;
        byte cll = 3; // shift = 2
        byte[] yRaw = new byte[tempW * h];
        byte[] coRaw = new byte[(tempW >> 1) * (tempH >> 1)];
        byte[] cgRaw = new byte[(tempW >> 1) * (tempH >> 1)];

        for (int i = 0; i < yRaw.Length; i++)
            yRaw[i] = (byte)(60 + (i * 7) % 140);
        for (int i = 0; i < coRaw.Length; i++)
        {
            coRaw[i] = (byte)(sbyte)(-8 + (i % 15));
            cgRaw[i] = (byte)(sbyte)(6 - (i % 13));
        }

        // RLE-compress Y plane with a run of 10 identical bytes at the start + literal tail
        for (int i = 0; i < 10; i++)
            yRaw[i] = 0x80;
        byte[] yRle = new byte[3 + (yRaw.Length - 10)];
        yRle[0] = 0x80;
        yRle[1] = 0x80;
        yRle[2] = 8; // len - 2 = 8 => 10 bytes
        yRaw.AsSpan(10).CopyTo(yRle.AsSpan(3));

        byte[] pkt = new byte[20 + yRle.Length + coRaw.Length + cgRaw.Length];
        BinaryPrimitives.WriteUInt32LittleEndian(pkt.AsSpan(0, 4), (uint)yRle.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(pkt.AsSpan(4, 4), (uint)coRaw.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(pkt.AsSpan(8, 4), (uint)cgRaw.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(pkt.AsSpan(12, 4), 0u); // Alpha = 0 -> fill 0xFF
        pkt[16] = cll;
        pkt[17] = 1; // ChromaSubsamplingLevel = 1
        yRle.CopyTo(pkt.AsSpan(20));
        coRaw.CopyTo(pkt.AsSpan(20 + yRle.Length));
        cgRaw.CopyTo(pkt.AsSpan(20 + yRle.Length + coRaw.Length));

        byte[] dst = new byte[w * h * 4];
        Assert.IsTrue(nsc.TryDecompress(pkt, w, h, dst, w * 4, 0, 0, w, h, dstHasAlpha: true, flipVertical: true));

        int shift = cll - 1;
        for (int row = 0; row < h; row++)
        {
            int srcY = h - 1 - row;
            for (int x = 0; x < w; x++)
            {
                short yVal = yRaw[srcY * tempW + x];
                short co = (short)(sbyte)(coRaw[(srcY >> 1) * (tempW >> 1) + (x >> 1)] << shift);
                short cg = (short)(sbyte)(cgRaw[(srcY >> 1) * (tempW >> 1) + (x >> 1)] << shift);
                byte expR = ClampByte(yVal + co - cg);
                byte expG = ClampByte(yVal + cg);
                byte expB = ClampByte(yVal - co - cg);
                AssertPixel(dst, w * 4, x, row, expB, expG, expR, 0xFF);
            }
        }
    }

    [TestMethod]
    public void ClearCodecDecoder_ThreeLayers_RlexSubcodec_And_GlyphCacheClamping()
    {
        var clear = new ClearCodecDecoder();

        // Build a 16x16 ClearCodec packet with:
        // - Layer 1: Residual filling 256 pixels with (B=0x10, G=0x20, R=0x30) using 0xFF -> uint16(256) escape
        // - Layer 2: 0 bands
        // - Layer 3: RLEX subcodec at (4, 4) size 4x2 (8 pixels) with 2-color palette [(1,2,3), (4,5,6)]
        byte[] rlexPayload =
        [
            2,                   // paletteCount = 2 -> numBits = Log2(1)+1 = 1
            0x01, 0x02, 0x03,    // palette[0]
            0x04, 0x05, 0x06,    // palette[1]
            // tmp: stopIndex = 1 (bit0), suiteDepth = 1 (bit1) -> tmp = 0x03 -> startIndex = 0, runLen = 6 (palette[0]*6), then suite [0..1] (2 px) = 8 px total!
            0x03, 6,
        ];

        var writer = new ArrayBufferWriter<byte>(128);
        Span<byte> hdr = writer.GetSpan(16);
        hdr[0] = 0x01; // GLYPH_INDEX
        hdr[1] = 0x00; // seqNumber = 0
        BinaryPrimitives.WriteUInt16LittleEndian(hdr[2..4], 42);  // glyphIndex = 42
        BinaryPrimitives.WriteUInt32LittleEndian(hdr[4..8], 6u);  // residualByteCount = 6
        BinaryPrimitives.WriteUInt32LittleEndian(hdr[8..12], 0u); // bandsByteCount = 0
        BinaryPrimitives.WriteUInt32LittleEndian(hdr[12..16], (uint)(13 + rlexPayload.Length));
        writer.Advance(16);

        Span<byte> res = writer.GetSpan(6);
        res[0] = 0x10; res[1] = 0x20; res[2] = 0x30; res[3] = 0xFF;
        BinaryPrimitives.WriteUInt16LittleEndian(res[4..6], 256);
        writer.Advance(6);

        Span<byte> subHdr = writer.GetSpan(13);
        BinaryPrimitives.WriteUInt16LittleEndian(subHdr[0..2], 4); // xStart
        BinaryPrimitives.WriteUInt16LittleEndian(subHdr[2..4], 4); // yStart
        BinaryPrimitives.WriteUInt16LittleEndian(subHdr[4..6], 4); // width
        BinaryPrimitives.WriteUInt16LittleEndian(subHdr[6..8], 2); // height
        BinaryPrimitives.WriteUInt32LittleEndian(subHdr[8..12], (uint)rlexPayload.Length);
        subHdr[12] = 2; // RLEX
        writer.Advance(13);
        rlexPayload.CopyTo(writer.GetSpan(rlexPayload.Length));
        writer.Advance(rlexPayload.Length);

        byte[] surface = new byte[32 * 32 * 4];
        Assert.IsTrue(clear.TryDecompress(writer.WrittenSpan, 16, 16, surface, 32 * 4, dstHasAlpha: false, 0, 0, 32, 32));

        AssertPixel(surface, 32 * 4, 0, 0, 0x10, 0x20, 0x30, 0xFF);
        AssertPixel(surface, 32 * 4, 4, 4, 0x01, 0x02, 0x03, 0xFF); // RLEX run pixel 0
        AssertPixel(surface, 32 * 4, 6, 5, 0x01, 0x02, 0x03, 0xFF); // RLEX suite pixel 0 (idx 6)
        AssertPixel(surface, 32 * 4, 7, 5, 0x04, 0x05, 0x06, 0xFF); // RLEX suite pixel 1 (idx 7)

        // Replay GLYPH_HIT (0x03) at (16, 16)
        byte[] hitPkt = [0x03, 0x01, 42, 0];
        Assert.IsTrue(clear.TryDecompress(hitPkt, 16, 16, surface, 32 * 4, dstHasAlpha: false, 16, 16, 32, 32));
        AssertPixel(surface, 32 * 4, 23, 21, 0x04, 0x05, 0x06, 0xFF);
    }

    [TestMethod, TestCategory("HardwareGpu")]
    [DataRow(true)]
    [DataRow(false)]
    public void D3D11Hybrid_ClearCodecPartialAndCaProgressiveLShapeClip_PreserveGpuOnlyPixelsExact(bool gpuOnly)
    {
        // Lazy readback for ClearCodec (zero residual bytes and GLYPH_INDEX/GLYPH_HIT)
        // and an L-shaped Progressive upload must preserve the yellow GPU-only notch.
        uint codecMask = 0;
        using var compositor = new FrameCompositor();
        using var pipeline = new GfxSurfacePipeline(
            compositor,
            () => { },
            bit => codecMask |= bit,
            softwareCodecs: new GfxSoftwareCodecProvider());
        Assert.IsTrue(pipeline.IsHardwareD3D11);

        using IDisposable gpuSub = pipeline.SubscribeGpuFrames(() => { }, out _);
        Assert.IsTrue(pipeline.ResetGraphics(64, 64, 100));
        Assert.IsTrue(pipeline.CreateSurface(0, 64, 64, GfxSurfacePixelFormat.Xrgb8888));
        pipeline.MapSurfaceToOutput(0, 0, 0, 100);

        // Frame 1: Full-residual ClearCodec filling 64x64 with ocean blue (B=0x6E, G=0x43, R=0x1E)
        byte[] pktInit = new byte[14 + 18 * 4];
        pktInit[0] = 0x00; // glyphFlags
        pktInit[1] = 0x00; // seqNumber
        pktInit[2] = 72;   // residualByteCount = 18 * 4
        for (int i = 0; i < 18; i++)
        {
            pktInit[14 + i * 4 + 0] = 0x6E;
            pktInit[14 + i * 4 + 1] = 0x43;
            pktInit[14 + i * 4 + 2] = 0x1E;
            pktInit[14 + i * 4 + 3] = (byte)(i < 17 ? 240 : 16); // 17*240 + 16 = 4096
        }

        pipeline.StartFrame(1, 1);
        pipeline.WireToSurfaceSoftwareCodec(0, RdpgfxCodecIds.ClearCodec, GfxSurfacePixelFormat.Xrgb8888, new HvRdpRect(0, 0, 64, 64), pktInit);
        _ = pipeline.EndFrame(1, 110);

        // A fill on a current mirror now stays on the CPU. Also exercise true
        // GPU-only changes from a separate surface to retain the hybrid coverage.
        var backend = GpuMemory.Inspect.Read<D3D11Backend>(pipeline, "_backend");
        if (gpuOnly) Assert.IsTrue(pipeline.CreateSurface(1, 64, 64, GfxSurfacePixelFormat.Xrgb8888));
        void Fill(byte blue, byte green, byte red, HvRdpRect rect)
        {
            pipeline.SolidFill(gpuOnly ? (ushort)1 : (ushort)0, blue, green, red, [rect]);
            if (gpuOnly) pipeline.SurfaceToSurface(1, 0, rect, [(rect.Left, rect.Top)]);
        }

        // Frame 2: green [8..32, 8..32] + SurfaceToSurface move -> [24..48, 16..40]
        var greenR = new HvRdpRect(8, 8, 32, 32);
        pipeline.StartFrame(2, 2);
        Fill(0x20, 0xE0, 0x30, greenR);
        pipeline.SurfaceToSurface(0, 0, greenR, [(24, 16)]);
        _ = pipeline.EndFrame(2, 120);

        // Frame 3: ClearCodec residualByteCount=0 + GLYPH_INDEX(1) + 1px V-Bar band at local x=0, y=0..15 in [28..44, 20..36],
        // followed by GLYPH_HIT | GLYPH_INDEX(1) replay to [0..16, 44..60]!
        byte[] pktBand = new byte[16 + 11 + 2 + 16 * 3];
        pktBand[0] = 0x01; // GLYPH_INDEX
        pktBand[1] = 0x01; // seqNumber
        pktBand[2] = 0x01; // glyphIndex = 1
        pktBand[8] = 61;   // bandsByteCount = 11 + 2 + 48
        pktBand[16 + 6] = 15; // yEnd = 15
        pktBand[16 + 8] = 0xAA; pktBand[16 + 9] = 0xBB; pktBand[16 + 10] = 0xCC;
        pktBand[16 + 11] = 0x00; pktBand[16 + 12] = 0x10; // vBarYOn=0, vBarYOff=16
        for (int y = 0; y < 16; y++)
        {
            pktBand[16 + 13 + y * 3 + 0] = 0xAA;
            pktBand[16 + 13 + y * 3 + 1] = 0xBB;
            pktBand[16 + 13 + y * 3 + 2] = 0xCC;
        }

        byte[] pktHit = [0x03, 0x02, 0x01, 0x00];

        pipeline.StartFrame(3, 3);
        pipeline.WireToSurfaceSoftwareCodec(0, RdpgfxCodecIds.ClearCodec, GfxSurfacePixelFormat.Xrgb8888, new HvRdpRect(28, 20, 44, 36), pktBand);
        pipeline.WireToSurfaceSoftwareCodec(0, RdpgfxCodecIds.ClearCodec, GfxSurfacePixelFormat.Xrgb8888, new HvRdpRect(0, 44, 16, 60), pktHit);
        _ = pipeline.EndFrame(3, 130);
        Assert.AreEqual(gpuOnly, backend.HardwareReadbackCount > 0);

        Assert.AreNotEqual(0u, codecMask & RdpgfxObservedCodecBits.ClearCodec);
        Assert.IsTrue(pipeline.SyncGpuToCpuIfNeeded(135));
        using (HvRdpFrame? capCc = compositor.CaptureLatestFrame())
        {
            Assert.IsNotNull(capCc);
            AssertPixel(capCc.Pixels, capCc.Stride, 28, 26, 0xAA, 0xBB, 0xCC, 0xFF); // pBar
            AssertPixel(capCc.Pixels, capCc.Stride, 34, 26, 0x20, 0xE0, 0x30, 0xFF); // pKeep (GPU-only moved green preserved!)
            AssertPixel(capCc.Pixels, capCc.Stride, 0, 50, 0xAA, 0xBB, 0xCC, 0xFF);  // pHitB
            AssertPixel(capCc.Pixels, capCc.Stride, 6, 50, 0x20, 0xE0, 0x30, 0xFF);  // pHitK (GlyphCache not poisoned!)
        }

        // Frame 4: CAPROGRESSIVE L-shaped non-rectangular clip + GPU-only SolidFill yellow notch [32..64, 32..64]
        byte[] redTile = new byte[64 * 64 * 4];
        for (int i = 0; i < 64 * 64; i++)
        {
            redTile[i * 4 + 0] = 0x20;
            redTile[i * 4 + 1] = 0x20;
            redTile[i * 4 + 2] = 0xE8;
            redTile[i * 4 + 3] = 0xFF;
        }

        byte[] progPkt = ProgressiveTestEncoder.EncodeSimpleFrame(
            redTile,
            [new HvRdpRect(0, 0, 64, 32), new HvRdpRect(0, 32, 32, 64)],
            frameIndex: 4);

        int prior = backend.HardwareReadbackCount;
        pipeline.StartFrame(4, 4);
        Fill(0x10, 0xF0, 0xF0, new(32, 32, 64, 64));
        pipeline.WireToSurfaceSoftwareCodec(0, RdpgfxCodecIds.CaProgressive, GfxSurfacePixelFormat.Xrgb8888, new HvRdpRect(0, 0, 64, 64), progPkt);
        _ = pipeline.EndFrame(4, 145);
        Assert.AreEqual(prior + (gpuOnly ? 1 : 0), backend.HardwareReadbackCount);

        Assert.AreNotEqual(0u, codecMask & RdpgfxObservedCodecBits.Progressive);
        Assert.IsTrue(pipeline.SyncGpuToCpuIfNeeded(150));
        using (HvRdpFrame? capProg = compositor.CaptureLatestFrame())
        {
            Assert.IsNotNull(capProg);
            int offRed = 16 * capProg.Stride + 16 * 4;
            Assert.IsGreaterThan((byte)180, capProg.Pixels[offRed + 2]); // Red L-shape R > 180
            Assert.IsLessThan((byte)90, capProg.Pixels[offRed + 1]);     // G < 90
            Assert.IsLessThan((byte)90, capProg.Pixels[offRed + 0]);     // B < 90
            Assert.AreEqual((byte)255, capProg.Pixels[offRed + 3]);

            // Notch at (48, 48) MUST remain exact untouched GPU-only SolidFill yellow (0x10, 0xF0, 0xF0, 0xFF)!
            AssertPixel(capProg.Pixels, capProg.Stride, 48, 48, 0x10, 0xF0, 0xF0, 0xFF);
        }
    }

    private static void AssertPixel(ReadOnlySpan<byte> buf, int stride, int x, int y, byte b, byte g, byte r, byte a)
    {
        int off = y * stride + x * 4;
        Assert.AreEqual(b, buf[off + 0], $"B mismatch at ({x},{y})");
        Assert.AreEqual(g, buf[off + 1], $"G mismatch at ({x},{y})");
        Assert.AreEqual(r, buf[off + 2], $"R mismatch at ({x},{y})");
        Assert.AreEqual(a, buf[off + 3], $"A mismatch at ({x},{y})");
    }

    private static byte ClampByte(int v) => v < 0 ? (byte)0 : (v > 255 ? (byte)255 : (byte)v);
}
