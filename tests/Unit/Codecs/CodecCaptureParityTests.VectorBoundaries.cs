using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using HvRDP.Codecs;

namespace HvRDP.Tests;

public sealed partial class CodecCaptureParityTests
{
    [TestMethod]
    public void ClippedRowsMatchScalarColorsAndPreserveGuardBytes()
    {
        var random = new Random(1031);
        for (int width = 0; width <= 129; width++)
        {
            byte[] src = new byte[width * 4 + 3];
            byte[] dst = new byte[width * 4 + 13];
            random.NextBytes(src);
            random.NextBytes(dst);
            foreach (bool alpha in new[] { true, false })
            {
                for (int stride = 0; stride <= 4; stride++)
                {
                    if (stride is 1 or 2) continue;
                    byte[] expected = dst.ToArray();
                    int length = width * 4;
                    for (int i = 0; i < width; i++)
                    {
                        for (int channel = 0; channel < 3; channel++)
                            expected[5 + i * 4 + channel] = stride == 0 ? (byte)(channel + 1) : src[3 + i * stride + channel];
                        if (!alpha) expected[5 + i * 4 + 3] = 255;
                    }
                    var output = dst.AsSpan(5, length);
                    if (stride == 4) BgraRows.Copy(src.AsSpan(3), output, alpha);
                    else if (stride == 3) BgraRows.ExpandBgr24(src.AsSpan(3, width * 3), output, alpha);
                    else BgraRows.Fill(output, 0xAA030201, alpha);
                    CollectionAssert.AreEqual(expected, dst, $"Width {width}, alpha {alpha}, step {stride}");
                }
            }
        }
    }

    [TestMethod]
    public void FixedPointColorsAndSaturatedHistoryMatchScalarAcrossLaneBoundaries()
    {
        var random = new Random(9876);
        for (int width = 1; width <= 131; width++)
        {
            var y = new short[width];
            var cb = new short[width];
            var cr = new short[width];
            random.NextBytes(MemoryMarshal.AsBytes(y.AsSpan()));
            random.NextBytes(MemoryMarshal.AsBytes(cb.AsSpan()));
            random.NextBytes(MemoryMarshal.AsBytes(cr.AsSpan()));
            byte[] actual = new byte[width * 4 + 9];
            random.NextBytes(actual);
            var expected = actual.ToArray();
            var history = new short[width];
            static byte Clip(uint v) => (byte)Math.Clamp((int)v >> 21, 0, 255);
            for (int i = 0; i < width; i++)
            {
                uint l = (uint)(y[i] + 4096) << 16;
                uint u = (uint)cb[i], v = (uint)cr[i];
                expected[3 + i * 4] = Clip(l + u * 115992);
                expected[4 + i * 4] = Clip(l - u * 22527 - v * 46819);
                expected[5 + i * 4] = Clip(l + v * 91916);
                expected[6 + i * 4] = 255;
                history[i] = (short)Math.Clamp(y[i] + cb[i], short.MinValue, short.MaxValue);
            }
            RfxMathPrimitives.ConvertPixels(y, cb, cr, actual.AsSpan(3, width * 4));
            CollectionAssert.AreEqual(expected, actual);
            RfxMathPrimitives.AddInPlaceDual(y, cb);
            CollectionAssert.AreEqual(history, y);
            CollectionAssert.AreEqual(history, cb);
        }
    }

    [TestMethod]
    public void BitPlanesMatchIndividualReadsAtEveryBitOffsetAndRejectOverflow()
    {
        byte[] input = new byte[128];
        new Random(43).NextBytes(input);
        var signs = Vector64.Create((short)-1, 2, -3, 4);
        for (int bits = 1; bits <= 8; bits++)
        for (int offset = 0; offset < 32; offset++)
        {
            var scalar = new RfxBitStream(input);
            scalar.Shift((uint)offset);
            var vector = scalar;
            for (int block = 0; block < 40; block++)
            {
                short[] actual = [-7, 9, 211, -231];
                var expected = actual.ToArray();
                for (int i = 0; i < 4; i++)
                    expected[i] += (short)(Math.Sign(signs[i]) * scalar.ReadBitsInt16((uint)bits) * 64);
                Assert.IsTrue(ProgressiveDecoder.RefineFour(ref vector, actual, signs, bits, 6));
                CollectionAssert.AreEqual(expected, actual);
                Assert.AreEqual(scalar.Position, vector.Position);
                Assert.AreEqual(scalar.Accumulator, vector.Accumulator);
            }
        }
        var saturated = new RfxBitStream([0xFF]);
        Assert.IsFalse(ProgressiveDecoder.RefineFour(ref saturated, [0, short.MaxValue, 0, 0], signs, 1, 0));
    }

    [TestMethod]
    public void ProgressiveFirstAndUpgradeClipOddRowsWithArbitraryAlpha()
    {
        var packets = BuildDeterministicProgressiveExtrapolatedUpgradePackets(out var first, out var upgrade);
        foreach (int width in new[] { 1, 3, 4, 7, 8, 9, 15, 16, 17, 31, 32, 33, 63, 64 })
        {
            int stride = width * 4 + 12;
            byte[] pixels = new byte[63 * stride];
            new Random(width).NextBytes(pixels);
            byte[] expected = pixels.ToArray();
            var decoder = new ProgressiveDecoder();
            uint frame = 0;
            foreach (var (packet, reference) in new[] { (packets.FirstPkt, first), (packets.UpgradePkt, upgrade) })
            {
                for (int y = 0; y < 63; y++)
                    for (int x = 0; x < width; x++)
                        reference.AsSpan(y * 256 + x * 4, 3).CopyTo(expected.AsSpan(y * stride + x * 4));
                Assert.IsTrue(decoder.TryDecompress(0, ++frame, packet, pixels, stride, true, width, 63, 0, 0, new Region16()));
                CollectionAssert.AreEqual(expected, pixels);
            }
        }
    }

    [TestMethod]
    public void ClearCodecThreeLayersClipWithoutChangingAlphaOrPadding()
    {
        byte[] packet = BuildDeterministicClearCodec3LayerPacket(out byte[] reference);
        for (int width = 1; width <= 16; width++)
        {
            int stride = width * 4 + 8;
            var pixels = new byte[15 * stride];
            new Random(width).NextBytes(pixels);
            var expected = pixels.ToArray();
            for (int y = 0; y < 15; y++)
                for (int x = 0; x < width; x++)
                    reference.AsSpan(y * 64 + x * 4, 3).CopyTo(expected.AsSpan(y * stride + x * 4));
            Assert.IsTrue(new ClearCodecDecoder().TryDecompress(packet, 16, 16, pixels, stride, true, 0, 0, width, 15));
            CollectionAssert.AreEqual(expected, pixels);
        }
    }
}
