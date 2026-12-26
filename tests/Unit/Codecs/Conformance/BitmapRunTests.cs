using HvRDP.Codecs;
using static HvRDP.Tests.CodecsConformance.GuardedFrame;
using static HvRDP.Tests.CodecsConformance.Samples;

namespace HvRDP.Tests.CodecsConformance;

[TestClass]
public sealed class BitmapRunTests
{
    private static bool Decode(byte[] src, int bpp, GuardedFrame f, bool flip = false,
        bool keep = false, uint[]? palette = null) =>
        new RleBitmapDecoder().TryDecompressToBgra32(src, f.Width, f.Height, bpp, f.Bytes,
            f.Stride, Left, Top, f.Right, f.Bottom, flip, keep, palette);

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
    public void MegaColorImageExactEnd(int width)
    {
        const int height = 5;
        foreach (int bpp in new[] { 8, 15, 16, 24 })
        {
            int size = (bpp + 7) / 8;
            byte[] input = Write(w =>
            {
                w.Write((byte)0xF4);
                w.Words(width * height);
                for (int y = 0; y < height; y++)
                    for (int x = 0; x < width; x++)
                        for (int c = 0; c < size; c++)
                            w.Write(Sample(x, y, c));
            });
            var f = new GuardedFrame(width, height);
            Assert.IsTrue(Decode(input, bpp, f, flip: true, keep: true));
            f.Paint((x, y) => Pixel(bpp, x, height - 1 - y), keepAlpha: true);
            f.Verify($"compressed {bpp} bpp");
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
    public void RawAlignedScanlinesIgnorePaddingAndSourceAlpha(int width)
    {
        const int h = 5;
        foreach (int bpp in new[] { 8, 15, 16, 24, 32 })
        {
            int size = (bpp + 7) / 8;
            int pitch = (width * size + 3) / 4 * 4;
            byte[] input = Enumerable.Repeat((byte)0xCE, h * pitch).ToArray();
            for (int y = 0; y < h; y++)
                for (int x = 0; x < width; x++)
                    for (int c = 0; c < size; c++)
                        input[y * pitch + x * size + c] = Sample(x, y, c);
            var f = new GuardedFrame(width, h, 0x5A);
            Assert.IsTrue(RleBitmapDecoder.TryConvertUncompressedToBgra32(input, width, h, bpp, f.Bytes,
                f.Stride, Left, Top, width, h, flipVertical: false));
            f.Paint((x, y) => Pixel(bpp, x, y));
            f.Verify($"raw {bpp} bpp, pitch={pitch}");
        }
    }

    private static uint Pixel(int bpp, int x, int y)
    {
        int lo = Sample(x, y, 0), hi = Sample(x, y, 1);
        if (bpp == 8) return Bgra(lo, lo, lo);
        if (bpp >= 24) return Bgra(lo, hi, Sample(x, y, 2));
        int packed = lo + 256 * hi;
        static int Expand5(int c) => (c % 32) * 8 + (c % 32) / 4;
        int green = packed / 32 % 64;
        return bpp == 16
            ? Bgra(Expand5(lo), green * 4 + green / 16, Expand5(packed / 2048))
            : Bgra(Expand5(lo), Expand5(green), Expand5(packed / 1024));
    }

    [TestMethod]
    [DataRow(8, false)]
    [DataRow(8, true)]
    [DataRow(15, false)]
    [DataRow(15, true)]
    [DataRow(16, false)]
    [DataRow(16, true)]
    [DataRow(24, false)]
    [DataRow(24, true)]
    public void ConsecutiveBackgroundRunsInsertXorAndResetAtFirstRow(int bpp, bool flip)
    {
        // First line splits at x=2, second at x=1. Row two starts with a copy,
        // row three starts with an inserted XOR because the reset occurs only once.
        var f = new GuardedFrame(5, 3);
        Assert.IsTrue(Decode([2, 3, 1, 4, 5], bpp, f, flip));
        int[] whiteMasks = [0b00100, 0b00110, 0b00111];
        f.Paint((x, y) => (whiteMasks[flip ? 2 - y : y] & (1 << x)) != 0 ? 0xFFFFFFFF : 0xFF000000);
        f.Verify();
    }

    [TestMethod]
    [DataRow(8)]
    [DataRow(15)]
    [DataRow(16)]
    [DataRow(24)]
    public void MegaBackgroundPropagatesNonuniformRowToLastUshortPixel(int bpp)
    {
        var f = new GuardedFrame(255, 257);
        // One white pixel, then 65,534 background pixels. Every later row repeats column zero.
        Assert.IsTrue(Decode([0xFD, 0xF0, 0xFE, 0xFF], bpp, f));
        f.Paint((x, _) => x == 0 ? 0xFFFFFFFF : 0xFF000000);
        f.Verify();
    }

    [TestMethod]
    [DataRow(8)]
    [DataRow(15)]
    [DataRow(16)]
    [DataRow(24)]
    public void MegaForegroundAlternatesThroughEntireUshortRun(int bpp)
    {
        var f = new GuardedFrame(255, 257);
        Assert.IsTrue(Decode([0xF1, 0xFF, 0xFF], bpp, f));
        f.Paint((_, y) => y % 2 == 0 ? 0xFFFFFFFF : 0xFF000000);
        f.Verify();
    }

    [TestMethod]
    [DataRow(8, 240)]
    [DataRow(15, 240)]
    [DataRow(16, 240)]
    [DataRow(24, 240)]
    [DataRow(8, 241)]
    [DataRow(15, 241)]
    [DataRow(16, 241)]
    [DataRow(24, 241)]
    public void MegaRunOnePastLastPixelRejectsBeforeConversion(int bpp, int opcode)
    {
        var f = new GuardedFrame(255, 257);
        Assert.IsFalse(Decode([0xFD, (byte)opcode, 0xFF, 0xFF], bpp, f));
        f.Verify();
    }

    [TestMethod]
    [DataRow(240)]
    [DataRow(241)]
    [DataRow(242)]
    [DataRow(243)]
    [DataRow(244)]
    [DataRow(246)]
    [DataRow(247)]
    [DataRow(248)]
    public void MegaNeedsBothLengthBytes(int opcode)
    {
        var f = new GuardedFrame(9, 2);
        Assert.IsFalse(Decode([(byte)opcode, 18], 24, f));
        f.Verify();
    }

    [TestMethod]
    [DataRow(0)]
    [DataRow(1)]
    [DataRow(2)]
    public void Compressed32BitUsesPlanarInsteadOfRle(int kind)
    {
        var f = new GuardedFrame(4, 2);
        byte[] run = kind switch
        {
            0 => [2, 2, 1, 3],
            1 => [0xF0, 8, 0],
            _ => [0xF1, 9, 0]
        };
        Assert.IsFalse(Decode(run, 32, f));
        f.Verify();
    }

    [TestMethod]
    public void PaletteLastEntryAndGrayscaleFallbackAreDistinct()
    {
        var f = new GuardedFrame(3, 2);
        Assert.IsTrue(Decode([0x83, 1, 2, 255, 3], 8, f, palette: [0, 0x80AABBCC]));
        f.Paint((x, _) => x switch { 0 => 0xFFAABBCC, 1 => 0xFF020202, _ => 0xFFFFFFFF });
        f.Verify();
    }
}
