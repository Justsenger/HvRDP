using HvRDP.Codecs;
using static HvRDP.Tests.CodecsConformance.GuardedFrame;
using static HvRDP.Tests.CodecsConformance.Samples;

namespace HvRDP.Tests.CodecsConformance;

[TestClass]
public sealed class ClearLayerTests
{
    private static byte[] Packet(int sequence, byte[]? residual = null, byte[]? bands = null,
        byte[]? sub = null, int glyph = -1, bool reset = false) => Write(w =>
    {
        w.Write((byte)((glyph >= 0 ? 1 : 0) | (reset ? 4 : 0)));
        w.Write(checked((byte)sequence));
        if (glyph >= 0) w.Words(glyph);
        w.Write(residual?.Length ?? 0);
        w.Write(bands?.Length ?? 0);
        w.Write(sub?.Length ?? 0);
        w.Write(residual ?? []);
        w.Write(bands ?? []);
        w.Write(sub ?? []);
    });

    private static byte[] Glyph(int seq, int index) => [(byte)3, (byte)seq, (byte)index, (byte)(index >> 8)];

    private static byte[] Sub(int kind, int x, int y, int width, int height, byte[] data) =>
        Write(w =>
        {
            w.Words(x, y, width, height);
            w.Write(data.Length);
            w.Write((byte)kind);
            w.Write(data);
        });

    private static byte[] Band(int x, int count, int height, byte[] columns) => Write(w =>
    {
        w.Words(x, x + count - 1, 0, height - 1);
        w.Write(new byte[] { 10, 20, 30 });
        w.Write(columns);
    });

    private static bool Decode(ClearCodecDecoder d, byte[] input, GuardedFrame f,
        bool keep = false, int? width = null, int? height = null) =>
        d.TryDecompress(input, width ?? f.Width, height ?? f.Height,
            f.Bytes, f.Stride, keep, Left, Top, f.Right, f.Bottom);

    [TestMethod]
    public void ReplacingGlyphReusesStorageAndBadResidualLeavesPixelsIntact()
    {
        var decoder = new ClearCodecDecoder();
        var pixels = new byte[32 * 4];
        bool Run(byte[] packet, int width) =>
            decoder.TryDecompress(packet, width, 1, pixels, width * 4, false, 0, 0, width, 1);
        Assert.IsTrue(Run(Packet(0, [11, 22, 33, 32], glyph: 1), 32));
        byte[] replacement = Packet(1, [3, 4, 5, 16], glyph: 1);
        long before = GC.GetAllocatedBytesForCurrentThread();
        bool ok = Run(replacement, 16);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.IsTrue(ok);
        Assert.AreEqual(0L, allocated);
        Array.Clear(pixels);
        Assert.IsTrue(Run(Glyph(2, 1), 16));
        for (int i = 0; i < 16; i++)
            Assert.IsTrue(pixels.AsSpan(i * 4, 4).SequenceEqual(new byte[] { 3, 4, 5, 255 }));
        byte[] expected = pixels.ToArray();
        Assert.IsFalse(Run(Packet(3, [7, 6, 5, 8, 1, 2, 3, 255, 0]), 16));
        CollectionAssert.AreEqual(expected, pixels);
        Assert.IsFalse(Run(Packet(3, [9, 8, 7, 16], bands: [0]), 16));
        CollectionAssert.AreEqual(expected, pixels);
    }

    [TestMethod]
    public void RecycledColumnsRetainAlphaAndRollbackTheLastSuccessfulVersion()
    {
        var decoder = new ClearCodecDecoder();
        for (int seq = 0; seq < 6; seq++)
        {
            var f = new GuardedFrame(1, 4);
            bool keep = seq % 2 == 0;
            byte[] literal = [1, 3, (byte)seq, 3, 4, 7, 8, 9];
            Assert.IsTrue(Decode(decoder, Packet(seq, bands: Band(0, 1, 4, literal), reset: true), f, keep));
            f.Paint((_, y) => y switch { 1 => Bgra(seq, 3, 4), 2 => Bgra(7, 8, 9), _ => Bgra(10, 20, 30) }, keep);
            f.Verify();
            var bad = Packet(seq + 1, bands: [.. Band(0, 1, 4, [0, 1, 44, 33, 22]), 0], reset: true);
            Assert.IsFalse(Decode(decoder, bad, new GuardedFrame(1, 4)));
        }
        var replay = new GuardedFrame(1, 4);
        Assert.IsTrue(Decode(decoder, Packet(6, bands: Band(0, 1, 4, [0, 128])), replay));
        replay.Paint((_, y) => y switch { 1 => Bgra(5, 3, 4), 2 => Bgra(7, 8, 9), _ => Bgra(10, 20, 30) }, false);
        replay.Verify();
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
    public void RawSubcodecExpandsOddRowsAtBothAlphaSettings(int width)
    {
        var d = new ClearCodecDecoder();
        var input = new byte[width * 5 * 3];
        for (int i = 0; i < input.Length; i++)
            input[i] = Sample(i / 3 % width, i / 3 / width, i % 3);
        for (int seq = 0; seq <= 1; seq++)
        {
            var f = new GuardedFrame(width, 5, seq == 0 ? (byte)0xA5 : (byte)0x5A);
            Assert.IsTrue(Decode(d, Packet(seq, sub: Sub(0, 0, 0, width, 5, input)), f, seq == 1));
            f.Paint((x, y) => Bgra(Sample(x, y, 0), Sample(x, y, 1), Sample(x, y, 2)), seq == 1);
            f.Verify();
        }
    }

    private static byte[] Patch(int kind, int x, int y) => Sub(kind, x, y, 2, 2, kind switch
    {
        0 => [1, 1, 1, 2, 2, 2, 3, 3, 3, 4, 4, 4],
        1 => NsPacket(1, false, [1, 2, 3, 4], new byte[4], new byte[4], []),
        // Four palette entries, zero repeats, one suite spanning the row boundary.
        _ => [4, 1, 1, 1, 2, 2, 2, 3, 3, 3, 4, 4, 4, 0x0F, 0]
    });

    [TestMethod]
    [DataRow(0)]
    [DataRow(1)]
    [DataRow(2)]
    public void SubcodecOverridesBandAndResidualAtBottomRight(int kind)
    {
        var f = new GuardedFrame(4, 4);
        byte[] band = Band(2, 1, 4, [1, 3, 40, 50, 60, 70, 80, 90]);
        byte[] input = Packet(254, [7, 8, 9, 16], band, Patch(kind, 2, 2), glyph: 3999);
        var decoder = new ClearCodecDecoder();
        Assert.IsTrue(Decode(decoder, input, f));
        uint Pixel(int x, int y)
        {
            if (x >= 2 && y >= 2)
            {
                int value = 1 + (y - 2) * 2 + x - 2;
                return Bgra(value, value, value);
            }
            if (x != 2) return Bgra(7, 8, 9);
            return y == 1 ? Bgra(40, 50, 60) : Bgra(10, 20, 30);
        }
        f.Paint(Pixel);
        f.Verify();
        var hit = new GuardedFrame(4, 4, 0x5A);
        Assert.IsTrue(Decode(decoder, Glyph(255, 3999), hit, keep: true));
        hit.Paint(Pixel, keepAlpha: true);
        hit.Verify();
    }

    [TestMethod]
    [DataRow(0, 3, 2)]
    [DataRow(0, 2, 3)]
    [DataRow(1, 3, 2)]
    [DataRow(1, 2, 3)]
    [DataRow(2, 3, 2)]
    [DataRow(2, 2, 3)]
    public void SubcodecMustFitCommandEvenWithSpareSurface(int kind, int x, int y)
    {
        var f = new GuardedFrame(6, 6);
        Assert.IsFalse(Decode(new(), Packet(0, sub: Patch(kind, x, y)), f, width: 4, height: 4));
        f.Verify();
    }

    [TestMethod]
    [DataRow(0, 0)]
    [DataRow(0, 2)]
    [DataRow(254, 0)]
    [DataRow(255, 1)]
    [DataRow(255, 255)]
    public void WrongSequenceLeavesExpectedNumberAvailable(int start, int wrong)
    {
        var d = new ClearCodecDecoder();
        var f = new GuardedFrame(3, 1);
        Assert.IsTrue(Decode(d, Packet(start, [7, 8, 9, 3]), f));
        f.Paint((_, _) => Bgra(7, 8, 9));
        f.Verify();
        Assert.IsFalse(Decode(d, Packet(wrong, [22, 23, 24, 3]), f));
        f.Verify();
        Assert.IsTrue(Decode(d, Packet((start + 1) % 256, [1, 2, 3, 3]), f));
        f.Paint((_, _) => Bgra(1, 2, 3));
        f.Verify();
    }

    [TestMethod]
    [DataRow(6)]
    [DataRow(7)]
    [DataRow(8)]
    [DataRow(255)]
    [DataRow(65535)]
    [DataRow(int.MaxValue)]
    public void ResidualRunMustExactlyFillRemainingPixels(int run)
    {
        var f = new GuardedFrame(3, 3);
        byte[] residual = Write(w =>
        {
            w.Write(new byte[] { 1, 2, 3, 2, 4, 5, 6 });
            w.Write((byte)Math.Min(run, 255));
            if (run >= 255) w.Words(Math.Min(run, 65535));
            if (run >= 65535) w.Write(run);
        });
        bool ok = Decode(new(), Packet(0, residual), f);
        if (run == 7) f.Paint((x, y) => y == 0 && x < 2 ? Bgra(1, 2, 3) : Bgra(4, 5, 6));
        f.Verify();
        Assert.AreEqual(run == 7, ok);
    }

    [TestMethod]
    [DataRow(0, 1, 1)]
    [DataRow(3999, 1, 3)]
    [DataRow(3999, 3, 1)]
    [DataRow(3999, 2, 2)]
    public void ReplacedGlyphKeepsOriginalPitchWhenClipped(int index, int visibleW, int visibleH)
    {
        var d = new ClearCodecDecoder();
        var full = new GuardedFrame(3, 3);
        Assert.IsTrue(Decode(d, Packet(254, [10, 10, 10, 9], glyph: index), full));
        byte[] rows = [1, 2, 3, 3, 4, 5, 6, 3, 7, 8, 9, 3];
        Assert.IsTrue(Decode(d, Packet(255, rows, glyph: index), full));
        var clipped = new GuardedFrame(visibleW, visibleH);
        Assert.IsTrue(Decode(d, Glyph(0, index), clipped, keep: true, width: 3, height: 3));
        clipped.Paint((_, y) => Bgra(1 + y * 3, 2 + y * 3, 3 + y * 3), true);
        clipped.Verify();
    }

    [TestMethod]
    [DataRow(0)]
    [DataRow(3999)]
    [DataRow(4000)]
    [DataRow(65535)]
    public void MissingGlyphHasNoPixels(int slot)
    {
        var f = new GuardedFrame(1, 1);
        var d = new ClearCodecDecoder();
        Assert.IsFalse(Decode(d, Glyph(127, slot), f));
        f.Verify();
        if (slot >= 4000)
        {
            Assert.IsFalse(Decode(d, Packet(127, [1, 2, 3, 1], glyph: slot), f));
            f.Verify();
        }
    }

    [TestMethod]
    [DataRow(255, 1)]
    [DataRow(256, 1)]
    [DataRow(255, 257)]
    [DataRow(256, 256)]
    public void ExtendedResidualExactlyFillsFrame(int width, int height)
    {
        int count = width * height;
        byte[] residual = Write(w =>
        {
            w.Write(new byte[] { 7, 8, 9, 255 });
            w.Words(Math.Min(count, 65535));
            if (count >= 65535) w.Write(count);
        });
        var f = new GuardedFrame(width, height);
        Assert.IsTrue(Decode(new(), Packet(0, residual), f, keep: true));
        f.Paint((_, _) => Bgra(7, 8, 9), true);
        f.Verify();
    }

    [TestMethod]
    [DataRow(1)]
    [DataRow(51)]
    [DataRow(52)]
    [DataRow(53)]
    public void BandHeightLimitAppliesBeforeClipping(int height)
    {
        var f = new GuardedFrame(1, 1);
        byte[] band = Band(0, 1, height, [0, 1, 7, 8, 9]);
        bool ok = Decode(new(), Packet(0, bands: band), f, height: height);
        if (height <= 52) f.Set(0, 0, Bgra(7, 8, 9));
        f.Verify();
        Assert.AreEqual(height <= 52, ok);
    }

    private static byte[] Reference(bool small, int slot) => small
        ? [(byte)slot, (byte)(0x40 | (slot >> 8)), 0]
        : [(byte)slot, (byte)(0x80 | (slot >> 8))];

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void FullColumnCacheWrapsExactlyOneSlot(bool small)
    {
        int capacity = small ? 16384 : 32768;
        var d = new ClearCodecDecoder();
        const int batch = 256;
        var output = new GuardedFrame(batch, 1);
        int seq = 0;
        for (int start = 0; start < capacity; start += batch)
        {
            var columns = Write(w =>
            {
                for (int x = 0; x < batch; x++)
                {
                    w.Words(0x100);
                    w.Words(start + x);
                    w.Write((byte)99);
                }
            });
            Assert.IsTrue(Decode(d, Packet(seq++, bands: Band(0, batch, 1, columns)), output));
            output.Paint((x, _) => Bgra(x, start / batch, 99));
            output.Verify($"batch beginning at {start}");
        }

        void ReadSlots(bool wrapped)
        {
            byte[] hits = [.. Reference(small, capacity - 1), .. Reference(small, 0), .. Reference(small, 1)];
            var f = new GuardedFrame(3, 1);
            Assert.IsTrue(Decode(d, Packet(seq++, bands: Band(0, 3, 1, hits)), f, keep: true));
            f.Set(0, 0, Bgra(255, capacity / batch - 1, 99), true);
            f.Set(1, 0, wrapped ? Bgra(17, 33, 65) : Bgra(0, 0, 99), true);
            f.Set(2, 0, Bgra(1, 0, 99), true);
            f.Verify();
        }
        ReadSlots(false);
        var replacement = new GuardedFrame(1, 1);
        Assert.IsTrue(Decode(d, Packet(seq++, bands: Band(0, 1, 1, [0, 1, 17, 33, 65])), replacement));
        replacement.Set(0, 0, Bgra(17, 33, 65));
        replacement.Verify();
        ReadSlots(true);
    }

    [TestMethod]
    [DataRow(false, 0)]
    [DataRow(false, 32767)]
    [DataRow(true, 0)]
    [DataRow(true, 16383)]
    public void ColdColumnCannotReplayPixelsFromBeforeReset(bool small, int slot)
    {
        var d = new ClearCodecDecoder();
        Assert.IsTrue(Decode(d, Packet(5, bands: Band(0, 1, 1, [0, 1, 77, 88, 99])), new(1, 1)));
        d.Reset();
        var f = new GuardedFrame(1, 3);
        Assert.IsTrue(Decode(d, Packet(0, bands: Band(0, 1, 3, Reference(small, slot))), f, keep: true));
        // Cold full columns are zero-initialized. A zero-length short column exposes the band background.
        f.Paint((_, _) => small ? Bgra(10, 20, 30) : Bgra(0, 0, 0), true);
        f.Verify();
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void RejectedLayerRestoresBothCacheAndSequence(bool small)
    {
        var d = new ClearCodecDecoder();
        var f = new GuardedFrame(1, 1);
        Assert.IsTrue(Decode(d, Packet(254, bands: Band(0, 1, 1, [0, 1, 1, 2, 3])), f));
        byte[] rejected = Packet(255, bands: Band(0, 1, 1, [0, 1, 4, 5, 6]), sub: [0], reset: true);
        byte[] before = f.Bytes.ToArray();
        Assert.IsFalse(Decode(d, rejected, f));
        Assert.IsTrue(f.Bytes.SequenceEqual(before));
        Assert.IsTrue(Decode(d, Packet(255, bands: Band(0, 1, 1, Reference(small, 0))), f));
        f.Set(0, 0, Bgra(1, 2, 3));
        f.Verify();
    }
}
