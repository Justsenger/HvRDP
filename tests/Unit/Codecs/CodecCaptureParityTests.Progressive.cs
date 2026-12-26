using System.Buffers;
using System.Buffers.Binary;
using HvRDP.Codecs;

namespace HvRDP.Tests;

public sealed partial class CodecCaptureParityTests
{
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
}
