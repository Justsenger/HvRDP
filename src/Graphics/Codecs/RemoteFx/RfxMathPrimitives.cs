using System.Buffers;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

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

    // Source coefficients are still signed RLGR values. LL3 needs a prefix sum
    // before scaling, but refinement always uses its original (pre-sum) signs.
    internal static void ExpandBand(Span<short> buffer, Span<short> signs, Span<short> current,
        ReadOnlySpan<short> previous, int offset, int length, int shift, bool ll = false)
    {
        int end = offset + length;
        if (end > buffer.Length || end > signs.Length || end > current.Length ||
            (!previous.IsEmpty && end > previous.Length)) throw new ArgumentException("Incomplete band.");
        if (ll)
        {
            var low = buffer.Slice(offset, length);
            low.CopyTo(signs[offset..]);
            DifferentialDecode(low);
        }
        int i = offset;
        if (Avx2.IsSupported)
        {
            for (; i <= end - 16; i += 16)
            {
                var raw = Vector256.LoadUnsafe(ref buffer[i]);
                if (!ll) raw.StoreUnsafe(ref signs[i]);
                var value = raw << shift;
                if (!previous.IsEmpty) value = Avx2.AddSaturate(value, Vector256.LoadUnsafe(in previous[i]));
                value.StoreUnsafe(ref current[i]);
                value.StoreUnsafe(ref buffer[i]);
            }
        }
        if (Vector128.IsHardwareAccelerated)
        {
            for (; i <= end - 8; i += 8)
            {
                var raw = Vector128.LoadUnsafe(ref buffer[i]);
                if (!ll) raw.StoreUnsafe(ref signs[i]);
                var value = raw << shift;
                if (!previous.IsEmpty) value = Vector128.AddSaturate(value, Vector128.LoadUnsafe(in previous[i]));
                value.StoreUnsafe(ref current[i]);
                value.StoreUnsafe(ref buffer[i]);
            }
        }
        for (; i < end; i++)
        {
            if (!ll) signs[i] = buffer[i];
            short value = (short)(buffer[i] << shift);
            buffer[i] = current[i] = previous.IsEmpty ? value : ClampI16(previous[i] + value);
        }
    }

    public static void Dwt2DDecodeStandard(Span<short> buffer, Span<short> temp)
    {
        Dwt2DDecodeStandardBlock(buffer[3840..], temp, 8);
        Dwt2DDecodeStandardBlock(buffer[3072..], temp, 16);
        Dwt2DDecodeStandardBlock(buffer, temp, 32);
    }

    private static void Dwt2DDecodeStandardBlock(Span<short> buffer, Span<short> temp, int subbandWidth)
        => DecodeBlock(buffer, temp, subbandWidth, subbandWidth);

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

        DecodeBlock(buffer, temp, nBandL, nBandH);
    }

    private static void DecodeBlock(Span<short> buffer, Span<short> temp, int low, int high)
    {
        int width = low + high;
        int area = low * high;
        var hl = buffer[..area];
        var lh = buffer.Slice(area, area);
        var hh = buffer.Slice(2 * area, high * high);
        var ll = buffer.Slice(2 * area + high * high, low * low);
        var rows = temp[..(width * width)];
        ProgressiveIdwtX(ll, hl, rows[..(low * width)], low, high);
        ProgressiveIdwtX(lh, hh, rows[(low * width)..], low, high);
        ProgressiveIdwtY(rows, buffer[..rows.Length], low, high);
    }

    // floor((a+b)/2) without overflowing a signed short. An odd sum needs
    // +1 for ceil, or only for negative sums when truncating toward zero.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<short> Half(Vector256<short> a, Vector256<short> b, bool extrapolate, bool update)
    {
        var xor = a ^ b;
        var floor = (a & b) + (xor >> 1);
        if (extrapolate) return floor + (xor & (floor >>> 15));
        return update ? floor + (xor & Vector256<short>.One) : floor;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<short> Half(Vector128<short> a, Vector128<short> b, bool extrapolate, bool update)
    {
        var xor = a ^ b;
        var floor = (a & b) + (xor >> 1);
        if (extrapolate) return floor + (xor & (floor >>> 15));
        return update ? floor + (xor & Vector128<short>.One) : floor;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector<short> Half(Vector<short> a, Vector<short> b, bool extrapolate, bool update)
    {
        var xor = a ^ b;
        var floor = (a & b) + (xor >> 1);
        if (extrapolate) return floor + (xor & (floor >>> 15));
        return update ? floor + (xor & Vector<short>.One) : floor;
    }

    private static void ProgressiveIdwtX(ReadOnlySpan<short> low, ReadOnlySpan<short> high,
        Span<short> dst, int l, int h)
    {
        bool ext = l != h;
        int width = l + h;
        Span<short> even = stackalloc short[33];
        for (int row = 0; row < dst.Length; row += width)
        {
            if (!Vector128.IsHardwareAccelerated)
            {
                LiftScalar(low, high, dst[row..], l, h, 1);
            }
            else if (Avx2.IsSupported && h >= 16)
            {
                for (int x = 0; ; x = h - 16)
                {
                    var hi = Vector256.LoadUnsafe(in high[x]);
                    // Duplicate the left endpoint, carrying element 7 across the 128-bit lane.
                    var prev = x == 0
                        ? Avx2.AlignRight(hi.AsByte(), Avx2.Permute2x128(
                            Vector256.Create(high[0]), hi, 0x20).AsByte(), 14).AsInt16()
                        : Vector256.LoadUnsafe(in high[x - 1]);
                    Avx2.SubtractSaturate(Vector256.LoadUnsafe(in low[x]), Half(prev, hi, ext, true))
                        .StoreUnsafe(ref even[x]);
                    if (x == h - 16) break;
                }

                even[h] = !ext ? even[h - 1] : ClampI16(low[h] - (l == h + 1 ? high[h - 1] : high[h - 1] / 2));
                for (int x = 0; ; x = h - 16)
                {
                    var hi = Vector256.LoadUnsafe(in high[x]);
                    var a = Vector256.LoadUnsafe(ref even[x]);
                    var predict = Half(a, Vector256.LoadUnsafe(ref even[x + 1]), ext, false);
                    var odd = Avx2.AddSaturate(Avx2.AddSaturate(predict, hi), hi);
                    a = Avx2.Permute4x64(a.AsInt64(), 0xD8).AsInt16();
                    odd = Avx2.Permute4x64(odd.AsInt64(), 0xD8).AsInt16();
                    Avx2.UnpackLow(a, odd).StoreUnsafe(ref dst[row + 2 * x]);
                    Avx2.UnpackHigh(a, odd).StoreUnsafe(ref dst[row + 2 * x + 16]);
                    if (x == h - 16) break;
                }
                if (ext) dst[row + 2 * h] = even[h];
                if (l == h + 2) dst[row + 2 * h + 1] = (short)((even[h] + low[h + 1]) / 2);
            }
            else
            {
                // h is 8, 16, 31 or 32. Overlap the last vector for 31.
                for (int x = 0; ; x = Math.Min(x + 8, h - 8))
                {
                    var hi = Vector128.LoadUnsafe(in high[x]);
                    var prev = x == 0
                        ? Vector128.Shuffle(hi, Vector128.Create((short)0, 0, 1, 2, 3, 4, 5, 6))
                        : Vector128.LoadUnsafe(in high[x - 1]);
                    Vector128.SubtractSaturate(Vector128.LoadUnsafe(in low[x]), Half(prev, hi, ext, true))
                        .StoreUnsafe(ref even[x]);
                    if (x == h - 8) break;
                }

                even[h] = !ext ? even[h - 1] : ClampI16(low[h] - (l == h + 1 ? high[h - 1] : high[h - 1] / 2));
                for (int x = 0; ; x = Math.Min(x + 8, h - 8))
                {
                    var hi = Vector128.LoadUnsafe(in high[x]);
                    var a = Vector128.LoadUnsafe(ref even[x]);
                    var predict = Half(a, Vector128.LoadUnsafe(ref even[x + 1]), ext, false);
                    // Both additions move in the same direction, so saturation
                    // after each one is equivalent to clamp(predict + 2*hi).
                    var odd = Vector128.AddSaturate(Vector128.AddSaturate(predict, hi), hi);
                    var first = Vector128.WidenLower(a.AsUInt16()) | (Vector128.WidenLower(odd.AsUInt16()) << 16);
                    var last = Vector128.WidenUpper(a.AsUInt16()) | (Vector128.WidenUpper(odd.AsUInt16()) << 16);
                    first.AsInt16().StoreUnsafe(ref dst[row + 2 * x]);
                    last.AsInt16().StoreUnsafe(ref dst[row + 2 * x + 8]);
                    if (x == h - 8) break;
                }
                if (ext) dst[row + 2 * h] = even[h];
                if (l == h + 2) dst[row + 2 * h + 1] = (short)((even[h] + low[h + 1]) / 2);
            }
            low = low[l..];
            high = high[h..];
        }
    }

    private static void ProgressiveIdwtY(ReadOnlySpan<short> rows, Span<short> dst, int l, int h)
    {
        int width = l + h;
        var high = rows[(l * width)..];
        if (!Vector.IsHardwareAccelerated || width < Vector<short>.Count)
        {
            for (int x = 0; x < width; x++)
                LiftScalar(rows[x..], high[x..], dst[x..], l, h, width);
            return;
        }

        // Native vector width across adjacent columns (256 or 128 bits).
        bool ext = l != h;
        int last = width - Vector<short>.Count;
        for (int x = 0; ; x = Math.Min(x + Vector<short>.Count, last))
        {
            var hi = new Vector<short>(high[x..]);
            var even = Vector.SubtractSaturate(new Vector<short>(rows[x..]), hi);
            int d = x;
            for (int y = 1; y <= h; y++)
            {
                var nextHi = y < h ? new Vector<short>(high[(x + y * width)..])
                    : l == h + 2 ? Vector<short>.Zero : hi;
                var next = y == l ? even : Vector.SubtractSaturate(
                    new Vector<short>(rows[(x + y * width)..]), Half(hi, nextHi, ext, true));
                var odd = Vector.AddSaturate(Vector.AddSaturate(Half(even, next, ext, false), hi), hi);
                even.CopyTo(dst[d..]);
                odd.CopyTo(dst[(d + width)..]);
                d += 2 * width;
                even = next;
                hi = nextHi;
            }
            if (ext) even.CopyTo(dst[d..]);
            if (l == h + 2)
                Half(even, new Vector<short>(rows[(x + (l - 1) * width)..]), true, false).CopyTo(dst[(d + width)..]);
            if (x == last) break;
        }
    }

    private static void LiftScalar(ReadOnlySpan<short> low, ReadOnlySpan<short> high, Span<short> dst,
        int l, int h, int step)
    {
        int even = ClampI16(low[0] - high[0]);
        for (int i = 0; i < h; i++)
        {
            int hi = high[i * step];
            int sum = hi + (i + 1 < h ? high[(i + 1) * step] : l == h + 2 ? 0 : hi);
            int next = i + 1 == l ? even : ClampI16(low[(i + 1) * step] - (l == h ? (sum + 1) >> 1 : sum / 2));
            dst[2 * i * step] = (short)even;
            dst[(2 * i + 1) * step] = ClampI16(2 * hi + (l == h ? (even + next) >> 1 : (even + next) / 2));
            even = next;
        }
        if (l > h) dst[2 * h * step] = (short)even;
        if (l == h + 2) dst[(2 * h + 1) * step] = (short)((even + low[(l - 1) * step]) / 2);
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
                for (; i <= count - 16; i += 16)
                {
                    var y = Vector256.Load(py + i);
                    var cb = Vector256.Load(pcb + i);
                    var cr = Vector256.Load(pcr + i);
                    Pack(Vector256.WidenLower(y), Vector256.WidenLower(cb), Vector256.WidenLower(cr))
                        .AsByte().Store(dst + i * 4);
                    Pack(Vector256.WidenUpper(y), Vector256.WidenUpper(cb), Vector256.WidenUpper(cr))
                        .AsByte().Store(dst + i * 4 + 32);
                }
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
