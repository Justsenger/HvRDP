using System.Runtime.Intrinsics;
using System.Runtime.InteropServices;

namespace HvRDP.Codecs;

internal sealed partial class ProgressiveDecoder
{
    private bool DecompressTileFirst(ReadOnlySpan<byte> fullStream, ProgressiveTile tile, Scratch scratch)
    {
        tile.Pass = 1;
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

        if (!DecodeFirstComponent(fullStream.Slice(tile.YOff, tile.YLen), in shiftY, scratch.Y, tile.CurrentY, tile.SignY, tile.Base?.CurrentY, scratch.Temp, extrapolate) ||
            !DecodeFirstComponent(fullStream.Slice(tile.CbOff, tile.CbLen), in shiftCb, scratch.Cb, tile.CurrentCb, tile.SignCb, tile.Base?.CurrentCb, scratch.Temp, extrapolate) ||
            !DecodeFirstComponent(fullStream.Slice(tile.CrOff, tile.CrLen), in shiftCr, scratch.Cr, tile.CurrentCr, tile.SignCr, tile.Base?.CurrentCr, scratch.Temp, extrapolate))
        {
            return false;
        }

        RfxMathPrimitives.YCbCrToBgra64x64(scratch.Y, scratch.Cb, scratch.Cr, tile.Bgra);
        return true;
    }

    private static bool DecodeFirstComponent(
        ReadOnlySpan<byte> data,
        in ComponentQuant shift,
        Span<short> buffer,
        Span<short> current,
        Span<short> sign,
        ReadOnlySpan<short> previous,
        Span<short> temp,
        bool extrapolate)
    {
        if (!RlgrDecoder.TryDecode(RlgrMode.Rlgr1, data, buffer))
            return false;

        if (!extrapolate)
        {
            RfxMathPrimitives.ExpandBand(buffer, sign, current, previous, 0, 1024, shift.HL1);
            RfxMathPrimitives.ExpandBand(buffer, sign, current, previous, 1024, 1024, shift.LH1);
            RfxMathPrimitives.ExpandBand(buffer, sign, current, previous, 2048, 1024, shift.HH1);
            RfxMathPrimitives.ExpandBand(buffer, sign, current, previous, 3072, 256, shift.HL2);
            RfxMathPrimitives.ExpandBand(buffer, sign, current, previous, 3328, 256, shift.LH2);
            RfxMathPrimitives.ExpandBand(buffer, sign, current, previous, 3584, 256, shift.HH2);
            RfxMathPrimitives.ExpandBand(buffer, sign, current, previous, 3840, 64, shift.HL3);
            RfxMathPrimitives.ExpandBand(buffer, sign, current, previous, 3904, 64, shift.LH3);
            RfxMathPrimitives.ExpandBand(buffer, sign, current, previous, 3968, 64, shift.HH3);
            RfxMathPrimitives.ExpandBand(buffer, sign, current, previous, 4032, 64, shift.LL3, ll: true);
        }
        else
        {
            RfxMathPrimitives.ExpandBand(buffer, sign, current, previous, 0, 1023, shift.HL1);
            RfxMathPrimitives.ExpandBand(buffer, sign, current, previous, 1023, 1023, shift.LH1);
            RfxMathPrimitives.ExpandBand(buffer, sign, current, previous, 2046, 961, shift.HH1);
            RfxMathPrimitives.ExpandBand(buffer, sign, current, previous, 3007, 272, shift.HL2);
            RfxMathPrimitives.ExpandBand(buffer, sign, current, previous, 3279, 272, shift.LH2);
            RfxMathPrimitives.ExpandBand(buffer, sign, current, previous, 3551, 256, shift.HH2);
            RfxMathPrimitives.ExpandBand(buffer, sign, current, previous, 3807, 72, shift.HL3);
            RfxMathPrimitives.ExpandBand(buffer, sign, current, previous, 3879, 72, shift.LH3);
            RfxMathPrimitives.ExpandBand(buffer, sign, current, previous, 3951, 64, shift.HH3);
            RfxMathPrimitives.ExpandBand(buffer, sign, current, previous, 4015, 81, shift.LL3, ll: true);
        }

        ApplyDwt2D(buffer, temp, extrapolate);
        return true;
    }

    private bool DecompressTileUpgrade(ReadOnlySpan<byte> fullStream, ProgressiveTile tile, Scratch scratch)
    {
        tile.Pass++;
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
                scratch.Y,
                tile.CurrentY,
                tile.SignY,
                fullStream.Slice(tile.YSrlOff, tile.YSrlLen),
                fullStream.Slice(tile.YRawOff, tile.YRawLen),
                scratch.Temp,
                extrapolate) ||
            !UpgradeComponent(
                in shiftCb,
                in cbNumBits,
                scratch.Cb,
                tile.CurrentCb,
                tile.SignCb,
                fullStream.Slice(tile.CbSrlOff, tile.CbSrlLen),
                fullStream.Slice(tile.CbRawOff, tile.CbRawLen),
                scratch.Temp,
                extrapolate) ||
            !UpgradeComponent(
                in shiftCr,
                in crNumBits,
                scratch.Cr,
                tile.CurrentCr,
                tile.SignCr,
                fullStream.Slice(tile.CrSrlOff, tile.CrSrlLen),
                fullStream.Slice(tile.CrRawOff, tile.CrRawLen),
                scratch.Temp,
                extrapolate))
        {
            return false;
        }

        RfxMathPrimitives.YCbCrToBgra64x64(scratch.Y, scratch.Cb, scratch.Cr, tile.Bgra);
        return true;
    }

    private static bool UpgradeComponent(
        in ComponentQuant shift,
        in ComponentQuant numBits,
        Span<short> buffer,
        Span<short> current,
        Span<short> sign,
        ReadOnlySpan<byte> srlData,
        ReadOnlySpan<byte> rawData,
        Span<short> temp,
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
        // because Progressive encoders only emit TILE_UPGRADE on extrapolated progressive streams;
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

        current.CopyTo(buffer);
        ApplyDwt2D(buffer, temp, extrapolate);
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

        int scale = 1 << shift;
        for (int i = 0; i < current.Length; i++)
        {
            if (Vector256.IsHardwareAccelerated && state.NonLL && state.Nz >= 16 && i <= current.Length - 16 &&
                Vector256.LoadUnsafe(ref sign[i]) == Vector256<short>.Zero)
            {
                state.Nz -= 16;
                i += 15;
                continue;
            }
            if (Vector128.IsHardwareAccelerated && i <= current.Length - 4 && numBits <= 8)
            {
                var signs = state.NonLL ? Vector64.LoadUnsafe(ref sign[i]) : Vector64.Create((short)1);
                if (!Vector64.EqualsAny(signs, Vector64<short>.Zero))
                {
                    if (state.Raw.RemainingBits < (uint)(numBits * 4) ||
                        !RefineFour(ref state.Raw, current[i..], signs, numBits, shift)) return false;
                    i += 3;
                    continue;
                }
                if (state.Nz >= 4 && signs == Vector64<short>.Zero)
                {
                    state.Nz -= 4;
                    i += 3;
                    continue;
                }
            }
            int input;
            if (!state.NonLL || sign[i] > 0)
            {
                if (state.Raw.RemainingBits < numBits) return false;
                input = state.Raw.ReadBitsInt16(numBits);
            }
            else if (sign[i] < 0)
            {
                if (state.Raw.RemainingBits < numBits) return false;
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

    // Four nonzero coefficients consume contiguous RAW bits. Mixed runs keep the serial SRL state.
    internal static bool RefineFour(ref RfxBitStream raw, scoped Span<short> values, Vector64<short> signs, int bits, int shift)
    {
        uint word = raw.Accumulator;
        var fields = System.Runtime.Intrinsics.X86.Avx2.IsSupported
            ? System.Runtime.Intrinsics.X86.Avx2.ShiftLeftLogicalVariable(Vector128.Create(word),
                Vector128.Create(0u, (uint)bits, (uint)(2 * bits), (uint)(3 * bits)))
            : Vector128.Create(word, word << bits, word << (2 * bits), word << (3 * bits));
        var magnitude = (fields >>> (32 - bits)).AsInt32();
        var negative = Vector128.WidenLower(signs.ToVector128Unsafe()) >> 31;
        var signed = (magnitude ^ negative) - negative;
        var previous = Vector128.WidenLower(Vector64.Create((ReadOnlySpan<short>)values[..4]).ToVector128Unsafe());
        var sum = previous + (signed << shift);
        if (Vector128.GreaterThanAny(sum, Vector128.Create((int)short.MaxValue)) ||
            Vector128.LessThanAny(sum, Vector128.Create((int)short.MinValue))) return false;
        Vector128.Narrow(sum, sum).GetLower().CopyTo(values);
        if (bits == 8) raw.Shift32();
        else raw.Shift((uint)(bits * 4));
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

    private static void ApplyDwt2D(Span<short> buffer, Span<short> temp, bool extrapolate)
    {
        if (!extrapolate)
            RfxMathPrimitives.Dwt2DDecodeStandard(buffer, temp);
        else
            RfxMathPrimitives.Dwt2DDecodeExtrapolated(buffer, temp);
    }

    private bool UpdateTiles(
        ProgressiveSurfaceContext surface,
        int dstLength, int dstStride, int destX, int destY, List<Blit> draws)
    {
        var clippingRects = _clip;
        _unions.Clear();
        for (int i = 0; i < _regionRects.Count; i++)
        {
            var (rx, ry, rw, rh) = _regionRects[i];
            long cx = (long)destX + rx;
            long cy = (long)destY + ry;
            long cr = Math.Min(cx + rw, surface.Width);
            long cb = Math.Min(cy + rh, surface.Height);

            if (cr > cx && cb > cy)
                _unions.Add(new HvRdpRect((int)cx, (int)cy, (int)cr, (int)cb));
        }

        clippingRects.SetUnion(CollectionsMarshal.AsSpan(_unions));
        var updateRegion = _update;
        updateRegion.Clear();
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
}
