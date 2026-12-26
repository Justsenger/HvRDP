using System.Buffers;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;

namespace HvRDP.Codecs;

/// <summary>
/// 2D 5/3 lifting discrete wavelet transform (standard and reduce-extrapolate), LL3 differential coding,
/// and 11.5 fixed-point YCbCr to BGRA32 color conversion.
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
        if (Vector256.IsHardwareAccelerated && shift < 16)
            for (; i <= data.Length - 16; i += 16)
                (Vector256.LoadUnsafe(ref data[i]) << shift).StoreUnsafe(ref data[i]);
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
        if (current.Length < dst.Length) throw new ArgumentException("Truncated coefficient history.");
        Span<short> cur = System.Runtime.InteropServices.MemoryMarshal.CreateSpan(
            ref System.Runtime.InteropServices.MemoryMarshal.GetReference(current), dst.Length);
        int i = 0;
        if (Vector128.IsHardwareAccelerated)
        {
            for (; i <= dst.Length - 8; i += 8)
            {
                Vector128<short> a = Vector128.Create((ReadOnlySpan<short>)dst.Slice(i, 8));
                Vector128<short> b = Vector128.Create(current.Slice(i, 8));
                Vector128<int> lo = Vector128.WidenLower(a) + Vector128.WidenLower(b);
                Vector128<int> hi = Vector128.WidenUpper(a) + Vector128.WidenUpper(b);
                lo = Vector128.Min(Vector128.Max(lo, Vector128.Create((int)short.MinValue)), Vector128.Create((int)short.MaxValue));
                hi = Vector128.Min(Vector128.Max(hi, Vector128.Create((int)short.MinValue)), Vector128.Create((int)short.MaxValue));
                Vector128<short> res = Vector128.Narrow(lo, hi);
                res.CopyTo(dst.Slice(i, 8));
                res.CopyTo(cur.Slice(i, 8));
            }
        }
        for (; i < dst.Length; i++)
        {
            short sum = (short)Math.Clamp(dst[i] + cur[i], short.MinValue, short.MaxValue);
            dst[i] = sum;
            cur[i] = sum;
        }
    }

    public static void AddInPlaceDual(Span<short> buffer, Span<short> current)
    {
        if (current.Length < buffer.Length) throw new ArgumentException("Truncated coefficient history.");
        int i = 0;
        if (System.Runtime.Intrinsics.X86.Avx2.IsSupported)
            for (; i <= buffer.Length - 16; i += 16)
            {
                var sum = System.Runtime.Intrinsics.X86.Avx2.AddSaturate(
                    Vector256.LoadUnsafe(ref buffer[i]), Vector256.LoadUnsafe(ref current[i]));
                sum.StoreUnsafe(ref buffer[i]);
                sum.StoreUnsafe(ref current[i]);
            }
        if (Vector128.IsHardwareAccelerated)
            for (; i <= buffer.Length - 8; i += 8)
            {
                var a = Vector128.LoadUnsafe(ref buffer[i]);
                var b = Vector128.LoadUnsafe(ref current[i]);
                var min = Vector128.Create((int)short.MinValue);
                var max = Vector128.Create((int)short.MaxValue);
                var sum = Vector128.Narrow(
                    Vector128.Clamp(Vector128.WidenLower(a) + Vector128.WidenLower(b), min, max),
                    Vector128.Clamp(Vector128.WidenUpper(a) + Vector128.WidenUpper(b), min, max));
                sum.StoreUnsafe(ref buffer[i]);
                sum.StoreUnsafe(ref current[i]);
            }
        for (; i < buffer.Length; i++)
            buffer[i] = current[i] = ClampI16(buffer[i] + current[i]);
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
    /// Converts 64x64 11.5 fixed-point YCbCr subband planes to top-down BGRA32.
    /// </summary>
    public static void YCbCrToBgra64x64(
        ReadOnlySpan<short> yPlane,
        ReadOnlySpan<short> cbPlane,
        ReadOnlySpan<short> crPlane,
        Span<byte> dstTileBgra)
        => ConvertPixels(yPlane[..4096], cbPlane, crPlane, dstTileBgra);

    internal static unsafe void ConvertPixels(ReadOnlySpan<short> yPlane, ReadOnlySpan<short> cbPlane,
        ReadOnlySpan<short> crPlane, Span<byte> dstTileBgra)
    {
        int count = yPlane.Length;
        if (count > cbPlane.Length || count > crPlane.Length || count > dstTileBgra.Length / 4)
            throw new ArgumentException("Incomplete color plane or destination.");
        int i = 0;
        fixed (short* py = yPlane, pcb = cbPlane, pcr = crPlane)
        fixed (byte* dst = dstTileBgra)
        {
            if (Vector256.IsHardwareAccelerated)
            {
                for (; i <= count - 8; i += 8)
                {
                    var y = Vector256.WidenLower(Vector128.Load(py + i).ToVector256Unsafe());
                    var cb = Vector256.WidenLower(Vector128.Load(pcb + i).ToVector256Unsafe());
                    var cr = Vector256.WidenLower(Vector128.Load(pcr + i).ToVector256Unsafe());
                    Pack(y, cb, cr).AsByte().Store(dst + i * 4);
                }
            }
            if (Vector128.IsHardwareAccelerated)
            {
                for (; i <= count - 4; i += 4)
                {
                    var y = Vector128.WidenLower(Vector64.Load(py + i).ToVector128Unsafe());
                    var cb = Vector128.WidenLower(Vector64.Load(pcb + i).ToVector128Unsafe());
                    var cr = Vector128.WidenLower(Vector64.Load(pcr + i).ToVector128Unsafe());
                    Pack(y, cb, cr).AsByte().Store(dst + i * 4);
                }
            }
            for (; i < count; i++)
            {
                int y = (py[i] + 4096) << 16;
                int cb = pcb[i], cr = pcr[i];
                dst[i * 4] = ClampByte(unchecked(cb * 115992 + y) >> 21);
                dst[i * 4 + 1] = ClampByte(unchecked(y - cb * 22527 - cr * 46819) >> 21);
                dst[i * 4 + 2] = ClampByte(unchecked(cr * 91916 + y) >> 21);
                dst[i * 4 + 3] = 255;
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<int> Pack(Vector256<int> y, Vector256<int> cb, Vector256<int> cr)
    {
        // Keep the original modulo-2^32 products and arithmetic right shifts.
        y = (y + Vector256.Create(4096)) << 16;
        var zero = Vector256<int>.Zero;
        var max = Vector256.Create(255);
        var b = Vector256.Clamp((cb * 115992 + y) >> 21, zero, max);
        var g = Vector256.Clamp((y - cb * 22527 - cr * 46819) >> 21, zero, max);
        var r = Vector256.Clamp((cr * 91916 + y) >> 21, zero, max);
        return b | (g << 8) | (r << 16) | Vector256.Create(-16777216);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<int> Pack(Vector128<int> y, Vector128<int> cb, Vector128<int> cr)
    {
        // Keep the original modulo-2^32 products and arithmetic right shifts.
        y = (y + Vector128.Create(4096)) << 16;
        var zero = Vector128<int>.Zero;
        var max = Vector128.Create(255);
        var b = Vector128.Clamp((cb * 115992 + y) >> 21, zero, max);
        var g = Vector128.Clamp((y - cb * 22527 - cr * 46819) >> 21, zero, max);
        var r = Vector128.Clamp((cr * 91916 + y) >> 21, zero, max);
        return b | (g << 8) | (r << 16) | Vector128.Create(-16777216);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static short ClampI16(int val) =>
        val < short.MinValue ? short.MinValue : (val > short.MaxValue ? short.MaxValue : (short)val);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static byte ClampByte(int val) =>
        val < 0 ? (byte)0 : (val > 255 ? (byte)255 : (byte)val);
}
