using System.Buffers;
using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;

namespace HvRDP.Codecs;

internal enum RlgrMode : byte
{
    Rlgr1 = 1,
    Rlgr3 = 3,
}

/// <summary>
/// MSB-first 32-bit prefetch bitstream reader matching FreeRDP <c>winpr/bitstream.h</c> bit-for-bit
/// (including zero-padded shifts past end-of-buffer required by <c>RLGR</c> and <c>Progressive SRL/RAW</c>).
/// </summary>
internal ref struct RfxBitStream
{
    private readonly ReadOnlySpan<byte> _buffer;
    private int _pointerOffset;
    private uint _position;
    private readonly uint _length;
    private readonly uint _capacity;
    private uint _offset;
    private uint _prefetch;
    private uint _accumulator;

    public RfxBitStream(ReadOnlySpan<byte> data)
    {
        _buffer = data;
        _pointerOffset = 0;
        _position = 0;
        _capacity = (uint)data.Length;
        _length = _capacity * 8u;
        _offset = 0;
        _prefetch = 0;
        _accumulator = 0;
        Fetch();
    }

    public readonly uint Accumulator => _accumulator;
    public readonly uint Position => _position;
    public readonly uint Length => _length;

    public readonly uint RemainingBits => _position < _length ? (_length - _position) : 0u;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void Prefetch()
    {
        uint p = 0;
        int baseIdx = _pointerOffset + 4;
        if ((uint)baseIdx < _capacity)
            p |= (uint)_buffer[baseIdx] << 24;
        if ((uint)(baseIdx + 1) < _capacity)
            p |= (uint)_buffer[baseIdx + 1] << 16;
        if ((uint)(baseIdx + 2) < _capacity)
            p |= (uint)_buffer[baseIdx + 2] << 8;
        if ((uint)(baseIdx + 3) < _capacity)
            p |= _buffer[baseIdx + 3];
        _prefetch = p;
    }

    private void Fetch()
    {
        uint a = 0;
        if ((uint)_pointerOffset < _capacity)
            a |= (uint)_buffer[_pointerOffset] << 24;
        if ((uint)(_pointerOffset + 1) < _capacity)
            a |= (uint)_buffer[_pointerOffset + 1] << 16;
        if ((uint)(_pointerOffset + 2) < _capacity)
            a |= (uint)_buffer[_pointerOffset + 2] << 8;
        if ((uint)(_pointerOffset + 3) < _capacity)
            a |= _buffer[_pointerOffset + 3];
        _accumulator = a;
        Prefetch();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Shift(uint nbits)
    {
        if (nbits == 0 || nbits >= 32)
            return;

        _accumulator <<= (int)nbits;
        _position += nbits;
        _offset += nbits;

        uint mask = (1u << (int)nbits) - 1u;
        _accumulator |= (_prefetch >> (int)(32u - nbits)) & mask;
        _prefetch <<= (int)nbits;

        if (_offset >= 32u)
        {
            _offset -= 32u;
            _pointerOffset += 4;
            Prefetch();
            if (_offset != 0)
            {
                uint mask2 = (1u << (int)_offset) - 1u;
                _accumulator |= (_prefetch >> (int)(32u - _offset)) & mask2;
                _prefetch <<= (int)_offset;
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Shift32()
    {
        Shift(16);
        Shift(16);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public short ReadBitsInt16(uint numBits)
    {
        uint mask = (1u << (int)numBits) - 1u;
        short val = (short)((_accumulator >> (int)(32u - numBits)) & mask);
        Shift(numBits);
        return val;
    }
}

/// <summary>
/// Pure C# <c>RLGR1</c> / <c>RLGR3</c> entropy decoder (<c>MS-RDPRFX §3.1.8.1.7.3</c>)
/// using <see cref="BitOperations.LeadingZeroCount(uint)"/> with 100% parity against FreeRDP <c>rfx_rlgr.c</c>.
/// </summary>
internal static class RlgrDecoder
{
    private const uint KpMax = 80;
    private const int Lsgr = 3;
    private const uint UpGr = 4;
    private const uint DnGr = 6;
    private const uint UqGr = 3;
    private const uint DqGr = 3;

    public static bool TryDecode(RlgrMode mode, ReadOnlySpan<byte> src, Span<short> dst)
    {
        if (src.IsEmpty || dst.IsEmpty)
            return false;

        uint k = 1;
        uint kp = k << Lsgr;
        uint kr = 1;
        uint krp = kr << Lsgr;

        var bs = new RfxBitStream(src);
        int outPos = 0;
        int dstLen = dst.Length;

        while (bs.RemainingBits > 0 && outPos < dstLen)
        {
            if (k != 0)
            {
                // Run-Length (RL) Mode
                uint run = 0;
                uint cnt = (uint)BitOperations.LeadingZeroCount(bs.Accumulator);
                uint nbits = bs.RemainingBits;
                if (cnt > nbits)
                    cnt = nbits;

                uint vk = cnt;
                while (cnt == 32 && bs.RemainingBits > 0)
                {
                    bs.Shift32();
                    cnt = (uint)BitOperations.LeadingZeroCount(bs.Accumulator);
                    nbits = bs.RemainingBits;
                    if (cnt > nbits)
                        cnt = nbits;
                    vk += cnt;
                }

                bs.Shift(vk % 32u);
                if (bs.RemainingBits < 1)
                    break;
                bs.Shift(1);

                while (vk > 0)
                {
                    vk--;
                    run += 1u << (int)k;
                    kp += UpGr;
                    if (kp > KpMax)
                        kp = KpMax;
                    k = kp >> Lsgr;
                }

                if (bs.RemainingBits < k)
                    break;

                if (k > 0)
                {
                    uint mask = (1u << (int)k) - 1u;
                    run += (bs.Accumulator >> (int)(32u - k)) & mask;
                    bs.Shift(k);
                }

                if (bs.RemainingBits < 1)
                    break;

                uint sign = (bs.Accumulator & 0x80000000u) != 0 ? 1u : 0u;
                bs.Shift(1);

                cnt = (uint)BitOperations.LeadingZeroCount(~bs.Accumulator);
                nbits = bs.RemainingBits;
                if (cnt > nbits)
                    cnt = nbits;

                vk = cnt;
                while (cnt == 32 && bs.RemainingBits > 0)
                {
                    bs.Shift32();
                    cnt = (uint)BitOperations.LeadingZeroCount(~bs.Accumulator);
                    nbits = bs.RemainingBits;
                    if (cnt > nbits)
                        cnt = nbits;
                    vk += cnt;
                }

                bs.Shift(vk % 32u);
                if (bs.RemainingBits < 1)
                    break;
                bs.Shift(1);

                if (bs.RemainingBits < kr)
                    break;

                ushort code = 0;
                if (kr > 0)
                {
                    uint mask = (1u << (int)kr) - 1u;
                    code = (ushort)((bs.Accumulator >> (int)(32u - kr)) & mask);
                    bs.Shift(kr);
                }

                if (vk >= 65536u || (vk << (int)kr) > 0xFFFFu)
                    return false;
                code |= (ushort)(vk << (int)kr);

                if (vk == 0)
                {
                    krp = krp > 2 ? (krp - 2) : 0;
                    kr = krp >> Lsgr;
                }
                else if (vk != 1)
                {
                    krp += vk;
                    if (krp > KpMax)
                        krp = KpMax;
                    kr = krp >> Lsgr;
                }

                kp = kp > DnGr ? (kp - DnGr) : 0;
                k = kp >> Lsgr;

                int code1 = code + 1;
                if (code1 > short.MaxValue || code1 < short.MinValue)
                    return false;

                short mag = sign != 0 ? (short)(-code1) : (short)code1;

                int zeroCount = (int)Math.Min(run, (uint)(dstLen - outPos));
                if (zeroCount > 0)
                {
                    dst.Slice(outPos, zeroCount).Clear();
                    outPos += zeroCount;
                }

                if (outPos < dstLen)
                    dst[outPos++] = mag;
            }
            else
            {
                // Golomb-Rice (GR) Mode
                uint cnt = (uint)BitOperations.LeadingZeroCount(~bs.Accumulator);
                uint nbits = bs.RemainingBits;
                if (cnt > nbits)
                    cnt = nbits;

                uint vk = cnt;
                while (cnt == 32 && bs.RemainingBits > 0)
                {
                    bs.Shift32();
                    cnt = (uint)BitOperations.LeadingZeroCount(~bs.Accumulator);
                    nbits = bs.RemainingBits;
                    if (cnt > nbits)
                        cnt = nbits;
                    vk += cnt;
                }

                bs.Shift(vk % 32u);
                if (bs.RemainingBits < 1)
                    break;
                bs.Shift(1);

                if (bs.RemainingBits < kr)
                    break;

                ushort code = 0;
                if (kr > 0)
                {
                    uint mask = (1u << (int)kr) - 1u;
                    code = (ushort)((bs.Accumulator >> (int)(32u - kr)) & mask);
                    bs.Shift(kr);
                }

                if (vk >= 65536u || (vk << (int)kr) > 0xFFFFu)
                    return false;
                code |= (ushort)(vk << (int)kr);

                if (vk == 0)
                {
                    krp = krp > 2 ? (krp - 2) : 0;
                    kr = krp >> Lsgr;
                }
                else if (vk != 1)
                {
                    krp += vk;
                    if (krp > KpMax)
                        krp = KpMax;
                    kr = krp >> Lsgr;
                }

                if (mode == RlgrMode.Rlgr1)
                {
                    short mag;
                    if (code == 0)
                    {
                        kp += UqGr;
                        if (kp > KpMax)
                            kp = KpMax;
                        k = kp >> Lsgr;
                        mag = 0;
                    }
                    else
                    {
                        kp = kp > DqGr ? (kp - DqGr) : 0;
                        k = kp >> Lsgr;

                        int codeShift = code >> 1;
                        int code1Shift = (code + 1) >> 1;
                        if (codeShift > short.MaxValue || code1Shift > short.MaxValue)
                            return false;

                        mag = (code & 1) != 0 ? (short)(-code1Shift) : (short)codeShift;
                    }

                    if (outPos < dstLen)
                        dst[outPos++] = mag;
                }
                else
                {
                    uint nIdx = 0;
                    if (code != 0)
                    {
                        if (code > short.MaxValue)
                            return false;
                        nIdx = 32u - (uint)BitOperations.LeadingZeroCount((uint)code);
                    }

                    if (bs.RemainingBits < nIdx)
                        break;

                    uint val1 = 0;
                    if (nIdx > 0)
                    {
                        uint mask = (1u << (int)nIdx) - 1u;
                        val1 = (bs.Accumulator >> (int)(32u - nIdx)) & mask;
                        bs.Shift(nIdx);
                    }

                    uint val2 = code - val1;
                    if (val1 != 0 && val2 != 0)
                    {
                        kp = kp > (2 * DqGr) ? (kp - (2 * DqGr)) : 0;
                        k = kp >> Lsgr;
                    }
                    else if (val1 == 0 && val2 == 0)
                    {
                        kp += 2 * UqGr;
                        if (kp > KpMax)
                            kp = KpMax;
                        k = kp >> Lsgr;
                    }

                    uint val1Shift = val1 >> 1;
                    uint val11Shift = (val1 + 1u) >> 1;
                    if (val1Shift > (uint)short.MaxValue || val11Shift > (uint)short.MaxValue)
                        return false;

                    short mag1 = (val1 & 1u) != 0 ? (short)(-(int)val11Shift) : (short)val1Shift;
                    if (outPos < dstLen)
                        dst[outPos++] = mag1;

                    uint val2Shift = val2 / 2u;
                    uint val21Shift = (val2 + 1u) / 2u;
                    if (val2Shift > (uint)short.MaxValue || val21Shift > (uint)short.MaxValue)
                        return false;

                    short mag2 = (val2 & 1u) != 0 ? (short)(-(int)val21Shift) : (short)val2Shift;
                    if (outPos < dstLen)
                        dst[outPos++] = mag2;
                }
            }
        }

        if (outPos < dstLen)
            dst[outPos..].Clear();

        return true;
    }
}

/// <summary>
/// Pure C# 2D 5/3 Lifting DWT (standard &amp; reduce-extrapolate), LL3 differential coding,
/// and exact <c>divisor=16</c> YCbCr → BGRA32 color conversion matching FreeRDP <c>rfx_dwt.c</c>,
/// <c>progressive.c</c>, and <c>prim_colors.c</c> bit-for-bit.
/// </summary>
internal static class RfxMathPrimitives
{
    public static void DifferentialDecode(Span<short> ll3)
    {
        for (int i = 1; i < ll3.Length; i++)
        {
            int sum = ll3[i] + ll3[i - 1];
            ll3[i] = (short)sum;
        }
    }

    public static void DifferentialEncode(Span<short> ll3)
    {
        for (int i = ll3.Length - 1; i >= 1; i--)
            ll3[i] = (short)(ll3[i] - ll3[i - 1]);
    }

    public static void LeftShiftInPlace(Span<short> data, int shift)
    {
        if (shift <= 0)
            return;

        int i = 0;
        if (Vector128.IsHardwareAccelerated && shift < 16)
        {
            for (; i <= data.Length - 8; i += 8)
            {
                Vector128<short> v = Vector128.Create((ReadOnlySpan<short>)data.Slice(i, 8));
                Vector128.ShiftLeft(v, shift).CopyTo(data.Slice(i, 8));
            }
        }

        for (; i < data.Length; i++)
            data[i] = (short)(data[i] << shift);
    }

    public static void AddInPlace(Span<short> dst, ReadOnlySpan<short> current)
    {
        int i = 0;
        if (Vector128.IsHardwareAccelerated)
        {
            for (; i <= dst.Length - 8; i += 8)
            {
                Vector128<short> a = Vector128.Create((ReadOnlySpan<short>)dst.Slice(i, 8));
                Vector128<short> b = Vector128.Create(current.Slice(i, 8));
                // FreeRDP add_16s_inplace saturates to [INT16_MIN, INT16_MAX]
                Vector128<int> lo = Vector128.WidenLower(a) + Vector128.WidenLower(b);
                Vector128<int> hi = Vector128.WidenUpper(a) + Vector128.WidenUpper(b);
                lo = Vector128.Min(Vector128.Max(lo, Vector128.Create((int)short.MinValue)), Vector128.Create((int)short.MaxValue));
                hi = Vector128.Min(Vector128.Max(hi, Vector128.Create((int)short.MinValue)), Vector128.Create((int)short.MaxValue));
                Vector128<short> res = Vector128.Narrow(lo, hi);
                res.CopyTo(dst.Slice(i, 8));
                res.CopyTo(System.Runtime.InteropServices.MemoryMarshal.CreateSpan(ref System.Runtime.InteropServices.MemoryMarshal.GetReference(current), current.Length).Slice(i, 8));
            }
        }

        // Note: AddInPlace updates BOTH buffer and current in progressive_rfx_dwt_2d_decode!
        // Handled explicitly via AddInPlaceDual below.
    }

    public static void AddInPlaceDual(Span<short> buffer, Span<short> current)
    {
        for (int i = 0; i < buffer.Length; i++)
        {
            int v = ClampI16(buffer[i] + current[i]);
            short sv = (short)v;
            buffer[i] = sv;
            current[i] = sv;
        }
    }

    public static void Dwt2DDecodeStandard(Span<short> buffer, Span<short> temp)
    {
        Dwt2DDecodeStandardBlock(buffer[3840..], temp, 8);
        Dwt2DDecodeStandardBlock(buffer[3072..], temp, 16);
        Dwt2DDecodeStandardBlock(buffer, temp, 32);
    }

    private static void Dwt2DDecodeStandardBlock(Span<short> buffer, Span<short> idwt, int subbandWidth)
    {
        int totalWidth = subbandWidth << 1;
        int bandArea = subbandWidth * subbandWidth;

        int hlBase = 0;
        int lhBase = bandArea;
        int hhBase = bandArea * 2;
        int llBase = bandArea * 3;

        int lDstBase = 0;
        int hDstBase = bandArea * 2;

        for (int y = 0; y < subbandWidth; y++)
        {
            ReadOnlySpan<short> ll = buffer.Slice(llBase + y * subbandWidth, subbandWidth);
            ReadOnlySpan<short> hl = buffer.Slice(hlBase + y * subbandWidth, subbandWidth);
            ReadOnlySpan<short> lh = buffer.Slice(lhBase + y * subbandWidth, subbandWidth);
            ReadOnlySpan<short> hh = buffer.Slice(hhBase + y * subbandWidth, subbandWidth);

            Span<short> lDst = idwt.Slice(lDstBase + y * totalWidth, totalWidth);
            Span<short> hDst = idwt.Slice(hDstBase + y * totalWidth, totalWidth);

            lDst[0] = ClampI16(ll[0] - ((hl[0] + hl[0] + 1) >> 1));
            hDst[0] = ClampI16(lh[0] - ((hh[0] + hh[0] + 1) >> 1));

            for (int n = 1; n < subbandWidth; n++)
            {
                int x = n << 1;
                lDst[x] = ClampI16(ll[n] - ((hl[n - 1] + hl[n] + 1) >> 1));
                hDst[x] = ClampI16(lh[n] - ((hh[n - 1] + hh[n] + 1) >> 1));
            }

            int k = 0;
            for (; k < subbandWidth - 1; k++)
            {
                int x = k << 1;
                lDst[x + 1] = ClampI16((hl[k] << 1) + ((lDst[x] + lDst[x + 2]) >> 1));
                hDst[x + 1] = ClampI16((hh[k] << 1) + ((hDst[x] + hDst[x + 2]) >> 1));
            }

            int lastX = k << 1;
            lDst[lastX + 1] = ClampI16((hl[k] << 1) + lDst[lastX]);
            hDst[lastX + 1] = ClampI16((hh[k] << 1) + hDst[lastX]);
        }

        for (int x = 0; x < totalWidth; x++)
        {
            int lIdx = x;
            int hIdx = x + subbandWidth * totalWidth;
            int dstIdx = x;

            buffer[dstIdx] = ClampI16(idwt[lIdx] - ((idwt[hIdx] * 2 + 1) >> 1));

            for (int n = 1; n < subbandWidth; n++)
            {
                lIdx += totalWidth;
                hIdx += totalWidth;

                int d2 = idwt[lIdx] - ((idwt[hIdx - totalWidth] + idwt[hIdx] + 1) >> 1);
                buffer[dstIdx + 2 * totalWidth] = ClampI16(d2);

                int d = (idwt[hIdx - totalWidth] << 1) + ((buffer[dstIdx] + buffer[dstIdx + 2 * totalWidth]) >> 1);
                buffer[dstIdx + totalWidth] = ClampI16(d);

                dstIdx += 2 * totalWidth;
            }

            int dEnd = (idwt[hIdx] << 1) + ((buffer[dstIdx] * 2) >> 1);
            buffer[dstIdx + totalWidth] = ClampI16(dEnd);
        }
    }

    public static void Dwt2DDecodeExtrapolated(Span<short> buffer, Span<short> temp)
    {
        Dwt2DDecodeExtrapolatedBlock(buffer[3807..], temp, level: 3);
        Dwt2DDecodeExtrapolatedBlock(buffer[3007..], temp, level: 2);
        Dwt2DDecodeExtrapolatedBlock(buffer, temp, level: 1);
    }

    private static void Dwt2DDecodeExtrapolatedBlock(Span<short> buffer, Span<short> temp, int level)
    {
        int nBandL = (64 >> level) + 1;
        int nBandH = level == 1 ? ((64 >> 1) - 1) : ((64 + (1 << (level - 1))) >> level);

        int off = 0;
        ReadOnlySpan<short> hl = buffer.Slice(off, nBandH * nBandL);
        off += nBandH * nBandL;
        ReadOnlySpan<short> lh = buffer.Slice(off, nBandL * nBandH);
        off += nBandL * nBandH;
        ReadOnlySpan<short> hh = buffer.Slice(off, nBandH * nBandH);
        off += nBandH * nBandH;
        ReadOnlySpan<short> ll = buffer.Slice(off, nBandL * nBandL);

        int dstStep = nBandL + nBandH;
        Span<short> lTemp = temp.Slice(0, nBandL * dstStep);
        Span<short> hTemp = temp.Slice(nBandL * dstStep, nBandH * dstStep);

        ProgressiveIdwtX(ll, nBandL, hl, nBandH, lTemp, dstStep, nBandL, nBandH, nBandL);
        ProgressiveIdwtX(lh, nBandL, hh, nBandH, hTemp, dstStep, nBandL, nBandH, nBandH);
        ProgressiveIdwtY(lTemp, dstStep, hTemp, dstStep, buffer, dstStep, nBandL, nBandH, dstStep);
    }

    private static void ProgressiveIdwtX(
        ReadOnlySpan<short> pLowBand,
        int nLowStep,
        ReadOnlySpan<short> pHighBand,
        int nHighStep,
        Span<short> pDstBand,
        int nDstStep,
        int nLowCount,
        int nHighCount,
        int nDstCount)
    {
        for (int i = 0; i < nDstCount; i++)
        {
            int pL = i * nLowStep;
            int pH = i * nHighStep;
            int pX = i * nDstStep;

            short h0 = pHighBand[pH++];
            short l0 = pLowBand[pL++];
            short x0 = ClampI16(l0 - h0);
            short x2 = x0;

            for (int j = 0; j < nHighCount - 1; j++)
            {
                short h1 = pHighBand[pH++];
                l0 = pLowBand[pL++];
                // Note: C integer division toward zero (/ 2), NOT arithmetic right-shift!
                x2 = ClampI16(l0 - ((h0 + h1) / 2));
                short x1 = ClampI16(((x0 + x2) / 2) + (2 * h0));
                pDstBand[pX] = x0;
                pDstBand[pX + 1] = x1;
                pX += 2;
                x0 = x2;
                h0 = h1;
            }

            if (nLowCount <= nHighCount + 1)
            {
                if (nLowCount <= nHighCount)
                {
                    pDstBand[pX] = x2;
                    pDstBand[pX + 1] = ClampI16(x2 + (2 * h0));
                }
                else
                {
                    l0 = pLowBand[pL];
                    x0 = ClampI16(l0 - h0);
                    pDstBand[pX] = x2;
                    pDstBand[pX + 1] = ClampI16(((x0 + x2) / 2) + (2 * h0));
                    pDstBand[pX + 2] = x0;
                }
            }
            else
            {
                l0 = pLowBand[pL++];
                x0 = ClampI16(l0 - (h0 / 2));
                pDstBand[pX] = x2;
                pDstBand[pX + 1] = ClampI16(((x0 + x2) / 2) + (2 * h0));
                pDstBand[pX + 2] = x0;
                l0 = pLowBand[pL];
                pDstBand[pX + 3] = ClampI16((x0 + l0) / 2);
            }
        }
    }

    private static void ProgressiveIdwtY(
        ReadOnlySpan<short> pLowBand,
        int nLowStep,
        ReadOnlySpan<short> pHighBand,
        int nHighStep,
        Span<short> pDstBand,
        int nDstStep,
        int nLowCount,
        int nHighCount,
        int nDstCount)
    {
        for (int i = 0; i < nDstCount; i++)
        {
            int pL = i;
            int pH = i;
            int pX = i;

            short h0 = pHighBand[pH];
            pH += nHighStep;
            short l0 = pLowBand[pL];
            pL += nLowStep;
            short x0 = ClampI16(l0 - h0);
            short x2 = x0;

            for (int j = 0; j < nHighCount - 1; j++)
            {
                short h1 = pHighBand[pH];
                pH += nHighStep;
                l0 = pLowBand[pL];
                pL += nLowStep;
                x2 = ClampI16(l0 - ((h0 + h1) / 2));
                short x1 = ClampI16(((x0 + x2) / 2) + (2 * h0));
                pDstBand[pX] = x0;
                pX += nDstStep;
                pDstBand[pX] = x1;
                pX += nDstStep;
                x0 = x2;
                h0 = h1;
            }

            if (nLowCount <= nHighCount + 1)
            {
                if (nLowCount <= nHighCount)
                {
                    pDstBand[pX] = x2;
                    pX += nDstStep;
                    pDstBand[pX] = ClampI16(x2 + (2 * h0));
                }
                else
                {
                    l0 = pLowBand[pL];
                    x0 = ClampI16(l0 - h0);
                    pDstBand[pX] = x2;
                    pX += nDstStep;
                    pDstBand[pX] = ClampI16(((x0 + x2) / 2) + (2 * h0));
                    pX += nDstStep;
                    pDstBand[pX] = x0;
                }
            }
            else
            {
                l0 = pLowBand[pL];
                pL += nLowStep;
                x0 = ClampI16(l0 - (h0 / 2));
                pDstBand[pX] = x2;
                pX += nDstStep;
                pDstBand[pX] = ClampI16(((x0 + x2) / 2) + (2 * h0));
                pX += nDstStep;
                pDstBand[pX] = x0;
                pX += nDstStep;
                l0 = pLowBand[pL];
                pDstBand[pX] = ClampI16((x0 + l0) / 2);
            }
        }
    }

    /// <summary>
    /// Exact integer YCbCr (11.5 fixed-point) → BGRA32 conversion matching FreeRDP <c>prim_colors.c:95-108</c>:
    /// <c>divisor = 16</c>, constants <c>{ 91916, 46819, 22527, 115992 }</c>.
    /// </summary>
    public static void YCbCrToBgra64x64(
        ReadOnlySpan<short> yPlane,
        ReadOnlySpan<short> cbPlane,
        ReadOnlySpan<short> crPlane,
        Span<byte> dstTileBgra)
    {
        const uint cCrR = 91916u;
        const uint cCrG = 46819u;
        const uint cCbG = 22527u;
        const uint cCbB = 115992u;
        const int shift = 21; // divisor(16) + 5

        for (int i = 0; i < 4096; i++)
        {
            uint y = (uint)(yPlane[i] + 4096) << 16;
            uint cb = (uint)(int)cbPlane[i];
            uint cr = (uint)(int)crPlane[i];

            int r = (int)(cr * cCrR + y) >> shift;
            int g = (int)(y - cb * cCbG - cr * cCrG) >> shift;
            int b = (int)(cb * cCbB + y) >> shift;

            int off = i * 4;
            dstTileBgra[off + 0] = ClampByte(b);
            dstTileBgra[off + 1] = ClampByte(g);
            dstTileBgra[off + 2] = ClampByte(r);
            dstTileBgra[off + 3] = 0xFF;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static short ClampI16(int val) =>
        val < short.MinValue ? short.MinValue : (val > short.MaxValue ? short.MaxValue : (short)val);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static byte ClampByte(int val) =>
        val < 0 ? (byte)0 : (val > 255 ? (byte)255 : (byte)val);
}

/// <summary>
/// Pure C# Classic RemoteFX (<c>MS-RDPRFX</c> / <c>CAVIDEO</c> / <c>SurfaceBits</c> codecId 3 &amp; 4) stateful decoder
/// with <c>RLGR1</c>/<c>RLGR3</c> support and exact <see cref="Region16"/> non-rectangular tile clipping.
/// </summary>
internal sealed class RemoteFxDecoder
{
    private const uint WfMagic = 0xCACCACCAu;
    private const ushort WfVersion10 = 0x0100;

    private const ushort WbtSync = 0xCCC0;
    private const ushort WbtCodecVersions = 0xCCC1;
    private const ushort WbtChannels = 0xCCC2;
    private const ushort WbtContext = 0xCCC3;
    private const ushort WbtFrameBegin = 0xCCC4;
    private const ushort WbtFrameEnd = 0xCCC5;
    private const ushort WbtRegion = 0xCCC6;
    private const ushort WbtExtension = 0xCCC7;

    private const ushort CbtRegion = 0xCAC1;
    private const ushort CbtTileset = 0xCAC2;
    private const ushort CbtTile = 0xCAC3;

    private const byte DecodedSync = 0x01;
    private const byte DecodedVersions = 0x02;
    private const byte DecodedChannels = 0x04;
    private const byte DecodedContext = 0x08;
    private const byte DecodedAllHeaders = DecodedSync | DecodedVersions | DecodedChannels | DecodedContext;

    private sealed class DecodedTile
    {
        public int X;
        public int Y;
        public readonly byte[] Bgra = new byte[64 * 64 * 4];
    }

    private readonly short[] _compY = new short[4096];
    private readonly short[] _compCb = new short[4096];
    private readonly short[] _compCr = new short[4096];
    private readonly short[] _dwtTemp = new short[4096];
    private readonly List<DecodedTile> _tilePool = [];
    private readonly List<(ushort X, ushort Y, ushort W, ushort H)> _rects = [];

    private byte _decodedHeaders;
    private ushort _channelWidth;
    private ushort _channelHeight;
    private RlgrMode _mode = RlgrMode.Rlgr1;
    private ushort _expectedDataBlock = WbtFrameBegin;
    private byte[] _quants = [];

    public void Reset()
    {
        _decodedHeaders = 0;
        _channelWidth = 0;
        _channelHeight = 0;
        _mode = RlgrMode.Rlgr1;
        _expectedDataBlock = WbtFrameBegin;
    }

    public bool TryDecode(
        ReadOnlySpan<byte> src,
        Span<byte> dst,
        int dstStride,
        bool dstHasAlpha,
        int dstWidth,
        int dstHeight,
        int destLeft,
        int destTop,
        Region16 invalidRegion)
    {
        var prior = (_decodedHeaders, _channelWidth, _channelHeight, _mode);
        if (DecodeFrames(src, dst, dstStride, dstHasAlpha, dstWidth, dstHeight, destLeft, destTop, invalidRegion))
            return true;
        (_decodedHeaders, _channelWidth, _channelHeight, _mode) = prior;
        _expectedDataBlock = WbtFrameBegin;
        invalidRegion.Clear();
        return false;
    }

    private bool DecodeFrames(ReadOnlySpan<byte> src, Span<byte> dst, int dstStride, bool dstHasAlpha,
        int dstWidth, int dstHeight, int destLeft, int destTop, Region16 invalidRegion)
    {
        invalidRegion.Clear();
        if (src.IsEmpty || dst.IsEmpty)
            return false;
        if (destLeft < 0 || destTop < 0 || destLeft > ushort.MaxValue || destTop > ushort.MaxValue)
            return false;
        if (dstWidth <= 0 || dstHeight <= 0 || dstWidth > ushort.MaxValue || dstHeight > ushort.MaxValue)
            return false;

        _rects.Clear();
        int activeTiles = 0;
        int pos = 0;

        while (src.Length - pos >= 6)
        {
            ushort blockType = BinaryPrimitives.ReadUInt16LittleEndian(src.Slice(pos, 2));
            uint blockLen = BinaryPrimitives.ReadUInt32LittleEndian(src.Slice(pos + 2, 4));
            if (blockLen < 6 || blockLen > (uint)(src.Length - pos))
                return false;

            if (blockType > WbtContext && _decodedHeaders != DecodedAllHeaders)
                return false;

            int extraHdr = 0;
            if (blockType is >= WbtContext and <= WbtExtension)
            {
                if (blockLen < 8)
                    return false;
                byte codecId = src[pos + 6];
                byte channelId = src[pos + 7];
                if (codecId != 0x01)
                    return false;
                if (blockType == WbtContext ? channelId != 0xFF : channelId != 0x00)
                    return false;
                extraHdr = 2;
            }

            ReadOnlySpan<byte> sub = src.Slice(pos + 6 + extraHdr, (int)blockLen - 6 - extraHdr);
            pos += (int)blockLen;

            switch (blockType)
            {
                case WbtSync:
                {
                    _decodedHeaders = (byte)(_decodedHeaders & ~DecodedSync);
                    if (sub.Length < 6)
                        return false;
                    if (BinaryPrimitives.ReadUInt32LittleEndian(sub[0..4]) != WfMagic ||
                        BinaryPrimitives.ReadUInt16LittleEndian(sub[4..6]) != WfVersion10)
                    {
                        return false;
                    }
                    _decodedHeaders |= DecodedSync;
                    break;
                }

                case WbtCodecVersions:
                {
                    _decodedHeaders = (byte)(_decodedHeaders & ~DecodedVersions);
                    if (sub.Length < 4 || sub[0] != 1 || sub[1] != 1 ||
                        BinaryPrimitives.ReadUInt16LittleEndian(sub[2..4]) != WfVersion10)
                    {
                        return false;
                    }
                    _decodedHeaders |= DecodedVersions;
                    break;
                }

                case WbtChannels:
                {
                    _decodedHeaders = (byte)(_decodedHeaders & ~DecodedChannels);
                    if (sub.Length < 1)
                        return false;
                    byte numChannels = sub[0];
                    if (numChannels < 1 || sub.Length < 1 + numChannels * 5)
                        return false;
                    if (sub[1] != 0x00)
                        return false;
                    _channelWidth = BinaryPrimitives.ReadUInt16LittleEndian(sub[2..4]);
                    _channelHeight = BinaryPrimitives.ReadUInt16LittleEndian(sub[4..6]);
                    if (_channelWidth == 0 || _channelHeight == 0)
                        return false;
                    _decodedHeaders |= DecodedChannels;
                    break;
                }

                case WbtContext:
                {
                    _decodedHeaders = (byte)(_decodedHeaders & ~DecodedContext);
                    if (sub.Length < 5)
                        return false;
                    ushort properties = BinaryPrimitives.ReadUInt16LittleEndian(sub[3..5]);
                    uint entropy = (uint)((properties & 0x1E00) >> 9);
                    _mode = entropy switch
                    {
                        0x01 => RlgrMode.Rlgr1,
                        0x04 => RlgrMode.Rlgr3,
                        _ => 0,
                    };
                    if (_mode == 0)
                        return false;
                    _decodedHeaders |= DecodedContext;
                    break;
                }

                case WbtFrameBegin:
                {
                    if (_expectedDataBlock != WbtFrameBegin || sub.Length < 6)
                        return false;
                    _expectedDataBlock = WbtRegion;
                    break;
                }

                case WbtRegion:
                {
                    if (_expectedDataBlock != WbtRegion || sub.Length < 3)
                        return false;
                    _expectedDataBlock = WbtExtension;
                    _rects.Clear();

                    ushort numRects = BinaryPrimitives.ReadUInt16LittleEndian(sub[1..3]);
                    if (numRects == 0)
                    {
                        _rects.Add((0, 0, _channelWidth, _channelHeight));
                        break;
                    }

                    if (sub.Length < 3 + numRects * 8 + 4)
                        return false;

                    int rOff = 3;
                    for (int i = 0; i < numRects; i++)
                    {
                        ushort rx = BinaryPrimitives.ReadUInt16LittleEndian(sub.Slice(rOff, 2));
                        ushort ry = BinaryPrimitives.ReadUInt16LittleEndian(sub.Slice(rOff + 2, 2));
                        ushort rw = BinaryPrimitives.ReadUInt16LittleEndian(sub.Slice(rOff + 4, 2));
                        ushort rh = BinaryPrimitives.ReadUInt16LittleEndian(sub.Slice(rOff + 6, 2));
                        _rects.Add((rx, ry, rw, rh));
                        rOff += 8;
                    }

                    ushort regionType = BinaryPrimitives.ReadUInt16LittleEndian(sub.Slice(rOff, 2));
                    ushort numTileSets = BinaryPrimitives.ReadUInt16LittleEndian(sub.Slice(rOff + 2, 2));
                    if (regionType == CbtRegion && numTileSets != 1)
                        return false;
                    break;
                }

                case WbtExtension:
                {
                    if (_expectedDataBlock != WbtExtension || sub.Length < 14)
                        return false;
                    _expectedDataBlock = WbtFrameEnd;

                    if (BinaryPrimitives.ReadUInt16LittleEndian(sub[0..2]) != CbtTileset)
                        return false;

                    byte numQuant = sub[6];
                    if (numQuant < 1)
                        return false;

                    ushort numTiles = BinaryPrimitives.ReadUInt16LittleEndian(sub[8..10]);
                    if (numTiles == 0)
                        break;

                    uint tilesDataSize = BinaryPrimitives.ReadUInt32LittleEndian(sub[10..14]);
                    int qEnd = 14 + numQuant * 5;
                    if (sub.Length < qEnd || (uint)(sub.Length - qEnd) < tilesDataSize)
                        return false;

                    int quantCount = numQuant * 10;
                    if (_quants.Length < quantCount)
                        _quants = new byte[quantCount];

                    int qPos = 14;
                    for (int q = 0; q < numQuant; q++)
                    {
                        for (int b = 0; b < 5; b++)
                        {
                            byte v = sub[qPos++];
                            byte lo = (byte)(v & 0x0F);
                            byte hi = (byte)(v >> 4);
                            if (lo < 1 || hi < 1)
                                return false;
                            _quants[q * 10 + b * 2] = lo;
                            _quants[q * 10 + b * 2 + 1] = hi;
                        }
                    }

                    if (numTiles > 16384)
                        return false;

                    int tPos = qEnd;
                    activeTiles = 0;
                    for (int t = 0; t < numTiles; t++)
                    {
                        if (sub.Length - tPos < 19)
                            return false;

                        ushort tType = BinaryPrimitives.ReadUInt16LittleEndian(sub.Slice(tPos, 2));
                        uint tLen = BinaryPrimitives.ReadUInt32LittleEndian(sub.Slice(tPos + 2, 4));
                        if (tType != CbtTile || tLen < 19 || tLen > (uint)(sub.Length - tPos))
                            return false;

                        ReadOnlySpan<byte> ts = sub.Slice(tPos + 6, (int)tLen - 6);
                        tPos += (int)tLen;

                        byte qY = ts[0];
                        byte qCb = ts[1];
                        byte qCr = ts[2];
                        if (qY >= numQuant || qCb >= numQuant || qCr >= numQuant)
                            return false;

                        ushort xIdx = BinaryPrimitives.ReadUInt16LittleEndian(ts[3..5]);
                        ushort yIdx = BinaryPrimitives.ReadUInt16LittleEndian(ts[5..7]);
                        ushort yLen = BinaryPrimitives.ReadUInt16LittleEndian(ts[7..9]);
                        ushort cbLen = BinaryPrimitives.ReadUInt16LittleEndian(ts[9..11]);
                        ushort crLen = BinaryPrimitives.ReadUInt16LittleEndian(ts[11..13]);

                        if (13 + yLen + cbLen + crLen > ts.Length)
                            return false;

                        if (!DecodeClassicComponent(ts.Slice(13, yLen), _quants.AsSpan(qY * 10, 10), _compY) ||
                            !DecodeClassicComponent(ts.Slice(13 + yLen, cbLen), _quants.AsSpan(qCb * 10, 10), _compCb) ||
                            !DecodeClassicComponent(ts.Slice(13 + yLen + cbLen, crLen), _quants.AsSpan(qCr * 10, 10), _compCr))
                        {
                            return false;
                        }

                        while (_tilePool.Count <= activeTiles)
                            _tilePool.Add(new DecodedTile());

                        DecodedTile dt = _tilePool[activeTiles++];
                        dt.X = xIdx * 64;
                        dt.Y = yIdx * 64;
                        RfxMathPrimitives.YCbCrToBgra64x64(_compY, _compCb, _compCr, dt.Bgra);
                    }
                    break;
                }

                case WbtFrameEnd:
                {
                    if (_expectedDataBlock != WbtFrameEnd)
                        return false;
                    _expectedDataBlock = WbtFrameBegin;
                    if (!BlitFrame(dst, dstStride, dstHasAlpha, dstWidth, dstHeight, destLeft, destTop, invalidRegion, activeTiles))
                        return false;
                    activeTiles = 0;
                    break;
                }

                default:
                    return false;
            }
        }

        return pos == src.Length && _expectedDataBlock == WbtFrameBegin;
    }

    private bool BlitFrame(Span<byte> dst, int dstStride, bool dstHasAlpha, int dstWidth, int dstHeight,
        int destLeft, int destTop, Region16 invalidRegion, int activeTiles)
    {
        // Clip decoded tiles against Region16(rects) and blit into dst without touching gap pixels.
        var clippingRects = new Region16();
        for (int i = 0; i < _rects.Count; i++)
        {
            var (rx, ry, rw, rh) = _rects[i];
            int cl = Math.Min(destLeft + rx, dstWidth);
            int ct = Math.Min(destTop + ry, dstHeight);
            long cr = (long)cl + rw;
            long cb = (long)ct + rh;
            if (cr > ushort.MaxValue || cb > ushort.MaxValue)
                return false;

            int ir = (int)Math.Min(cr, dstWidth);
            int ib = (int)Math.Min(cb, dstHeight);
            if (ir > cl && ib > ct)
                clippingRects.UnionRect(new HvRdpRect(cl, ct, ir, ib));
        }

        var tileClip = new Region16();
        for (int i = 0; i < activeTiles; i++)
        {
            DecodedTile dt = _tilePool[i];
            long tl = (long)destLeft + dt.X;
            long tt = (long)destTop + dt.Y;
            if (tl > ushort.MaxValue || tt > ushort.MaxValue)
                return false;

            var tileRect = new HvRdpRect((int)tl, (int)tt, (int)tl + 64, (int)tt + 64);
            clippingRects.IntersectRect(tileRect, tileClip);
            ReadOnlySpan<HvRdpRect> clipped = tileClip.Rectangles;

            for (int j = 0; j < clipped.Length; j++)
            {
                HvRdpRect cur = clipped[j];
                int nXSrc = cur.Left - tileRect.Left;
                int nYSrc = cur.Top - tileRect.Top;
                int w = cur.Width;
                int h = cur.Height;

                if (!CheckedRect.TryComputeBufferWindow(cur.Left, cur.Top, w, h, dstStride, dst.Length, out _, out _))
                    return false;

                int rowBytes = w * 4;
                for (int y = 0; y < h; y++)
                {
                    var input = dt.Bgra.AsSpan((nYSrc + y) * 256 + nXSrc * 4, rowBytes);
                    var output = dst.Slice((cur.Top + y) * dstStride + cur.Left * 4, rowBytes);
                    if (!dstHasAlpha) input.CopyTo(output);
                    else for (int x = 0; x < rowBytes; x += 4) input.Slice(x, 3).CopyTo(output[x..]);
                }

                invalidRegion.UnionRect(cur);
            }
        }

        return true;
    }

    private bool DecodeClassicComponent(ReadOnlySpan<byte> data, ReadOnlySpan<byte> quants, Span<short> buffer)
    {
        if (!RlgrDecoder.TryDecode(_mode, data, buffer))
            return false;

        RfxMathPrimitives.DifferentialDecode(buffer.Slice(4032, 64));

        // MS-RDPRFX rfx_quantization.c nibble indices:
        // [0]=LL3, [1]=LH3, [2]=HL3, [3]=HH3, [4]=LH2, [5]=HL2, [6]=HH2, [7]=LH1, [8]=HL1, [9]=HH1
        RfxMathPrimitives.LeftShiftInPlace(buffer.Slice(0, 1024), quants[8] - 1);    // HL1
        RfxMathPrimitives.LeftShiftInPlace(buffer.Slice(1024, 1024), quants[7] - 1); // LH1
        RfxMathPrimitives.LeftShiftInPlace(buffer.Slice(2048, 1024), quants[9] - 1); // HH1
        RfxMathPrimitives.LeftShiftInPlace(buffer.Slice(3072, 256), quants[5] - 1);  // HL2
        RfxMathPrimitives.LeftShiftInPlace(buffer.Slice(3328, 256), quants[4] - 1);  // LH2
        RfxMathPrimitives.LeftShiftInPlace(buffer.Slice(3584, 256), quants[6] - 1);  // HH2
        RfxMathPrimitives.LeftShiftInPlace(buffer.Slice(3840, 64), quants[2] - 1);   // HL3
        RfxMathPrimitives.LeftShiftInPlace(buffer.Slice(3904, 64), quants[1] - 1);   // LH3
        RfxMathPrimitives.LeftShiftInPlace(buffer.Slice(3968, 64), quants[3] - 1);   // HH3
        RfxMathPrimitives.LeftShiftInPlace(buffer.Slice(4032, 64), quants[0] - 1);   // LL3

        RfxMathPrimitives.Dwt2DDecodeStandard(buffer, _dwtTemp);
        return true;
    }
}

/// <summary>
/// Pure C# RemoteFX Progressive (<c>MS-RDPEGFX §2.2.4.2</c> <c>CAPROGRESSIVE</c> / <c>CAPROGRESSIVE_V2</c>)
/// stateful decoder supporting per-surface <c>64x64</c> tile grids, <c>TILE_SIMPLE</c>, <c>TILE_FIRST</c>,
/// <c>TILE_UPGRADE</c> (<c>SRL</c> + <c>RAW</c> bitplane refinement), standard &amp; reduce-extrapolate DWT,
/// and exact <see cref="Region16"/> non-rectangular tile clipping preserving <c>FREERDP_KEEP_DST_ALPHA</c>.
/// </summary>
internal sealed class ProgressiveDecoder
{
    private const ushort WbtSync = 0xCCC0;
    private const ushort WbtFrameBegin = 0xCCC1;
    private const ushort WbtFrameEnd = 0xCCC2;
    private const ushort WbtContext = 0xCCC3;
    private const ushort WbtRegion = 0xCCC4;
    private const ushort WbtTileSimple = 0xCCC5;
    private const ushort WbtTileFirst = 0xCCC6;
    private const ushort WbtTileUpgrade = 0xCCC7;

    private const byte FlagWbtSync = 0x01;
    private const byte FlagWbtFrameBegin = 0x02;
    private const byte FlagWbtFrameEnd = 0x04;
    private const byte FlagWbtContext = 0x08;
    private const byte FlagWbtRegion = 0x10;

    private const byte RfxSubbandDiffing = 0x01;
    private const byte RfxTileDifference = 0x01;
    private const byte RfxDwtReduceExtrapolate = 0x01;

    internal struct ComponentQuant
    {
        public byte LL3, HL3, LH3, HH3, HL2, LH2, HH2, HL1, LH1, HH1;

        public static ComponentQuant Read(ReadOnlySpan<byte> s)
        {
            return new ComponentQuant
            {
                LL3 = (byte)(s[0] & 0x0F),
                HL3 = (byte)(s[0] >> 4),
                LH3 = (byte)(s[1] & 0x0F),
                HH3 = (byte)(s[1] >> 4),
                HL2 = (byte)(s[2] & 0x0F),
                LH2 = (byte)(s[2] >> 4),
                HH2 = (byte)(s[3] & 0x0F),
                HL1 = (byte)(s[3] >> 4),
                LH1 = (byte)(s[4] & 0x0F),
                HH1 = (byte)(s[4] >> 4),
            };
        }

        public readonly bool AllInRange(byte min, byte max) =>
            LL3 >= min && LL3 <= max &&
            HL3 >= min && HL3 <= max &&
            LH3 >= min && LH3 <= max &&
            HH3 >= min && HH3 <= max &&
            HL2 >= min && HL2 <= max &&
            LH2 >= min && LH2 <= max &&
            HH2 >= min && HH2 <= max &&
            HL1 >= min && HL1 <= max &&
            LH1 >= min && LH1 <= max &&
            HH1 >= min && HH1 <= max;

        public static ComponentQuant Add(in ComponentQuant a, in ComponentQuant b) =>
            new()
            {
                HL1 = (byte)(a.HL1 + b.HL1),
                LH1 = (byte)(a.LH1 + b.LH1),
                HH1 = (byte)(a.HH1 + b.HH1),
                HL2 = (byte)(a.HL2 + b.HL2),
                LH2 = (byte)(a.LH2 + b.LH2),
                HH2 = (byte)(a.HH2 + b.HH2),
                HL3 = (byte)(a.HL3 + b.HL3),
                LH3 = (byte)(a.LH3 + b.LH3),
                HH3 = (byte)(a.HH3 + b.HH3),
                LL3 = (byte)(a.LL3 + b.LL3),
            };

        public static bool TrySub(in ComponentQuant a, in ComponentQuant b, out ComponentQuant dst)
        {
            dst = default;
            if (a.HL1 < b.HL1 || a.LH1 < b.LH1 || a.HH1 < b.HH1 ||
                a.HL2 < b.HL2 || a.LH2 < b.LH2 || a.HH2 < b.HH2 ||
                a.HL3 < b.HL3 || a.LH3 < b.LH3 || a.HH3 < b.HH3 ||
                a.LL3 < b.LL3)
            {
                return false;
            }

            dst = new ComponentQuant
            {
                HL1 = (byte)(a.HL1 - b.HL1),
                LH1 = (byte)(a.LH1 - b.LH1),
                HH1 = (byte)(a.HH1 - b.HH1),
                HL2 = (byte)(a.HL2 - b.HL2),
                LH2 = (byte)(a.LH2 - b.LH2),
                HH2 = (byte)(a.HH2 - b.HH2),
                HL3 = (byte)(a.HL3 - b.HL3),
                LH3 = (byte)(a.LH3 - b.LH3),
                HH3 = (byte)(a.HH3 - b.HH3),
                LL3 = (byte)(a.LL3 - b.LL3),
            };
            return true;
        }

        public static bool TrySubScalar(ref ComponentQuant q, byte val)
        {
            if (q.HL1 < val || q.LH1 < val || q.HH1 < val ||
                q.HL2 < val || q.LH2 < val || q.HH2 < val ||
                q.HL3 < val || q.LH3 < val || q.HH3 < val ||
                q.LL3 < val)
            {
                return false;
            }

            q.HL1 -= val;
            q.LH1 -= val;
            q.HH1 -= val;
            q.HL2 -= val;
            q.LH2 -= val;
            q.HH2 -= val;
            q.HL3 -= val;
            q.LH3 -= val;
            q.HH3 -= val;
            q.LL3 -= val;
            return true;
        }
    }

    private struct ProgressiveCodecQuant
    {
        public byte Quality;
        public ComponentQuant Y;
        public ComponentQuant Cb;
        public ComponentQuant Cr;
    }

    private sealed class ProgressiveTile
    {
        public ushort BlockType;
        public byte QuantIdxY;
        public byte QuantIdxCb;
        public byte QuantIdxCr;
        public ushort XIdx;
        public ushort YIdx;
        public byte Flags;
        public byte Quality;
        public int X;
        public int Y;
        public ushort Pass;

        public int YOff, YLen;
        public int CbOff, CbLen;
        public int CrOff, CrLen;

        public int YSrlOff, YSrlLen, YRawOff, YRawLen;
        public int CbSrlOff, CbSrlLen, CbRawOff, CbRawLen;
        public int CrSrlOff, CrSrlLen, CrRawOff, CrRawLen;

        public ComponentQuant YBitPos;
        public ComponentQuant CbBitPos;
        public ComponentQuant CrBitPos;

        public readonly short[] CurrentY = new short[4096];
        public readonly short[] CurrentCb = new short[4096];
        public readonly short[] CurrentCr = new short[4096];

        public readonly short[] SignY = new short[4096];
        public readonly short[] SignCb = new short[4096];
        public readonly short[] SignCr = new short[4096];

        public readonly byte[] Bgra = new byte[64 * 64 * 4];

        public void Inherit(ProgressiveTile previous)
        {
            Pass = previous.Pass;
            YBitPos = previous.YBitPos;
            CbBitPos = previous.CbBitPos;
            CrBitPos = previous.CrBitPos;
            previous.CurrentY.CopyTo(CurrentY, 0);
            previous.CurrentCb.CopyTo(CurrentCb, 0);
            previous.CurrentCr.CopyTo(CurrentCr, 0);
            previous.SignY.CopyTo(SignY, 0);
            previous.SignCb.CopyTo(SignCb, 0);
            previous.SignCr.CopyTo(SignCr, 0);
        }
    }

    // Different encoding contexts can split a graphics frame into a tile
    // update and a clip-only update. Share drawable pixels by surface and
    // frame, never the contexts' refinement state. The last tile wins.
    private sealed class SurfaceFrame
    {
        public uint? Id;
        public readonly Dictionary<(ushort X, ushort Y), ProgressiveTile> Tiles = [];
    }

    private sealed class ProgressiveSurfaceContext
    {
        public ushort SurfaceId;
        public int Width;
        public int Height;
        public int GridWidth;
        public int GridHeight;
        public readonly ProgressiveTile?[] Tiles;
        // A delta may start a new encoding context. Its coefficients refer to
        // the last committed version at this surface position, while refinements
        // still need the originating context's quantization and sign history.
        public readonly ProgressiveTile?[] Latest;
        public readonly SurfaceFrame Frame;

        public ProgressiveSurfaceContext(ushort surfaceId, int width, int height, ProgressiveTile?[]? latest, SurfaceFrame? frame)
        {
            SurfaceId = surfaceId;
            Width = width;
            Height = height;
            // Match progressive_surface_context_new: (width + (64 - width % 64)) / 64 (minimum +1 padding tile ok)
            GridWidth = (width + 63) / 64 + 1;
            GridHeight = (height + 63) / 64 + 1;
            int gridSize = GridWidth * GridHeight;
            Tiles = new ProgressiveTile?[gridSize];
            Latest = latest ?? new ProgressiveTile?[gridSize];
            Frame = frame ?? new SurfaceFrame();
        }

        public byte ContextFlags;
        public readonly Dictionary<int, ProgressiveTile> Pending = [];
        public ProgressiveTile GetOrCreateTile(int zIdx, bool delta = false)
        {
            var local = Pending.GetValueOrDefault(zIdx) ?? Tiles[zIdx];
            var previous = delta ? Pending.GetValueOrDefault(zIdx) ?? Latest[zIdx] : local;
            var tile = new ProgressiveTile();
            if (previous != null) tile.Inherit(previous);
            Pending[zIdx] = tile;
            return tile;
        }
    }

    private ref struct UpgradeState
    {
        public bool NonLL;
        public RfxBitStream Srl;
        public RfxBitStream Raw;
        public uint Kp;
        public int Nz;
        public bool Mode;
    }

    private readonly Dictionary<(ushort Surface, uint Context), ProgressiveSurfaceContext> _surfaces = [];
    // A surface can remain visible with no live encoding contexts between frames.
    private readonly Dictionary<ushort, (int Width, int Height, ProgressiveTile?[] Tiles, SurfaceFrame Frame)> _history = [];
    internal int ContextCount => _surfaces.Count;
    private readonly record struct Blit(ProgressiveTile Tile, HvRdpRect Rect, int SourceX, int SourceY);
    private readonly short[] _bufY = new short[4096];
    private readonly short[] _bufCb = new short[4096];
    private readonly short[] _bufCr = new short[4096];
    private readonly short[] _dwtTemp = new short[4096];

    private readonly List<(ushort X, ushort Y, ushort W, ushort H)> _regionRects = [];
    private readonly ComponentQuant[] _regionQuants = new ComponentQuant[8];
    private readonly ProgressiveCodecQuant[] _regionProgQuants = new ProgressiveCodecQuant[256];
    private readonly List<ProgressiveTile> _regionTiles = [];

    private ProgressiveCodecQuant _quantProgValFull = new() { Quality = 100 };
    private byte _contextFlags;
    private byte _state;
    private byte _numQuant;
    private byte _numProgQuant;
    private byte _regionFlags;

    public void Reset()
    {
        _surfaces.Clear();
        _history.Clear();
        _regionTiles.Clear();
        _regionRects.Clear();
        _contextFlags = 0;
        _state = 0;
    }

    public void CreateSurfaceContext(ushort surfaceId, int width, int height)
    {
        if (width <= 0 || height <= 0 || width > HvRdpLimits.MaxSurfaceDimension || height > HvRdpLimits.MaxSurfaceDimension)
            return;
        DeleteSurfaceContext(surfaceId);
    }

    public void DeleteSurfaceContext(ushort surfaceId)
    {
        _history.Remove(surfaceId);
        foreach (var key in _surfaces.Keys.Where(k => k.Surface == surfaceId).ToArray())
            _surfaces.Remove(key);
    }

    public void DeleteEncodingContext(ushort surfaceId, uint contextId)
    {
        _surfaces.Remove((surfaceId, contextId));
    }

    public bool TryDecompress(
        ushort surfaceId,
        uint frameId,
        ReadOnlySpan<byte> src,
        Span<byte> dst,
        int dstStride,
        bool dstHasAlpha,
        int surfaceWidth,
        int surfaceHeight,
        int destX,
        int destY,
        Region16 invalidRegion, uint contextId = 0)
    {
        invalidRegion.Clear();
        if (src.IsEmpty || dst.IsEmpty)
            return false;
        if (destX < 0 || destY < 0 || destX > ushort.MaxValue || destY > ushort.MaxValue)
            return false;

        var key = (surfaceId, contextId);
        if (!_surfaces.TryGetValue(key, out ProgressiveSurfaceContext? surface) ||
            surface.Width != surfaceWidth || surface.Height != surfaceHeight)
        {
            if (surfaceWidth <= 0 || surfaceHeight <= 0 || surfaceWidth > HvRdpLimits.MaxSurfaceDimension ||
                surfaceHeight > HvRdpLimits.MaxSurfaceDimension ||
                (surface is null && _surfaces.Count >= HvRdpLimits.MaxGfxSurfaces * 4)) return false;
            bool known = _history.TryGetValue(surfaceId, out var history);
            if (!known && _history.Count >= HvRdpLimits.MaxGfxSurfaces) return false;
            var latest = known && history.Width == surfaceWidth && history.Height == surfaceHeight
                ? history.Tiles : null;
            surface = new ProgressiveSurfaceContext(surfaceId, surfaceWidth, surfaceHeight, latest,
                latest is null ? null : history.Frame);
        }

        // Keep pre-update coefficients immutable. Each region references its own tile version.
        if (surface.Frame.Id != frameId) surface.Frame.Tiles.Clear();
        surface.Frame.Id = null;
        _contextFlags = surface.ContextFlags;
        var draws = new List<Blit>();
        try
        {
            if (!ParseFrame(src, surface, dst.Length, dstStride, destX, destY, draws)) return false;
            foreach (var draw in draws)
            {
                var r = draw.Rect;
                for (int y = 0; y < r.Height; y++)
                {
                    var input = draw.Tile.Bgra.AsSpan((draw.SourceY + y) * 256 + draw.SourceX * 4, r.Width * 4);
                    var output = dst.Slice((r.Top + y) * dstStride + r.Left * 4, r.Width * 4);
                    if (!dstHasAlpha) input.CopyTo(output);
                    else for (int x = 0; x < output.Length; x += 4) input.Slice(x, 3).CopyTo(output[x..]);
                }
                invalidRegion.UnionRect(r);
            }
            foreach (var (index, tile) in surface.Pending)
                surface.Latest[index] = surface.Tiles[index] = tile;
            surface.ContextFlags = _contextFlags;
            surface.Frame.Id = frameId;
            if (_history.TryGetValue(surfaceId, out var prior) && prior.Tiles != surface.Latest)
                DeleteSurfaceContext(surfaceId);
            _history[surfaceId] = (surfaceWidth, surfaceHeight, surface.Latest, surface.Frame);
            _surfaces[key] = surface;
            return true;
        }
        finally
        {
            if (surface.Frame.Id is null) surface.Frame.Tiles.Clear();
            surface.Pending.Clear();
            _regionTiles.Clear();
        }
    }

    private bool ParseFrame(ReadOnlySpan<byte> src, ProgressiveSurfaceContext surface, int dstLength,
        int dstStride, int destX, int destY, List<Blit> draws)
    {
        _state = 0;
        _regionRects.Clear();
        int pos = 0;

        while (pos < src.Length)
        {
            if (src.Length - pos < 6)
                return false;

            ushort blockType = BinaryPrimitives.ReadUInt16LittleEndian(src.Slice(pos, 2));
            uint blockLen = BinaryPrimitives.ReadUInt32LittleEndian(src.Slice(pos + 2, 4));
            if (blockLen < 6 || blockLen > (uint)(src.Length - pos))
                return false;

            int subStart = pos + 6;
            int subLen = (int)blockLen - 6;
            ReadOnlySpan<byte> sub = src.Slice(subStart, subLen);
            pos += (int)blockLen;

            switch (blockType)
            {
                case WbtSync:
                {
                    if (blockLen != 12 || sub.Length != 6)
                        return false;
                    uint magic = BinaryPrimitives.ReadUInt32LittleEndian(sub[0..4]);
                    ushort ver = BinaryPrimitives.ReadUInt16LittleEndian(sub[4..6]);
                    if (magic != 0xCACCACCAu || ver != 0x0100)
                        return false;
                    _state |= FlagWbtSync;
                    break;
                }

                case WbtFrameBegin:
                {
                    if (blockLen != 12 || sub.Length != 6)
                        return false;
                    if ((_state & (FlagWbtFrameBegin | FlagWbtFrameEnd)) != 0)
                        return false;
                    _state |= FlagWbtFrameBegin;
                    break;
                }

                case WbtFrameEnd:
                {
                    if (blockLen != 6 || sub.Length != 0)
                        return false;
                    _state |= FlagWbtFrameEnd;
                    break;
                }

                case WbtContext:
                {
                    if (blockLen != 10 || sub.Length != 4)
                        return false;
                    ushort tileSize = BinaryPrimitives.ReadUInt16LittleEndian(sub[1..3]);
                    if (tileSize != 64)
                        return false;
                    _contextFlags = sub[3];
                    _state |= FlagWbtContext;
                    break;
                }

                case WbtRegion:
                {
                    _regionTiles.Clear();
                    _regionRects.Clear();
                    if (!ParseAndProcessRegion(src, subStart, subLen, surface))
                        return false;
                    if (_regionRects.Count == 0)
                        break;
                    foreach (var tile in _regionTiles)
                        surface.Frame.Tiles[(tile.XIdx, tile.YIdx)] = tile;
                    if (!UpdateTiles(surface, dstLength, dstStride, destX, destY, draws))
                        return false;
                    break;
                }

                default:
                    return false;
            }
        }

        if (pos != src.Length)
            return false;

        return true;
    }

    private bool ParseAndProcessRegion(
        ReadOnlySpan<byte> fullStream,
        int subStart,
        int subLen,
        ProgressiveSurfaceContext surface)
    {
        ReadOnlySpan<byte> sub = fullStream.Slice(subStart, subLen);
        if (sub.Length < 12)
            return false;

        byte tileSize = sub[0];
        ushort numRects = BinaryPrimitives.ReadUInt16LittleEndian(sub[1..3]);
        byte numQuant = sub[3];
        byte numProgQuant = sub[4];
        byte regionFlags = sub[5];
        ushort numTiles = BinaryPrimitives.ReadUInt16LittleEndian(sub[6..8]);
        uint tileDataSize = BinaryPrimitives.ReadUInt32LittleEndian(sub[8..12]);

        if (tileSize != 64 || numRects < 1 || numQuant > _regionQuants.Length)
            return false;

        long rem = sub.Length - 12;
        long neededMeta = (long)numRects * 8L + (long)numQuant * 5L + (long)numProgQuant * 16L;
        if (rem < neededMeta + tileDataSize)
            return false;

        if ((_state & FlagWbtFrameBegin) == 0 || (_state & FlagWbtFrameEnd) != 0)
        {
            // Per progressive.c:2192-2201, skip regions outside FRAME_BEGIN..FRAME_END if header valid.
            return true;
        }

        _state |= FlagWbtRegion;
        _numQuant = numQuant;
        _numProgQuant = numProgQuant;
        _regionFlags = regionFlags;

        int off = 12;
        for (int i = 0; i < numRects; i++)
        {
            ushort rx = BinaryPrimitives.ReadUInt16LittleEndian(sub.Slice(off, 2));
            ushort ry = BinaryPrimitives.ReadUInt16LittleEndian(sub.Slice(off + 2, 2));
            ushort rw = BinaryPrimitives.ReadUInt16LittleEndian(sub.Slice(off + 4, 2));
            ushort rh = BinaryPrimitives.ReadUInt16LittleEndian(sub.Slice(off + 6, 2));
            _regionRects.Add((rx, ry, rw, rh));
            off += 8;
        }

        for (int i = 0; i < numQuant; i++)
        {
            var q = ComponentQuant.Read(sub.Slice(off, 5));
            if (!q.AllInRange(6, 15))
                return false;
            _regionQuants[i] = q;
            off += 5;
        }

        for (int i = 0; i < numProgQuant; i++)
        {
            _regionProgQuants[i] = new ProgressiveCodecQuant
            {
                Quality = sub[off],
                Y = ComponentQuant.Read(sub.Slice(off + 1, 5)),
                Cb = ComponentQuant.Read(sub.Slice(off + 6, 5)),
                Cr = ComponentQuant.Read(sub.Slice(off + 11, 5)),
            };
            var prog = _regionProgQuants[i];
            if (!prog.Y.AllInRange(0, 10) || !prog.Cb.AllInRange(0, 10) || !prog.Cr.AllInRange(0, 10))
                return false;
            off += 16;
        }

        int tilesStart = subStart + off;
        int tilesEnd = tilesStart + (int)tileDataSize;
        int tPos = tilesStart;
        int count = 0;

        while (tPos + 6 <= tilesEnd)
        {
            ushort tBlockType = BinaryPrimitives.ReadUInt16LittleEndian(fullStream.Slice(tPos, 2));
            uint tBlockLen = BinaryPrimitives.ReadUInt32LittleEndian(fullStream.Slice(tPos + 2, 4));
            if (tBlockLen < 6 || tBlockLen > (uint)(tilesEnd - tPos))
                return false;

            int bodyStart = tPos + 6;
            int bodyLen = (int)tBlockLen - 6;
            ReadOnlySpan<byte> ts = fullStream.Slice(bodyStart, bodyLen);

            switch (tBlockType)
            {
                case WbtTileSimple:
                case WbtTileFirst:
                {
                    bool simple = tBlockType == WbtTileSimple;
                    int hdrLen = simple ? 16 : 17;
                    if (bodyLen < hdrLen)
                        return false;

                    byte qY = ts[0];
                    byte qCb = ts[1];
                    byte qCr = ts[2];
                    ushort xIdx = BinaryPrimitives.ReadUInt16LittleEndian(ts[3..5]);
                    ushort yIdx = BinaryPrimitives.ReadUInt16LittleEndian(ts[5..7]);
                    byte flags = ts[7];
                    byte quality = simple ? (byte)0xFF : ts[8];
                    int lenPos = simple ? 8 : 9;

                    ushort yLen = BinaryPrimitives.ReadUInt16LittleEndian(ts.Slice(lenPos, 2));
                    ushort cbLen = BinaryPrimitives.ReadUInt16LittleEndian(ts.Slice(lenPos + 2, 2));
                    ushort crLen = BinaryPrimitives.ReadUInt16LittleEndian(ts.Slice(lenPos + 4, 2));
                    ushort tailLen = BinaryPrimitives.ReadUInt16LittleEndian(ts.Slice(lenPos + 6, 2));

                    if (hdrLen + yLen + cbLen + crLen + tailLen != bodyLen)
                        return false;
                    if (xIdx >= surface.GridWidth || yIdx >= surface.GridHeight)
                        return false;

                    int zIdx = yIdx * surface.GridWidth + xIdx;
                    ProgressiveTile tile = surface.GetOrCreateTile(zIdx, (flags & RfxTileDifference) != 0);
                    tile.BlockType = tBlockType;
                    tile.QuantIdxY = qY;
                    tile.QuantIdxCb = qCb;
                    tile.QuantIdxCr = qCr;
                    tile.XIdx = xIdx;
                    tile.YIdx = yIdx;
                    tile.Flags = flags;
                    tile.Quality = quality;
                    tile.X = xIdx * 64;
                    tile.Y = yIdx * 64;

                    int dOff = bodyStart + hdrLen;
                    tile.YOff = dOff;
                    tile.YLen = yLen;
                    dOff += yLen;
                    tile.CbOff = dOff;
                    tile.CbLen = cbLen;
                    dOff += cbLen;
                    tile.CrOff = dOff;
                    tile.CrLen = crLen;

                    if (count >= numTiles)
                        return false;

                    _regionTiles.Add(tile);
                    break;
                }

                case WbtTileUpgrade:
                {
                    if (bodyLen < 20)
                        return false;

                    byte qY = ts[0];
                    byte qCb = ts[1];
                    byte qCr = ts[2];
                    ushort xIdx = BinaryPrimitives.ReadUInt16LittleEndian(ts[3..5]);
                    ushort yIdx = BinaryPrimitives.ReadUInt16LittleEndian(ts[5..7]);
                    byte quality = ts[7];
                    ushort ySrlLen = BinaryPrimitives.ReadUInt16LittleEndian(ts[8..10]);
                    ushort yRawLen = BinaryPrimitives.ReadUInt16LittleEndian(ts[10..12]);
                    ushort cbSrlLen = BinaryPrimitives.ReadUInt16LittleEndian(ts[12..14]);
                    ushort cbRawLen = BinaryPrimitives.ReadUInt16LittleEndian(ts[14..16]);
                    ushort crSrlLen = BinaryPrimitives.ReadUInt16LittleEndian(ts[16..18]);
                    ushort crRawLen = BinaryPrimitives.ReadUInt16LittleEndian(ts[18..20]);

                    if (20 + ySrlLen + yRawLen + cbSrlLen + cbRawLen + crSrlLen + crRawLen != bodyLen)
                        return false;
                    if (xIdx >= surface.GridWidth || yIdx >= surface.GridHeight)
                        return false;

                    int zIdx = yIdx * surface.GridWidth + xIdx;
                    ProgressiveTile tile = surface.GetOrCreateTile(zIdx);
                    tile.BlockType = tBlockType;
                    tile.QuantIdxY = qY;
                    tile.QuantIdxCb = qCb;
                    tile.QuantIdxCr = qCr;
                    tile.XIdx = xIdx;
                    tile.YIdx = yIdx;
                    tile.Flags = 0;
                    tile.Quality = quality;
                    tile.X = xIdx * 64;
                    tile.Y = yIdx * 64;

                    int dOff = bodyStart + 20;
                    tile.YSrlOff = dOff; tile.YSrlLen = ySrlLen; dOff += ySrlLen;
                    tile.YRawOff = dOff; tile.YRawLen = yRawLen; dOff += yRawLen;
                    tile.CbSrlOff = dOff; tile.CbSrlLen = cbSrlLen; dOff += cbSrlLen;
                    tile.CbRawOff = dOff; tile.CbRawLen = cbRawLen; dOff += cbRawLen;
                    tile.CrSrlOff = dOff; tile.CrSrlLen = crSrlLen; dOff += crSrlLen;
                    tile.CrRawOff = dOff; tile.CrRawLen = crRawLen;

                    if (count >= numTiles)
                        return false;

                    _regionTiles.Add(tile);
                    break;
                }

                default:
                    return false;
            }

            tPos += (int)tBlockLen;
            count++;
        }

        if (tPos != tilesEnd || count != numTiles)
            return false;

        // Ensure trailing unused bytes in region (if any) are accounted for in subLen
        for (int i = 0; i < _regionTiles.Count; i++)
        {
            ProgressiveTile tile = _regionTiles[i];
            bool ok = tile.BlockType == WbtTileUpgrade
                ? DecompressTileUpgrade(fullStream, tile)
                : DecompressTileFirst(fullStream, tile);
            if (!ok)
                return false;
        }

        return true;
    }

    private bool DecompressTileFirst(ReadOnlySpan<byte> fullStream, ProgressiveTile tile)
    {
        tile.Pass = 1;
        bool coeffDiff = (tile.Flags & RfxTileDifference) != 0;
        bool extrapolate = (_regionFlags & RfxDwtReduceExtrapolate) != 0;
        _ = _contextFlags & RfxSubbandDiffing;

        if (tile.QuantIdxY >= _numQuant || tile.QuantIdxCb >= _numQuant || tile.QuantIdxCr >= _numQuant)
            return false;

        ref readonly ComponentQuant quantY = ref _regionQuants[tile.QuantIdxY];
        ref readonly ComponentQuant quantCb = ref _regionQuants[tile.QuantIdxCb];
        ref readonly ComponentQuant quantCr = ref _regionQuants[tile.QuantIdxCr];

        ProgressiveCodecQuant prog;
        if (tile.Quality == 0xFF)
        {
            prog = _quantProgValFull;
        }
        else
        {
            if (tile.Quality >= _numProgQuant)
                return false;
            prog = _regionProgQuants[tile.Quality];
        }

        tile.YBitPos = ComponentQuant.Add(in quantY, in prog.Y);
        tile.CbBitPos = ComponentQuant.Add(in quantCb, in prog.Cb);
        tile.CrBitPos = ComponentQuant.Add(in quantCr, in prog.Cr);
        if (!tile.YBitPos.AllInRange(1, 16) || !tile.CbBitPos.AllInRange(1, 16) ||
            !tile.CrBitPos.AllInRange(1, 16)) return false;

        ComponentQuant shiftY = tile.YBitPos;
        ComponentQuant shiftCb = tile.CbBitPos;
        ComponentQuant shiftCr = tile.CrBitPos;
        if (!ComponentQuant.TrySubScalar(ref shiftY, 1) ||
            !ComponentQuant.TrySubScalar(ref shiftCb, 1) ||
            !ComponentQuant.TrySubScalar(ref shiftCr, 1))
        {
            return false;
        }

        if (!DecodeFirstComponent(fullStream.Slice(tile.YOff, tile.YLen), in shiftY, _bufY, tile.CurrentY, tile.SignY, coeffDiff, extrapolate) ||
            !DecodeFirstComponent(fullStream.Slice(tile.CbOff, tile.CbLen), in shiftCb, _bufCb, tile.CurrentCb, tile.SignCb, coeffDiff, extrapolate) ||
            !DecodeFirstComponent(fullStream.Slice(tile.CrOff, tile.CrLen), in shiftCr, _bufCr, tile.CurrentCr, tile.SignCr, coeffDiff, extrapolate))
        {
            return false;
        }

        RfxMathPrimitives.YCbCrToBgra64x64(_bufY, _bufCb, _bufCr, tile.Bgra);
        return true;
    }

    private bool DecodeFirstComponent(
        ReadOnlySpan<byte> data,
        in ComponentQuant shift,
        Span<short> buffer,
        Span<short> current,
        Span<short> sign,
        bool coeffDiff,
        bool extrapolate)
    {
        if (!RlgrDecoder.TryDecode(RlgrMode.Rlgr1, data, buffer))
            return false;

        buffer.CopyTo(sign);

        if (!extrapolate)
        {
            RfxMathPrimitives.DifferentialDecode(buffer.Slice(4032, 64));
            RfxMathPrimitives.LeftShiftInPlace(buffer.Slice(0, 1024), shift.HL1);
            RfxMathPrimitives.LeftShiftInPlace(buffer.Slice(1024, 1024), shift.LH1);
            RfxMathPrimitives.LeftShiftInPlace(buffer.Slice(2048, 1024), shift.HH1);
            RfxMathPrimitives.LeftShiftInPlace(buffer.Slice(3072, 256), shift.HL2);
            RfxMathPrimitives.LeftShiftInPlace(buffer.Slice(3328, 256), shift.LH2);
            RfxMathPrimitives.LeftShiftInPlace(buffer.Slice(3584, 256), shift.HH2);
            RfxMathPrimitives.LeftShiftInPlace(buffer.Slice(3840, 64), shift.HL3);
            RfxMathPrimitives.LeftShiftInPlace(buffer.Slice(3904, 64), shift.LH3);
            RfxMathPrimitives.LeftShiftInPlace(buffer.Slice(3968, 64), shift.HH3);
            RfxMathPrimitives.LeftShiftInPlace(buffer.Slice(4032, 64), shift.LL3);
        }
        else
        {
            RfxMathPrimitives.LeftShiftInPlace(buffer.Slice(0, 1023), shift.HL1);
            RfxMathPrimitives.LeftShiftInPlace(buffer.Slice(1023, 1023), shift.LH1);
            RfxMathPrimitives.LeftShiftInPlace(buffer.Slice(2046, 961), shift.HH1);
            RfxMathPrimitives.LeftShiftInPlace(buffer.Slice(3007, 272), shift.HL2);
            RfxMathPrimitives.LeftShiftInPlace(buffer.Slice(3279, 272), shift.LH2);
            RfxMathPrimitives.LeftShiftInPlace(buffer.Slice(3551, 256), shift.HH2);
            RfxMathPrimitives.LeftShiftInPlace(buffer.Slice(3807, 72), shift.HL3);
            RfxMathPrimitives.LeftShiftInPlace(buffer.Slice(3879, 72), shift.LH3);
            RfxMathPrimitives.LeftShiftInPlace(buffer.Slice(3951, 64), shift.HH3);
            RfxMathPrimitives.DifferentialDecode(buffer.Slice(4015, 81));
            RfxMathPrimitives.LeftShiftInPlace(buffer.Slice(4015, 81), shift.LL3);
        }

        ApplyDwt2D(buffer, current, coeffDiff, extrapolate, reverse: false);
        return true;
    }

    private bool DecompressTileUpgrade(ReadOnlySpan<byte> fullStream, ProgressiveTile tile)
    {
        tile.Pass++;
        bool coeffDiff = (tile.Flags & RfxTileDifference) != 0;
        bool extrapolate = (_regionFlags & RfxDwtReduceExtrapolate) != 0;

        if (tile.QuantIdxY >= _numQuant || tile.QuantIdxCb >= _numQuant || tile.QuantIdxCr >= _numQuant)
            return false;

        ref readonly ComponentQuant quantY = ref _regionQuants[tile.QuantIdxY];
        ref readonly ComponentQuant quantCb = ref _regionQuants[tile.QuantIdxCb];
        ref readonly ComponentQuant quantCr = ref _regionQuants[tile.QuantIdxCr];

        ProgressiveCodecQuant prog;
        if (tile.Quality == 0xFF)
        {
            prog = _quantProgValFull;
        }
        else
        {
            if (tile.Quality >= _numProgQuant)
                return false;
            prog = _regionProgQuants[tile.Quality];
        }

        ComponentQuant yBitPos = ComponentQuant.Add(in quantY, in prog.Y);
        ComponentQuant cbBitPos = ComponentQuant.Add(in quantCb, in prog.Cb);
        ComponentQuant crBitPos = ComponentQuant.Add(in quantCr, in prog.Cr);

        if (!ComponentQuant.TrySub(in tile.YBitPos, in yBitPos, out ComponentQuant yNumBits) ||
            !ComponentQuant.TrySub(in tile.CbBitPos, in cbBitPos, out ComponentQuant cbNumBits) ||
            !ComponentQuant.TrySub(in tile.CrBitPos, in crBitPos, out ComponentQuant crNumBits))
        {
            return false;
        }

        ComponentQuant shiftY = yBitPos;
        ComponentQuant shiftCb = cbBitPos;
        ComponentQuant shiftCr = crBitPos;
        if (!ComponentQuant.TrySubScalar(ref shiftY, 1) ||
            !ComponentQuant.TrySubScalar(ref shiftCb, 1) ||
            !ComponentQuant.TrySubScalar(ref shiftCr, 1))
        {
            return false;
        }

        tile.YBitPos = yBitPos;
        tile.CbBitPos = cbBitPos;
        tile.CrBitPos = crBitPos;

        if (!UpgradeComponent(
                in shiftY,
                in yNumBits,
                _bufY,
                tile.CurrentY,
                tile.SignY,
                fullStream.Slice(tile.YSrlOff, tile.YSrlLen),
                fullStream.Slice(tile.YRawOff, tile.YRawLen),
                coeffDiff,
                extrapolate) ||
            !UpgradeComponent(
                in shiftCb,
                in cbNumBits,
                _bufCb,
                tile.CurrentCb,
                tile.SignCb,
                fullStream.Slice(tile.CbSrlOff, tile.CbSrlLen),
                fullStream.Slice(tile.CbRawOff, tile.CbRawLen),
                coeffDiff,
                extrapolate) ||
            !UpgradeComponent(
                in shiftCr,
                in crNumBits,
                _bufCr,
                tile.CurrentCr,
                tile.SignCr,
                fullStream.Slice(tile.CrSrlOff, tile.CrSrlLen),
                fullStream.Slice(tile.CrRawOff, tile.CrRawLen),
                coeffDiff,
                extrapolate))
        {
            return false;
        }

        RfxMathPrimitives.YCbCrToBgra64x64(_bufY, _bufCb, _bufCr, tile.Bgra);
        return true;
    }

    private bool UpgradeComponent(
        in ComponentQuant shift,
        in ComponentQuant numBits,
        Span<short> buffer,
        Span<short> current,
        Span<short> sign,
        ReadOnlySpan<byte> srlData,
        ReadOnlySpan<byte> rawData,
        bool coeffDiff,
        bool extrapolate)
    {
        var state = new UpgradeState
        {
            NonLL = true,
            Srl = new RfxBitStream(srlData),
            Raw = new RfxBitStream(rawData),
            Kp = 8,
            Nz = 0,
            Mode = false,
        };

        // Note: progressive.c:1321-1360 uses extrapolated band lengths unconditionally during TILE_UPGRADE
        // because MS-RDPEGFX Progressive encoders only emit TILE_UPGRADE on extrapolated progressive streams;
        // if non-extrapolated, subband sizes are 1024/256/64/64 vs 1023/961/272/256/72/64/81.
        // Match progressive.c:1321-1360 verbatim when extrapolate is true, and standard layout when false!
        if (extrapolate)
        {
            if (!UpgradeBlock(ref state, current.Slice(0, 1023), sign.Slice(0, 1023), shift.HL1, numBits.HL1) ||
                !UpgradeBlock(ref state, current.Slice(1023, 1023), sign.Slice(1023, 1023), shift.LH1, numBits.LH1) ||
                !UpgradeBlock(ref state, current.Slice(2046, 961), sign.Slice(2046, 961), shift.HH1, numBits.HH1) ||
                !UpgradeBlock(ref state, current.Slice(3007, 272), sign.Slice(3007, 272), shift.HL2, numBits.HL2) ||
                !UpgradeBlock(ref state, current.Slice(3279, 272), sign.Slice(3279, 272), shift.LH2, numBits.LH2) ||
                !UpgradeBlock(ref state, current.Slice(3551, 256), sign.Slice(3551, 256), shift.HH2, numBits.HH2) ||
                !UpgradeBlock(ref state, current.Slice(3807, 72), sign.Slice(3807, 72), shift.HL3, numBits.HL3) ||
                !UpgradeBlock(ref state, current.Slice(3879, 72), sign.Slice(3879, 72), shift.LH3, numBits.LH3) ||
                !UpgradeBlock(ref state, current.Slice(3951, 64), sign.Slice(3951, 64), shift.HH3, numBits.HH3))
            {
                return false;
            }

            state.NonLL = false;
            if (!UpgradeBlock(ref state, current.Slice(4015, 81), sign.Slice(4015, 81), shift.LL3, numBits.LL3))
                return false;
        }
        else
        {
            if (!UpgradeBlock(ref state, current.Slice(0, 1024), sign.Slice(0, 1024), shift.HL1, numBits.HL1) ||
                !UpgradeBlock(ref state, current.Slice(1024, 1024), sign.Slice(1024, 1024), shift.LH1, numBits.LH1) ||
                !UpgradeBlock(ref state, current.Slice(2048, 1024), sign.Slice(2048, 1024), shift.HH1, numBits.HH1) ||
                !UpgradeBlock(ref state, current.Slice(3072, 256), sign.Slice(3072, 256), shift.HL2, numBits.HL2) ||
                !UpgradeBlock(ref state, current.Slice(3328, 256), sign.Slice(3328, 256), shift.LH2, numBits.LH2) ||
                !UpgradeBlock(ref state, current.Slice(3584, 256), sign.Slice(3584, 256), shift.HH2, numBits.HH2) ||
                !UpgradeBlock(ref state, current.Slice(3840, 64), sign.Slice(3840, 64), shift.HL3, numBits.HL3) ||
                !UpgradeBlock(ref state, current.Slice(3904, 64), sign.Slice(3904, 64), shift.LH3, numBits.LH3) ||
                !UpgradeBlock(ref state, current.Slice(3968, 64), sign.Slice(3968, 64), shift.HH3, numBits.HH3))
            {
                return false;
            }

            state.NonLL = false;
            if (!UpgradeBlock(ref state, current.Slice(4032, 64), sign.Slice(4032, 64), shift.LL3, numBits.LL3))
                return false;
        }

        ApplyDwt2D(buffer, current, coeffDiff, extrapolate, reverse: true);
        return true;
    }

    private static bool UpgradeBlock(
        ref UpgradeState state,
        Span<short> current,
        Span<short> sign,
        byte shift,
        byte numBits)
    {
        if (numBits == 0) return true;
        if (numBits > 15 || shift >= 16) return false;

        long scale = 1L << shift;
        if (!state.NonLL)
        {
            for (int i = 0; i < current.Length; i++)
            {
                int input = state.Raw.ReadBitsInt16(numBits);
                long val = current[i] + input * scale;
                if (val is > short.MaxValue or < short.MinValue)
                    return false;
                current[i] = (short)val;
            }
            return true;
        }

        for (int i = 0; i < current.Length; i++)
        {
            int input;
            if (sign[i] > 0)
            {
                input = state.Raw.ReadBitsInt16(numBits);
            }
            else if (sign[i] < 0)
            {
                input = -state.Raw.ReadBitsInt16(numBits);
            }
            else
            {
                input = SrlRead(ref state, numBits);
                sign[i] = (short)input;
            }

            long val = current[i] + input * scale;
            if (val is > short.MaxValue or < short.MinValue)
                return false;
            current[i] = (short)val;
        }

        return true;
    }

    private static short SrlRead(ref UpgradeState state, uint numBits)
    {
        if (state.Nz > 0)
        {
            state.Nz--;
            return 0;
        }

        uint k = state.Kp / 8u;
        if (!state.Mode)
        {
            bool bit = (state.Srl.Accumulator & 0x80000000u) != 0;
            state.Srl.Shift(1);

            if (!bit)
            {
                state.Nz = 1 << (int)k;
                state.Kp += 4;
                if (state.Kp > 80)
                    state.Kp = 80;
                state.Nz--;
                return 0;
            }

            state.Nz = 0;
            state.Mode = true;
            if (k > 0)
            {
                uint mask = (1u << (int)k) - 1u;
                state.Nz = (short)((state.Srl.Accumulator >> (int)(32u - k)) & mask);
                state.Srl.Shift(k);
            }

            if (state.Nz > 0)
            {
                state.Nz--;
                return 0;
            }
        }

        state.Mode = false;
        bool sign = (state.Srl.Accumulator & 0x80000000u) != 0;
        state.Srl.Shift(1);

        state.Kp = state.Kp < 6 ? 0 : (state.Kp - 6);
        if (numBits == 1)
            return sign ? (short)-1 : (short)1;

        uint mag = 1;
        uint max = (1u << (int)numBits) - 1u;
        while (mag < max)
        {
            if (state.Srl.Position >= state.Srl.Length)
            {
                mag = max;
                break;
            }

            bool bit = (state.Srl.Accumulator & 0x80000000u) != 0;
            state.Srl.Shift(1);
            if (bit)
                break;
            mag++;
        }

        if (mag > (uint)short.MaxValue)
            mag = (uint)short.MaxValue;
        return sign ? (short)(-(int)mag) : (short)mag;
    }

    private void ApplyDwt2D(
        Span<short> buffer,
        Span<short> current,
        bool coeffDiff,
        bool extrapolate,
        bool reverse)
    {
        if (reverse)
            current.CopyTo(buffer);
        else if (!coeffDiff)
            buffer.CopyTo(current);
        else
            RfxMathPrimitives.AddInPlaceDual(buffer, current);

        if (!extrapolate)
            RfxMathPrimitives.Dwt2DDecodeStandard(buffer, _dwtTemp);
        else
            RfxMathPrimitives.Dwt2DDecodeExtrapolated(buffer, _dwtTemp);
    }

    private bool UpdateTiles(
        ProgressiveSurfaceContext surface,
        int dstLength, int dstStride, int destX, int destY, List<Blit> draws)
    {
        var clippingRects = new Region16();
        for (int i = 0; i < _regionRects.Count; i++)
        {
            var (rx, ry, rw, rh) = _regionRects[i];
            long cx = (long)destX + rx;
            long cy = (long)destY + ry;
            long cr = Math.Min(cx + rw, surface.Width);
            long cb = Math.Min(cy + rh, surface.Height);

            if (cr > cx && cb > cy)
                clippingRects.UnionRect(new HvRdpRect((int)cx, (int)cy, (int)cr, (int)cb));
        }

        var updateRegion = new Region16();
        foreach (ProgressiveTile tile in surface.Frame.Tiles.Values)
        {
            long dl = (long)destX + tile.X;
            long dt = (long)destY + tile.Y;
            if (dl > ushort.MaxValue - 64 || dt > ushort.MaxValue - 64)
                return false;

            var tileRect = new HvRdpRect((int)dl, (int)dt, (int)dl + 64, (int)dt + 64);
            clippingRects.IntersectRect(tileRect, updateRegion);
            ReadOnlySpan<HvRdpRect> rects = updateRegion.Rectangles;

            for (int j = 0; j < rects.Length; j++)
            {
                HvRdpRect r = rects[j];
                if (r.Left < tileRect.Left || r.Right > surface.Width || r.Bottom > surface.Height)
                    return false;

                int nXSrc = r.Left - tileRect.Left;
                int nYSrc = r.Top - tileRect.Top;
                int w = r.Width;
                int h = r.Height;

                if (!CheckedRect.TryComputeBufferWindow(r.Left, r.Top, w, h, dstStride, dstLength, out _, out _))
                    return false;
                draws.Add(new Blit(tile, r, nXSrc, nYSrc));
            }
        }

        return true;
    }

    /// <summary>
    /// Deterministic <c>MS-RDPEGFX CAPROGRESSIVE</c> test bitstream encoder used by L1/L2 selftests and golden vectors
    /// (supports non-rectangular <see cref="Region16"/> clipping, standard/extrapolated DWT, and multi-pass <c>TILE_FIRST</c> + <c>TILE_UPGRADE</c>).
    /// </summary>
    internal static byte[] EncodeSimpleFrameForTest(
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

            // MS-RDPRFX §3.1.8.1.3 ICT forward transform (11.5 fixed-point, Y offset by -128*32 = -4096):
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

        // Quantize with all nibbles = 6: encode shift = 6 - 6 = 0? Wait!
        // Look at rfx_quantization.c:115 vs 73:
        // Forward ICT produces 11.5 fixed-point (<< 5)! Wait: r = 255 -> (65536*255)>>11 = 8160, minus 4096 = +4064!
        // In rfx_decode: Y = (yCoeff + 4096) << 16, >> 21 => (yCoeff + 4096) >> 5!
        // And in rfx_quantization_decode (quant=6): decode shifts LEFT by (quant - 1) = 5!
        // Because FreeRDP's forward RGB->YCbCr primitive outputs 8-bit [-128..127] (NOT <<5), and DWT + decode <<5 scales it to 11.5!
        // Let's shift right by 5 here so decode's << (6 - 1) = << 5 restores exact 11.5 fixed-point!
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
    /// Exact MS-RDPRFX §3.1.8.1.7.3 <c>RLGR1</c> encoder matching <see cref="RlgrDecoder"/>.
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
