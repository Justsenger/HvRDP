using System.Buffers;
using System.Buffers.Binary;
using HvRDP.Codecs;

namespace HvRDP.Tests;

internal static class ProgressiveTestEncoder
{
    private const ushort WbtSync = 0xCCC0;
    private const ushort WbtFrameBegin = 0xCCC1;
    private const ushort WbtFrameEnd = 0xCCC2;
    private const ushort WbtContext = 0xCCC3;
    private const ushort WbtRegion = 0xCCC4;
    private const ushort WbtTileSimple = 0xCCC5;

    internal static byte[] EncodeSimpleFrame(
        ReadOnlySpan<byte> bgra64x64,
        ReadOnlySpan<HvRdpRect> clipRects,
        uint frameIndex = 0)
    {
        if (bgra64x64.Length < 64 * 64 * 4)
            throw new ArgumentException("Expected 64x64 BGRA32 tile.", nameof(bgra64x64));

        // Forward RGB -> YCbCr (11.5 fixed point) + Forward 2D 5/3 DWT + Uniform quant=6 (shift=0 after encode >>0, decode <<5? No: quant=6 -> decode shift = 6-1 = 5, so forward encode divides by 32!)
        short[] yCoeff = new short[4096];
        short[] cbCoeff = new short[4096];
        short[] crCoeff = new short[4096];
        short[] temp = new short[4096];

        for (int i = 0; i < 4096; i++)
        {
            int b = bgra64x64[i * 4 + 0];
            int g = bgra64x64[i * 4 + 1];
            int r = bgra64x64[i * 4 + 2];

            // ICT forward transform (11.5 fixed-point, Y offset by -128*32 = -4096):
            int y = ((19595 * r + 38470 * g + 7471 * b) >> 11) - 4096;
            int cb = ((-11056 * r - 21712 * g + 32768 * b) >> 11);
            int cr = ((32768 * r - 27440 * g - 5328 * b) >> 11);

            yCoeff[i] = RfxMathPrimitives.ClampI16(y);
            cbCoeff[i] = RfxMathPrimitives.ClampI16(cb);
            crCoeff[i] = RfxMathPrimitives.ClampI16(cr);
        }

        ForwardDwt2DStandard(yCoeff, temp);
        ForwardDwt2DStandard(cbCoeff, temp);
        ForwardDwt2DStandard(crCoeff, temp);

        // Pre-shift 11.5 fixed-point DWT coefficients right by 5 bits to match quantizer nibble 6.
        QuantizeRightShift5(yCoeff);
        QuantizeRightShift5(cbCoeff);
        QuantizeRightShift5(crCoeff);

        RfxMathPrimitives.DifferentialEncode(yCoeff.AsSpan(4032, 64));
        RfxMathPrimitives.DifferentialEncode(cbCoeff.AsSpan(4032, 64));
        RfxMathPrimitives.DifferentialEncode(crCoeff.AsSpan(4032, 64));

        byte[] yRlgr = EncodeRlgr1Simple(yCoeff);
        byte[] cbRlgr = EncodeRlgr1Simple(cbCoeff);
        byte[] crRlgr = EncodeRlgr1Simple(crCoeff);

        var writer = new ArrayBufferWriter<byte>(512 + yRlgr.Length + cbRlgr.Length + crRlgr.Length);

        // 1) WBT_SYNC (12 bytes)
        Span<byte> s = writer.GetSpan(12);
        BinaryPrimitives.WriteUInt16LittleEndian(s[0..2], WbtSync);
        BinaryPrimitives.WriteUInt32LittleEndian(s[2..6], 12u);
        BinaryPrimitives.WriteUInt32LittleEndian(s[6..10], 0xCACCACCAu);
        BinaryPrimitives.WriteUInt16LittleEndian(s[10..12], 0x0100);
        writer.Advance(12);

        // 2) WBT_CONTEXT (10 bytes)
        s = writer.GetSpan(10);
        BinaryPrimitives.WriteUInt16LittleEndian(s[0..2], WbtContext);
        BinaryPrimitives.WriteUInt32LittleEndian(s[2..6], 10u);
        s[6] = 0; // ctxId
        BinaryPrimitives.WriteUInt16LittleEndian(s[7..9], 64); // tileSize
        s[9] = 0; // flags (no extrapolate)
        writer.Advance(10);

        // 3) WBT_FRAME_BEGIN (12 bytes)
        s = writer.GetSpan(12);
        BinaryPrimitives.WriteUInt16LittleEndian(s[0..2], WbtFrameBegin);
        BinaryPrimitives.WriteUInt32LittleEndian(s[2..6], 12u);
        BinaryPrimitives.WriteUInt32LittleEndian(s[6..10], frameIndex);
        BinaryPrimitives.WriteUInt16LittleEndian(s[10..12], 1); // regionCount = 1
        writer.Advance(12);

        // 4) WBT_REGION
        ushort numRects = (ushort)clipRects.Length;
        uint tileBlockLen = (uint)(6 + 16 + yRlgr.Length + cbRlgr.Length + crRlgr.Length);
        uint regionLen = (uint)(6 + 12 + numRects * 8 + 5 + tileBlockLen);

        s = writer.GetSpan(18 + numRects * 8 + 5 + 22);
        BinaryPrimitives.WriteUInt16LittleEndian(s[0..2], WbtRegion);
        BinaryPrimitives.WriteUInt32LittleEndian(s[2..6], regionLen);
        s[6] = 64; // tileSize
        BinaryPrimitives.WriteUInt16LittleEndian(s[7..9], numRects);
        s[9] = 1;  // numQuant = 1
        s[10] = 0; // numProgQuant = 0
        s[11] = 0; // flags = 0 (standard non-extrapolated DWT)
        BinaryPrimitives.WriteUInt16LittleEndian(s[12..14], 1); // numTiles = 1
        BinaryPrimitives.WriteUInt32LittleEndian(s[14..18], tileBlockLen);

        int off = 18;
        for (int i = 0; i < numRects; i++)
        {
            BinaryPrimitives.WriteUInt16LittleEndian(s.Slice(off, 2), (ushort)clipRects[i].Left);
            BinaryPrimitives.WriteUInt16LittleEndian(s.Slice(off + 2, 2), (ushort)clipRects[i].Top);
            BinaryPrimitives.WriteUInt16LittleEndian(s.Slice(off + 4, 2), (ushort)clipRects[i].Width);
            BinaryPrimitives.WriteUInt16LittleEndian(s.Slice(off + 6, 2), (ushort)clipRects[i].Height);
            off += 8;
        }

        // 1 quant entry (all nibbles = 6 -> 0x66 * 5)
        for (int i = 0; i < 5; i++)
            s[off++] = 0x66;

        // WBT_TILE_SIMPLE header (6 + 16 = 22 bytes)
        BinaryPrimitives.WriteUInt16LittleEndian(s.Slice(off, 2), WbtTileSimple);
        BinaryPrimitives.WriteUInt32LittleEndian(s.Slice(off + 2, 4), tileBlockLen);
        s[off + 6] = 0; // quantIdxY
        s[off + 7] = 0; // quantIdxCb
        s[off + 8] = 0; // quantIdxCr
        BinaryPrimitives.WriteUInt16LittleEndian(s.Slice(off + 9, 2), 0);  // xIdx
        BinaryPrimitives.WriteUInt16LittleEndian(s.Slice(off + 11, 2), 0); // yIdx
        s[off + 13] = 0; // flags
        BinaryPrimitives.WriteUInt16LittleEndian(s.Slice(off + 14, 2), (ushort)yRlgr.Length);
        BinaryPrimitives.WriteUInt16LittleEndian(s.Slice(off + 16, 2), (ushort)cbRlgr.Length);
        BinaryPrimitives.WriteUInt16LittleEndian(s.Slice(off + 18, 2), (ushort)crRlgr.Length);
        BinaryPrimitives.WriteUInt16LittleEndian(s.Slice(off + 20, 2), 0); // tailLen
        writer.Advance(off + 22);

        yRlgr.CopyTo(writer.GetSpan(yRlgr.Length));
        writer.Advance(yRlgr.Length);
        cbRlgr.CopyTo(writer.GetSpan(cbRlgr.Length));
        writer.Advance(cbRlgr.Length);
        crRlgr.CopyTo(writer.GetSpan(crRlgr.Length));
        writer.Advance(crRlgr.Length);

        // 5) WBT_FRAME_END (6 bytes)
        s = writer.GetSpan(6);
        BinaryPrimitives.WriteUInt16LittleEndian(s[0..2], WbtFrameEnd);
        BinaryPrimitives.WriteUInt32LittleEndian(s[2..6], 6u);
        writer.Advance(6);

        return writer.WrittenSpan.ToArray();
    }

    private static void QuantizeRightShift5(Span<short> buf)
    {
        for (int i = 0; i < buf.Length; i++)
            buf[i] = (short)((buf[i] + 16) >> 5);
    }

    private static void ForwardDwt2DStandard(Span<short> buffer, Span<short> dwt)
    {
        ForwardDwt2DBlock(buffer, dwt, 32);
        ForwardDwt2DBlock(buffer[3072..], dwt, 16);
        ForwardDwt2DBlock(buffer[3840..], dwt, 8);
    }

    private static void ForwardDwt2DBlock(Span<short> buffer, Span<short> dwt, int subbandWidth)
    {
        int totalWidth = subbandWidth << 1;
        int bandArea = subbandWidth * subbandWidth;

        // Vertical pass -> L, H in dwt
        for (int x = 0; x < totalWidth; x++)
        {
            for (int n = 0; n < subbandWidth; n++)
            {
                int y = n << 1;
                int lIdx = n * totalWidth + x;
                int hIdx = lIdx + subbandWidth * totalWidth;
                int sIdx = y * totalWidth + x;

                int nextEven = n < subbandWidth - 1 ? buffer[sIdx + 2 * totalWidth] : buffer[sIdx];
                short h = (short)((buffer[sIdx + totalWidth] - ((buffer[sIdx] + nextEven) >> 1)) >> 1);
                dwt[hIdx] = h;

                int prevH = n == 0 ? h : ((dwt[hIdx - totalWidth] + h) >> 1);
                dwt[lIdx] = (short)(buffer[sIdx] + prevH);
            }
        }

        // Horizontal pass -> HL(0), LH(1), HH(2), LL(3) in buffer
        for (int y = 0; y < subbandWidth; y++)
        {
            ReadOnlySpan<short> lSrc = dwt.Slice(y * totalWidth, totalWidth);
            ReadOnlySpan<short> hSrc = dwt.Slice((subbandWidth + y) * totalWidth, totalWidth);

            Span<short> hl = buffer.Slice(y * subbandWidth, subbandWidth);
            Span<short> lh = buffer.Slice(bandArea + y * subbandWidth, subbandWidth);
            Span<short> hh = buffer.Slice(bandArea * 2 + y * subbandWidth, subbandWidth);
            Span<short> ll = buffer.Slice(bandArea * 3 + y * subbandWidth, subbandWidth);

            for (int n = 0; n < subbandWidth; n++)
            {
                int x = n << 1;
                int nextL = n < subbandWidth - 1 ? lSrc[x + 2] : lSrc[x];
                hl[n] = (short)((lSrc[x + 1] - ((lSrc[x] + nextL) >> 1)) >> 1);
                ll[n] = (short)(lSrc[x] + (n == 0 ? hl[n] : ((hl[n - 1] + hl[n]) >> 1)));

                int nextH = n < subbandWidth - 1 ? hSrc[x + 2] : hSrc[x];
                hh[n] = (short)((hSrc[x + 1] - ((hSrc[x] + nextH) >> 1)) >> 1);
                lh[n] = (short)(hSrc[x] + (n == 0 ? hh[n] : ((hh[n - 1] + hh[n]) >> 1)));
            }
        }
    }

    /// <summary>
    /// Exact <c>RLGR1</c> encoder matching <see cref="RlgrDecoder"/>.
    /// </summary>
    internal static byte[] EncodeRlgr1Simple(ReadOnlySpan<short> coeffs)
    {
        const uint kpMax = 80;
        const int lsgr = 3;
        const uint upGr = 4;
        const uint dnGr = 6;
        const uint uqGr = 3;
        const uint dqGr = 3;

        uint k = 1;
        uint kp = k << lsgr;
        uint kr = 1;
        uint krp = kr << lsgr;

        var bits = new List<byte>(1024);
        int bitPos = 0;

        void WriteBit(uint b)
        {
            int byteIdx = bitPos >> 3;
            int shift = 7 - (bitPos & 7);
            if (byteIdx >= bits.Count)
                bits.Add(0);
            if ((b & 1u) != 0)
                bits[byteIdx] = (byte)(bits[byteIdx] | (1 << shift));
            bitPos++;
        }

        void WriteBits(uint val, int count)
        {
            for (int i = count - 1; i >= 0; i--)
                WriteBit((val >> i) & 1u);
        }

        void CodeGr(uint twoMs)
        {
            uint vk = twoMs >> (int)kr;
            for (uint i = 0; i < vk; i++)
                WriteBit(1);
            WriteBit(0);
            if (kr > 0)
                WriteBits(twoMs & ((1u << (int)kr) - 1u), (int)kr);

            if (vk == 0)
            {
                krp = krp > 2 ? (krp - 2) : 0;
                kr = krp >> lsgr;
            }
            else if (vk > 1)
            {
                krp += vk;
                if (krp > kpMax)
                    krp = kpMax;
                kr = krp >> lsgr;
            }
        }

        int idx = 0;
        while (idx < coeffs.Length)
        {
            if (k != 0)
            {
                int numZeros = 0;
                while (idx < coeffs.Length && coeffs[idx] == 0)
                {
                    numZeros++;
                    idx++;
                }

                if (idx >= coeffs.Length)
                    break;

                while (numZeros >= (1 << (int)k))
                {
                    WriteBit(0);
                    numZeros -= 1 << (int)k;
                    kp += upGr;
                    if (kp > kpMax)
                        kp = kpMax;
                    k = kp >> lsgr;
                }

                WriteBit(1);
                if (k > 0)
                    WriteBits((uint)numZeros, (int)k);

                short sym = coeffs[idx++];
                uint sign = sym < 0 ? 1u : 0u;
                uint mag = (uint)(sym < 0 ? -sym : sym);
                WriteBit(sign);
                CodeGr(mag - 1u);

                kp = kp > dnGr ? (kp - dnGr) : 0;
                k = kp >> lsgr;
            }
            else
            {
                short sym = coeffs[idx++];
                uint twoMs = sym == 0
                    ? 0u
                    : (sym > 0 ? (uint)(2 * sym) : (uint)(-2 * sym - 1));

                CodeGr(twoMs);
                if (twoMs == 0)
                {
                    kp += uqGr;
                    if (kp > kpMax)
                        kp = kpMax;
                    k = kp >> lsgr;
                }
                else
                {
                    kp = kp > dqGr ? (kp - dqGr) : 0;
                    k = kp >> lsgr;
                }
            }
        }

        // Pad with at least 1 trailing byte so zero-run at end terminates cleanly
        if (bits.Count == 0)
            bits.Add(0);

        return bits.ToArray();
    }
}
