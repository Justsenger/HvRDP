using System.Runtime.Intrinsics;
using HvRDP.Codecs;
using static HvRDP.Tests.CodecsConformance.Samples;

namespace HvRDP.Tests.CodecsConformance;

[TestClass]
public sealed class VectorTailTests
{
    [TestMethod]
    [DataRow(1)]
    [DataRow(2)]
    [DataRow(3)]
    [DataRow(4)]
    [DataRow(7)]
    [DataRow(8)]
    [DataRow(9)]
    [DataRow(15)]
    [DataRow(16)]
    [DataRow(17)]
    [DataRow(31)]
    [DataRow(32)]
    [DataRow(33)]
    [DataRow(63)]
    [DataRow(64)]
    [DataRow(65)]
    [DataRow(127)]
    [DataRow(128)]
    [DataRow(255)]
    public void CopyBgraIgnoresInputAlpha(int width) => CheckRows(width, 4);

    [TestMethod]
    [DataRow(1)]
    [DataRow(2)]
    [DataRow(3)]
    [DataRow(4)]
    [DataRow(7)]
    [DataRow(8)]
    [DataRow(9)]
    [DataRow(15)]
    [DataRow(16)]
    [DataRow(17)]
    [DataRow(31)]
    [DataRow(32)]
    [DataRow(33)]
    [DataRow(63)]
    [DataRow(64)]
    [DataRow(65)]
    [DataRow(127)]
    [DataRow(128)]
    [DataRow(255)]
    public void ExpandBgrUsesOnlyCompleteTriples(int width) => CheckRows(width, 3);

    [TestMethod]
    [DataRow(1)]
    [DataRow(2)]
    [DataRow(3)]
    [DataRow(4)]
    [DataRow(7)]
    [DataRow(8)]
    [DataRow(9)]
    [DataRow(15)]
    [DataRow(16)]
    [DataRow(17)]
    [DataRow(31)]
    [DataRow(32)]
    [DataRow(33)]
    [DataRow(63)]
    [DataRow(64)]
    [DataRow(65)]
    [DataRow(127)]
    [DataRow(128)]
    [DataRow(255)]
    public void FillDoesNotMixAlphaBetweenLanes(int width) => CheckRows(width, 0);

    private static void CheckRows(int width, int step)
    {
        foreach (bool keep in new[] { false, true })
        {
            var f = new GuardedFrame(width, 5, keep ? (byte)0x5A : (byte)0xA5);
            for (int y = 0; y < f.Height; y++)
            {
                byte[] source = new byte[3 + step * width];
                var row = source.AsSpan(3);
                for (int i = 0; i < row.Length; i++)
                    row[i] = Sample(i / step, y, i % step);

                if (step == 4) BgraRows.Copy(row, f.Row(y), keep);
                else if (step == 3) BgraRows.ExpandBgr24(row, f.Row(y), keep);
                else BgraRows.Fill(f.Row(y), Bgra(Sample(0, y, 0), Sample(0, y, 1), Sample(0, y, 2), 7), keep);
            }
            f.Paint((x, y) =>
            {
                int i = step == 0 ? 0 : x;
                return Bgra(Sample(i, y, 0), Sample(i, y, 1), Sample(i, y, 2));
            }, keep);
            f.Verify($"keepAlpha={keep}");
        }
    }

    [TestMethod]
    [DataRow(3, 3, 4)]
    [DataRow(3, 47, 16)]
    [DataRow(4, 31, 8)]
    [DataRow(4, 131, 33)]
    public void IncompleteSourceRejectsBeforeCopy(int step, int bytes, int pixels)
    {
        var f = new GuardedFrame(pixels, 1);
        Assert.ThrowsExactly<ArgumentException>(() =>
        {
            if (step == 3) BgraRows.ExpandBgr24(new byte[bytes], f.Row(0), false);
            else BgraRows.Copy(new byte[bytes], f.Row(0), true);
        });
        f.Verify();
    }

    [TestMethod]
    [DataRow(1)]
    [DataRow(2)]
    [DataRow(3)]
    [DataRow(4)]
    [DataRow(7)]
    [DataRow(8)]
    [DataRow(9)]
    [DataRow(15)]
    [DataRow(16)]
    [DataRow(17)]
    [DataRow(31)]
    [DataRow(32)]
    [DataRow(33)]
    [DataRow(63)]
    [DataRow(64)]
    [DataRow(65)]
    [DataRow(127)]
    [DataRow(128)]
    [DataRow(255)]
    public void RfxColorFixedPointMatchesScalar(int width)
    {
        short[] edges = [short.MinValue, short.MaxValue, -4097, -4096, -1, 0, 1, 31, 32, 4064, 4096];
        var f = new GuardedFrame(width, edges.Length + 2);
        for (int row = 0; row < f.Height; row++)
        {
            short[] y = new short[width], cb = new short[width], cr = new short[width];
            for (int i = 0; i < width; i++)
            {
                if (row < 2) y[i] = cb[i] = cr[i] = (short)(row * 255);
                else
                {
                    y[i] = edges[(row + i) % edges.Length];
                    cb[i] = edges[(row + 3 * i + 2) % edges.Length];
                    cr[i] = edges[(row + 7 * i + 6) % edges.Length];
                }
                // Model the signed 32-bit fixed-point register after each complete dot product.
                long luma = (y[i] + 4096L) * 65536;
                static int Channel(long value) => unchecked((int)value) >> 21;
                f.Set(i, row, Bgra(Channel(luma + 115992L * cb[i]),
                    Channel(luma - 22527L * cb[i] - 46819L * cr[i]), Channel(luma + 91916L * cr[i])));
            }
            RfxMathPrimitives.ConvertPixels(y, cb, cr, f.Row(row));
        }
        f.Verify();
    }

    [TestMethod]
    [DataRow(1)]
    [DataRow(2)]
    [DataRow(3)]
    [DataRow(4)]
    [DataRow(7)]
    [DataRow(8)]
    [DataRow(9)]
    [DataRow(15)]
    [DataRow(16)]
    [DataRow(17)]
    [DataRow(31)]
    [DataRow(32)]
    [DataRow(33)]
    [DataRow(63)]
    [DataRow(64)]
    [DataRow(65)]
    [DataRow(127)]
    [DataRow(128)]
    [DataRow(255)]
    public void ShiftEachSignedCoefficientIncludingTail(int width)
    {
        short[] values = [short.MinValue, -2049, -1, 0, 1, 255, 2048, short.MaxValue];
        foreach (int shift in new[] { 0, 1, 5, 14, 15, 16 })
        {
            short[] data = [123, .. Enumerable.Range(0, width).Select(i => values[(i + shift) % values.Length]), -321];
            short[] expected = (short[])data.Clone();
            for (int i = 1; i <= width; i++)
                expected[i] = unchecked((short)(data[i] * (1 << shift)));
            RfxMathPrimitives.LeftShiftInPlace(data.AsSpan(1, width), shift);
            CollectionAssert.AreEqual(expected, data, $"shift={shift}");
        }
    }

    [TestMethod]
    [DataRow(1)]
    [DataRow(2)]
    [DataRow(3)]
    [DataRow(4)]
    [DataRow(7)]
    [DataRow(8)]
    [DataRow(9)]
    [DataRow(15)]
    [DataRow(16)]
    [DataRow(17)]
    [DataRow(31)]
    [DataRow(32)]
    [DataRow(33)]
    [DataRow(63)]
    [DataRow(64)]
    [DataRow(65)]
    [DataRow(127)]
    [DataRow(128)]
    [DataRow(255)]
    public void DualSaturatingAddUpdatesBlockAndHistory(int width) => CheckAddition(width, dual: true);

    [TestMethod]
    [DataRow(1)]
    [DataRow(2)]
    [DataRow(3)]
    [DataRow(4)]
    [DataRow(7)]
    [DataRow(8)]
    [DataRow(9)]
    [DataRow(15)]
    [DataRow(16)]
    [DataRow(17)]
    [DataRow(31)]
    [DataRow(32)]
    [DataRow(33)]
    [DataRow(63)]
    [DataRow(64)]
    [DataRow(65)]
    [DataRow(127)]
    [DataRow(128)]
    [DataRow(255)]
    public void AddInPlaceUpdatesBlockAndHistory(int width) => CheckAddition(width, dual: false);

    private static void CheckAddition(int width, bool dual)
    {
        short[] delta = [32766, -32767, -11, 5, 0, 255, -32766, 17];
        short[] prior = [2, -2, 12, -7, 9, 255, -2, 32750];
        short[] block = [123, .. Enumerable.Range(0, width).Select(i => delta[i % 8]), -321];
        short[] history = [123, .. Enumerable.Range(0, width).Select(i => prior[i % 8]), -321];
        short[] expected = (short[])block.Clone();
        for (int i = 1; i <= width; i++)
            expected[i] = (short)Math.Clamp(block[i] + history[i], short.MinValue, short.MaxValue);

        if (dual) RfxMathPrimitives.AddInPlaceDual(block.AsSpan(1, width), history.AsSpan(1, width));
        else RfxMathPrimitives.AddInPlace(block.AsSpan(1, width), history.AsSpan(1, width));

        Assert.AreEqual((expected[0], expected[^1]), (block[0], block[^1]));
        Assert.AreEqual((expected[0], expected[^1]), (history[0], history[^1]));
        for (int i = 1; i <= width; i++)
        {
            if (expected[i] != block[i] || expected[i] != history[i])
                Assert.Fail($"width={width}, index={i - 1}, expected both {expected[i]}, block={block[i]}, history={history[i]}, " +
                    $"Vector128={Vector128.IsHardwareAccelerated}, Vector256={Vector256.IsHardwareAccelerated}");
        }
    }
}
