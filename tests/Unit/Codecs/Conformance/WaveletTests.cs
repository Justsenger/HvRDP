using System.Runtime.Intrinsics;
using HvRDP.Codecs;

namespace HvRDP.Tests.CodecsConformance;

[TestClass]
public sealed class WaveletTests
{
    [TestMethod]
    public void PrefetchedWordsMatchBitwiseWindowAcrossAllTails()
    {
        var random = new Random(758);
        for (int size = 0; size < 96; size++)
        {
            byte[] input = new byte[size];
            random.NextBytes(input);
            var r = new RfxBitStream(input);
            for (int pos = 0; pos < size * 8 + 100;)
            {
                uint expected = 0;
                for (int b = pos; b < pos + 32; b++)
                    expected = (expected << 1) | (b >= size * 8 ? 0u : (uint)(input[b / 8] >> (7 - b % 8) & 1));
                Assert.AreEqual(expected, r.Accumulator);
                Assert.AreEqual((uint)pos, r.Position);
                Assert.AreEqual((uint)size * 8, r.Length);
                Assert.AreEqual((uint)Math.Max(0, size * 8 - pos), r.RemainingBits);
                r.Shift(32);
                r.Shift(0);
                int n = random.Next(1, 34);
                if (n > 31) { r.Shift32(); pos += 32; }
                else
                {
                    Assert.AreEqual((short)(expected >> (32 - n)), r.ReadBitsInt16((uint)n));
                    pos += n;
                }
            }
        }
    }

    [TestMethod]
    public void FusedBandsRetainRawSignsBeforeDifferencingAndSaturateAfterWrappingShift()
    {
        var random = new Random(802);
        foreach (int size in new[] { 1, 15, 16, 17, 64, 81, 1023, 1024 })
        foreach (bool ll in new[] { false, true })
        foreach (bool delta in new[] { false, true })
        for (int shift = 0; shift < 16; shift++)
        {
            short[] input = new short[size + 2], history = new short[input.Length];
            random.NextBytes(System.Runtime.InteropServices.MemoryMarshal.AsBytes(input.AsSpan()));
            random.NextBytes(System.Runtime.InteropServices.MemoryMarshal.AsBytes(history.AsSpan()));
            var work = input.ToArray();
            var signs = new short[input.Length];
            var current = new short[input.Length];
            RfxMathPrimitives.ExpandBand(work, signs, current, delta ? history : [], 1, size, shift, ll);
            short sum = 0;
            for (int i = 1; i <= size; i++)
            {
                sum = (short)(input[i] + (ll ? sum : 0));
                int combined = (short)(sum << shift) + (delta ? history[i] : 0);
                short value = (short)Math.Clamp(combined, short.MinValue, short.MaxValue);
                Assert.AreEqual(input[i], signs[i]);
                Assert.AreEqual(value, current[i]);
                Assert.AreEqual(value, work[i]);
            }
            Assert.AreEqual(input[0], work[0]);
            Assert.AreEqual(input[^1], work[^1]);
        }
    }

    [TestMethod]
    [DataRow(1, 0b10000_110, 1, 1)]
    [DataRow(1, 0b10100_110, -1, 1)]
    [DataRow(3, 0b10000_101, 1, -1)]
    [DataRow(3, 0b10100_101, -1, -1)]
    public void LastSymbolConsumesEighthBit(int mode, int octet, int first, int second)
    {
        // Five bits for the first coefficient. The final three encode GR(2)
        // in mode 1, or GR(1) and the split bit in mode 3.
        short[] expected = mode == 1 ? [(short)first, (short)second] : [(short)first, (short)second, 0];
        short[] dst = Enumerable.Repeat((short)777, expected.Length + 2).ToArray();
        Assert.IsTrue(RlgrDecoder.TryDecode((RlgrMode)mode, [(byte)octet], dst.AsSpan(1, expected.Length)));
        short[] guarded = [777, .. expected, 777];
        CollectionAssert.AreEqual(guarded, dst);
    }

    [TestMethod]
    [DataRow(1)]
    [DataRow(3)]
    public void AllZeroTailHasNoStartedNonzeroSymbol(int mode)
    {
        short[] output = Enumerable.Repeat((short)777, 4096).ToArray();
        Assert.IsTrue(RlgrDecoder.TryDecode((RlgrMode)mode, [0], output));
        Assert.IsFalse(output.AsSpan().ContainsAnyExcept((short)0));
    }

    [TestMethod]
    [DataRow(1, 0b100100_10)]
    [DataRow(3, 0b100100_01)]
    public void IncompleteNonzeroSymbolIsNotAnImplicitZeroRun(int mode, int prefix)
    {
        // Six bits give +3. Bit nine is the GR remainder (mode 1) or the pair split (mode 3).
        // The destination ends with that symbol, so bits 10..16 of the control are padding.
        short[] expected = mode == 1 ? [3, -2] : [3, -1, 0];
        short[] output = new short[expected.Length];
        Assert.IsTrue(RlgrDecoder.TryDecode((RlgrMode)mode, [(byte)prefix, 0x80], output));
        CollectionAssert.AreEqual(expected, output);
        Array.Fill(output, (short)777);
        bool complete = RlgrDecoder.TryDecode((RlgrMode)mode, [(byte)prefix], output);
        Assert.IsFalse(complete, $"Missing bit 9, decoder reported success with [{string.Join(", ", output)}]");
    }

    [TestMethod]
    [DataRow(1, 28)]
    [DataRow(2, 24)]
    [DataRow(3, 20)]
    [DataRow(4, 16)]
    [DataRow(5, 12)]
    [DataRow(6, 8)]
    [DataRow(7, 4)]
    [DataRow(8, 0)]
    public void FourSignedFieldsEndExactlyOnWordBoundary(int bits, int offset)
    {
        byte[] input = [0xA6, 0x39, 0xC7, 0xD5, 0x91, 0x27, 0x6B, 0xF8];
        var stream = new RfxBitStream(input);
        stream.Shift((uint)offset);
        var signs = Vector64.Create((short)1, -2, -1, 7);
        short[] values = [300, -200, 100, -50];
        short[] expected = (short[])values.Clone();
        for (int i = 0; i < 4; i++)
        {
            int magnitude = 0;
            for (int j = 0; j < bits; j++)
            {
                int bit = offset + i * bits + j;
                magnitude = 2 * magnitude + ((input[bit / 8] >> (7 - bit % 8)) & 1);
            }
            expected[i] += (short)(Math.Sign(signs[i]) * magnitude * 32);
        }
        Assert.IsTrue(ProgressiveDecoder.RefineFour(ref stream, values, signs, bits, 5));
        CollectionAssert.AreEqual(expected, values);
        Assert.AreEqual(32u, stream.Position);
        Assert.AreEqual(0x91276BF8u, stream.Accumulator);
    }

    [TestMethod]
    [DataRow(false, 0)]
    [DataRow(true, 0)]
    [DataRow(false, 1)]
    [DataRow(true, 1)]
    [DataRow(false, 2)]
    [DataRow(true, 2)]
    [DataRow(false, 3)]
    [DataRow(true, 3)]
    [DataRow(false, 4)]
    [DataRow(true, 4)]
    public void ThreeLevelInverseClampsAtEachLiftingStep(bool extrapolate, int pattern)
    {
        short[] storage = new short[4098], temp = new short[4098];
        storage[0] = temp[0] = 0x5AA5;
        storage[^1] = temp[^1] = -12345;
        var block = storage.AsSpan(1, 4096);
        int ll = extrapolate ? 4015 : 4032;
        for (int i = 0; i < block.Length; i++)
            block[i] = pattern switch
            {
                0 => short.MinValue,
                1 => short.MaxValue,
                2 => (i + i / 31) % 2 == 0 ? short.MinValue : short.MaxValue,
                3 => i < ll ? short.MinValue : short.MaxValue,
                _ => i % 13 == 0 ? short.MaxValue : (short)(i % 97 - 48)
            };

        short[] expected = Inverse(block.ToArray(), extrapolate);
        if (extrapolate) RfxMathPrimitives.Dwt2DDecodeExtrapolated(block, temp.AsSpan(1, 4096));
        else RfxMathPrimitives.Dwt2DDecodeStandard(block, temp.AsSpan(1, 4096));
        CollectionAssert.AreEqual(expected, block.ToArray());
        foreach (var buffer in new[] { storage, temp })
        {
            Assert.AreEqual((short)0x5AA5, buffer[0]);
            Assert.AreEqual((short)-12345, buffer[^1]);
        }
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void RandomSignedCoefficientsMatchScalarIncludingOddNegativeSums(bool extrapolate)
    {
        var random = new Random(0x5A37);
        var temp = new short[4096];
        var block = new short[4096];
        for (int trial = 0; trial < 24; trial++)
        {
            int limit = trial % 2 == 0 ? 32768 : 32;
            for (int i = 0; i < block.Length; i++)
                block[i] = (short)random.Next(-limit, limit);
            short[] expected = Inverse(block, extrapolate);
            if (extrapolate) RfxMathPrimitives.Dwt2DDecodeExtrapolated(block, temp);
            else RfxMathPrimitives.Dwt2DDecodeStandard(block, temp);
            CollectionAssert.AreEqual(expected, block, $"trial={trial}");
        }
    }

    // Scalar reference. Materialize the low and high matrices, then apply the same
    // one-dimensional transform to rows and columns, independent of the in-place layout.
    internal static short[] Inverse(short[] coefficients, bool extrapolate)
    {
        int n = extrapolate ? 9 : 8;
        short[] low = coefficients[^(n * n)..];
        foreach (int size in extrapolate ? new[] { 17, 33, 64 } : new[] { 16, 32, 64 })
        {
            int h = size - n;
            int start = coefficients.Length - size * size;
            int area = h * n;
            var rows = new short[size][];
            for (int y = 0; y < n; y++)
                rows[y] = Lift(low.AsSpan(y * n, n), coefficients.AsSpan(start + y * h, h), extrapolate);
            for (int y = 0; y < h; y++)
                rows[n + y] = Lift(coefficients.AsSpan(start + area + y * n, n),
                    coefficients.AsSpan(start + 2 * area + y * h, h), extrapolate);

            low = new short[size * size];
            for (int x = 0; x < size; x++)
            {
                short[] column = rows.Select(row => row[x]).ToArray();
                short[] pixels = Lift(column.AsSpan(0, n), column.AsSpan(n), extrapolate);
                for (int y = 0; y < size; y++) low[y * size + x] = pixels[y];
            }
            n = size;
        }
        return low;
    }

    private static short[] Lift(ReadOnlySpan<short> low, ReadOnlySpan<short> high, bool extrapolate)
    {
        static short Clip(int value) => (short)Math.Clamp(value, short.MinValue, short.MaxValue);
        int count = low.Length + high.Length;
        short[] result = new short[count];
        for (int i = 0; 2 * i < count; i++)
        {
            int a = high[Math.Max(i - 1, 0)];
            int b = i < high.Length ? high[i] : count % 2 == 1 ? a : 0;
            int update = extrapolate ? (a + b) / 2 : (a + b + 1) >> 1;
            result[2 * i] = Clip(low[i] - update);
        }
        for (int i = 0; 2 * i + 1 < count; i++)
        {
            int a = result[2 * i];
            int b = 2 * i + 2 < count ? result[2 * i + 2] : extrapolate ? low[^1] : a;
            int predict = extrapolate ? (a + b) / 2 : (a + b) >> 1;
            result[2 * i + 1] = Clip(predict + (i < high.Length ? 2 * high[i] : 0));
        }
        return result;
    }
}
