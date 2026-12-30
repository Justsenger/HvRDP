using HvRDP.Codecs;
using HvRDP.Graphics;
using HvRDP.Memory;
using Microsoft.Win32.SafeHandles;
using static HvRDP.Tests.CodecsConformance.GuardedFrame;
using static HvRDP.Tests.CodecsConformance.Samples;

namespace HvRDP.Tests.CodecsConformance;

[TestClass]
public sealed partial class ProgressivePassTests
{
    private static byte[] First(short[] y, int extra, int x = 0, int row = 0, bool delta = false)
    {
        byte[] luma = ProgressiveTestEncoder.EncodeRlgr1Simple(y);
        byte[] neutral = ProgressiveTestEncoder.EncodeRlgr1Simple(new short[4096]);
        return Block(0xCCC6, Write(w =>
        {
            w.Write(new byte[3]);
            w.Words(x, row);
            w.Write(delta);
            w.Write(extra == 0 ? byte.MaxValue : (byte)0);
            w.Words(luma.Length, neutral.Length, neutral.Length, 0);
            w.Write(luma);
            w.Write(neutral);
            w.Write(neutral);
        }));
    }

    private static byte[] Upgrade(int extra, byte[] srl, byte[] raw, int component = -1, int index = 0) =>
        Block(0xCCC7, Write(w =>
        {
            byte[] indices = new byte[3];
            if (component >= 0) indices[component] = (byte)index;
            w.Write(indices);
            w.Words(0, 0);
            w.Write(extra == 0 ? byte.MaxValue : (byte)0);
            w.Words(srl.Length, raw.Length, 0, 0, 0, 0);
            w.Write(srl);
            w.Write(raw);
        }));

    private static byte[] Frame(bool extrapolate, int extra, byte[][] tiles, HvRdpRect[]? clip = null)
    {
        clip ??= [new(0, 0, 64, 64)];
        byte[] region = Write(w =>
        {
            w.Write((byte)64);
            w.Words(clip.Length);
            w.Write((byte)1);
            w.Write(extra > 0);
            w.Write(extrapolate);
            w.Words(tiles.Length);
            w.Write(tiles.Sum(t => t.Length));
            foreach (var r in clip) w.Words(r.Left, r.Top, r.Width, r.Height);
            w.Write(new byte[] { 0x66, 0x66, 0x66, 0x66, 0x66 });
            if (extra > 0)
            {
                // Refine luma only. Both chroma components are already at full precision.
                w.Write((byte)(100 - extra * 10));
                w.Write(Enumerable.Repeat((byte)(17 * extra), 5).ToArray());
                w.Write(new byte[10]);
            }
            foreach (var tile in tiles) w.Write(tile);
        });
        return [.. Block(0xCCC1, [1, 0, 0, 0, 1, 0]), .. Block(0xCCC4, region), .. Block(0xCCC2, [])];
    }

    private static bool Decode(ProgressiveDecoder d, uint id, byte[] packet, GuardedFrame f, Region16 dirty) =>
        d.TryDecompress(3, id, packet, f.Bytes, f.Stride, true, f.Right, f.Bottom, Left, Top, dirty);

    private static uint Gray(int value) => Bgra(value, value, value);

    private static void CheckTile(GuardedFrame f, short[] state, bool extrapolate, int pass)
    {
        short[] spatial = WaveletTests.Inverse(state, extrapolate);
        f.Paint((x, y) => Gray(128 + (spatial[64 * y + x] >> 5)), true);
        f.Verify($"pass={pass}, extrapolate={extrapolate}");
    }

    [TestMethod]
    [DataRow(false, 1)]
    [DataRow(false, -1)]
    [DataRow(true, 1)]
    [DataRow(true, -1)]
    public void ThreeUpgradesCarryNewSrlSignsIntoRawRefinements(bool extrapolate, int sign)
    {
        int ll = extrapolate ? 4015 : 4032;
        short[] encoded = new short[4096];
        encoded[0] = 1;
        encoded[1] = -2;
        encoded[2] = 3;
        encoded[3] = -1;
        encoded[ll - 1] = -1;
        encoded[ll] = 1;
        short[] state = encoded.Select(c => (short)(c * 256)).ToArray();
        Array.Fill(state, (short)256, ll, 4096 - ll);

        var d = new ProgressiveDecoder();
        var f = new GuardedFrame(64, 64);
        var dirty = new Region16();
        Assert.IsTrue(Decode(d, 1, Frame(extrapolate, 3, [First(encoded, 3)]), f, dirty));
        CheckTile(f, state, extrapolate, 1);
        for (int pass = 2; pass <= 4; pass++)
        {
            int extra = 4 - pass;
            int scale = 32 << extra;
            int next = 4 + pass - 2;
            // One new signed coefficient at the first remaining zero. Subsequent SRL
            // zero runs span the band boundaries. Previously signed positions consume RAW.
            byte[] srl = [sign < 0 ? (byte)0xA0 : (byte)0x80, 0, 0, 0];
            int bit = 0;
            byte[] raw = new byte[(next + 1 + 4096 - ll + 7) / 8];
            for (int i = 0; i < state.Length; i++)
            {
                if (i < ll && state[i] == 0) continue;
                if ((i + pass) % 3 != 0 || i == next - 1)
                {
                    raw[bit / 8] |= (byte)(128 >> (bit % 8));
                    state[i] += (short)(scale * (i >= ll ? 1 : Math.Sign(state[i])));
                }
                bit++;
            }
            state[next] = (short)(sign * scale);
            sign = -sign;
            byte[] frame = Frame(extrapolate, extra, [Upgrade(extra, srl, raw)]);
            Assert.IsTrue(Decode(d, (uint)pass, frame, f, dirty));
            CheckTile(f, state, extrapolate, pass);
            Assert.AreEqual(new HvRdpRect(Left, Top, f.Right, f.Bottom), dirty.Extents);
        }
    }

    [TestMethod]
    [DataRow(0, 1)]
    [DataRow(1, 1)]
    [DataRow(2, 1)]
    [DataRow(0, 255)]
    [DataRow(1, 255)]
    [DataRow(2, 255)]
    public void BadUpgradeQuantIndexDoesNotConsumePass(int channel, int index)
    {
        var d = new ProgressiveDecoder();
        var f = new GuardedFrame(9, 7);
        var dirty = new Region16();
        Assert.IsTrue(Decode(d, 1, Frame(false, 1, [First(new short[4096], 1)]), f, dirty));
        byte[] raw = Enumerable.Repeat((byte)255, 8).ToArray();
        byte[] rejected = Upgrade(0, new byte[4], raw, channel, index);
        Assert.IsFalse(Decode(d, 2, Frame(false, 0, [rejected]), f, dirty));
        Assert.IsTrue(dirty.IsEmpty);
        f.Paint((_, _) => Gray(128), true);
        f.Verify();
        Assert.IsTrue(Decode(d, 2, Frame(false, 0, [Upgrade(0, new byte[4], raw)]), f, dirty));
        f.Paint((_, _) => Gray(129), true);
        f.Verify();
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void FinalRawCoefficientRequiresItsOwnBit(bool extrapolate)
    {
        // 64 LL values and one signed detail, or 81 LL values and no signed detail.
        int bits = extrapolate ? 81 : 65;
        short[] coefficients = new short[4096];
        if (!extrapolate) coefficients[0] = 1;
        var d = new ProgressiveDecoder();
        var dirty = new Region16();
        var f = new GuardedFrame(64, 64);
        byte[] first = Frame(extrapolate, 1, [First(coefficients, 1)]);
        Assert.IsTrue(Decode(d, 1, first, f, dirty));
        byte[] raw = new byte[bits / 8 + 1];
        Array.Fill(raw, (byte)0xFF);
        raw[^1] = 0x80;
        var control = new ProgressiveDecoder();
        var full = new GuardedFrame(64, 64);
        Assert.IsTrue(Decode(control, 1, first, full, dirty));
        Assert.IsTrue(Decode(control, 2, Frame(extrapolate, 0, [Upgrade(0, new byte[4], raw)]), full, dirty));
        short[] refined = new short[4096];
        if (!extrapolate) refined[0] = 96;
        Array.Fill(refined, (short)32, extrapolate ? 4015 : 4032, extrapolate ? 81 : 64);
        CheckTile(full, refined, extrapolate, 2);
        Assert.IsFalse(full.Bytes.AsSpan().SequenceEqual(f.Bytes));
        bool accepted = Decode(d, 2, Frame(extrapolate, 0, [Upgrade(0, new byte[4], raw[..^1])]), f, dirty);
        f.VerifyGuards();
        Assert.IsFalse(accepted, $"Only {bits - 1} RAW bits for {bits} refinements, dirty={dirty.Count}");
        Assert.IsTrue(dirty.IsEmpty);
        CheckTile(f, coefficients.Select(c => (short)(64 * c)).ToArray(), extrapolate, 1);
    }

    [TestMethod]
    public void ReusedTilesKeepSeparateContextAndLatestHistoryAcrossRejectedPackets()
    {
        var d = new ProgressiveDecoder();
        byte[] pixels = new byte[16384];
        var dirty = new Region16();
        bool Draw(uint context, byte[] packet) =>
            d.TryDecompress(1, 7, packet, pixels, 256, false, 64, 64, 0, 0, dirty, context);

        byte[] first = Frame(false, 1, [First(new short[4096], 1)]);
        byte[] overwrite = Frame(false, 0, [Constant(160)]);
        byte[] malformed = [.. Frame(false, 0, [Constant(205), Constant(210)]), 0];
        Assert.IsTrue(Draw(1, first));
        for (int i = 0; i < 20; i++)
        {
            Assert.IsTrue(Draw(2, overwrite));
            Assert.IsFalse(Draw(2, malformed));
            Assert.AreEqual((byte)160, pixels[0]);
        }
        d.DeleteEncodingContext(1, 2);
        Assert.IsTrue(Draw(3, Frame(false, 0, [Constant(130, delta: true)])));
        Assert.AreEqual((byte)162, pixels[0]);
        Assert.IsTrue(Draw(1, Frame(false, 0, [Upgrade(0, new byte[4], Enumerable.Repeat((byte)255, 8).ToArray())])));
        Assert.AreEqual((byte)129, pixels[0]);
        d.DeleteSurfaceContext(1);
        Assert.IsTrue(Draw(3, Frame(false, 0, [Constant(130, delta: true)])));
        Assert.AreEqual((byte)130, pixels[0]);
    }

    [TestMethod]
    public void RepeatedTileUpdatesAndRegionUnionsDoNotAllocateAfterWarmup()
    {
        var d = new ProgressiveDecoder();
        var dirty = new Region16();
        var f = new GuardedFrame(64, 64);
        byte[] packet = Frame(false, 0, [Constant(153), Constant(131, delta: true)],
            [new(0, 0, 7, 30), new(13, 2, 48, 37), new(5, 25, 22, 55)]);
        for (uint i = 0; i < 12; i++) Assert.IsTrue(Decode(d, i, packet, f, dirty));
        long start = GC.GetAllocatedBytesForCurrentThread();
        bool success = true;
        for (uint i = 12; i < 44; i++) success &= Decode(d, i, packet, f, dirty);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - start;
        Assert.IsTrue(success);
        Assert.AreEqual(0L, allocated);
    }

    private static byte[] Constant(int gray, int x = 0, int y = 0, bool delta = false)
    {
        short[] samples = new short[4096];
        samples[4032] = checked((short)(gray - 128));
        return First(samples, 0, x, y, delta);
    }

    [TestMethod]
    [DataRow(63, 63)]
    [DataRow(64, 64)]
    [DataRow(65, 65)]
    [DataRow(127, 67)]
    [DataRow(128, 128)]
    public void OverlappingLClipPreservesHolesAndTileSeams(int width, int height)
    {
        HvRdpRect[] clip = [new(3, 2, 19, 128), new(3, 49, 128, 68), new(7, 4, 11, 59), new(63, 63, 65, 65)];
        List<byte[]> tiles = [];
        for (int y = 0; y < height; y += 64)
            for (int x = 0; x < width; x += 64)
                tiles.Add(Constant(120 + x / 16 + y / 8, x / 64, y / 64));
        var f = new GuardedFrame(width, height);
        var dirty = new Region16();
        Assert.IsTrue(Decode(new(), 1, Frame(false, 0, tiles.ToArray(), clip), f, dirty));

        int[,] hits = new int[height, width];
        foreach (var r in dirty.Rectangles)
        {
            Assert.IsTrue(r.Left >= Left && r.Top >= Top && r.Right <= f.Right && r.Bottom <= f.Bottom);
            for (int y = r.Top; y < r.Bottom; y++)
                for (int x = r.Left; x < r.Right; x++)
                    hits[y - Top, x - Left]++;
        }
        for (int y = 0; y < height; y++)
        for (int x = 0; x < width; x++)
        {
            bool visible = (x >= 3 && x < 19 && y >= 2) || (x >= 3 && y >= 49 && y < 68);
            Assert.AreEqual(visible ? 1 : 0, hits[y, x], $"({x},{y})");
            if (visible) f.Set(x, y, Gray(120 + (x / 64) * 4 + (y / 64) * 8), true);
        }
        f.Verify();
    }

    [TestMethod]
    [DataRow(false, false)]
    [DataRow(true, false)]
    [DataRow(false, true)]
    [DataRow(true, true)]
    public void SameCoordinateRespectsEarlierTileInStreamOrder(bool sameRegion, bool delta)
    {
        var d = new ProgressiveDecoder();
        var f = new GuardedFrame(17, 11);
        var dirty = new Region16();
        byte[] first = Constant(135);
        byte[] second = Constant(125, delta: delta);
        if (sameRegion)
            Assert.IsTrue(Decode(d, 1, Frame(false, 0, [first, second]), f, dirty));
        else
        {
            Assert.IsTrue(Decode(d, 1, Frame(false, 0, [first]), f, dirty));
            f.Paint((_, _) => Gray(135), true);
            f.Verify();
            Assert.IsTrue(Decode(d, 1, Frame(false, 0, [second]), f, dirty));
        }
        f.Paint((_, _) => Gray(delta ? 132 : 125), true);
        f.Verify();
        Assert.AreEqual(1, dirty.Count);
    }

    [TestMethod]
    public void ProgressiveUpgradeOnlyFramesAreMarkedAsRefinementAndCoalesceSafely()
    {
        short[] encoded = new short[4096];
        encoded[4032] = 1;
        byte[] firstPkt = Frame(false, 1, [First(encoded, 1)]);
        byte[] upgradePkt = Frame(false, 0, [Upgrade(0, [0, 0, 0, 0], new byte[12])]);

        // 1. Decoder tracks upgrade-only vs new-tile frames cleanly.
        var decoder = new ProgressiveDecoder();
        var guarded = new GuardedFrame(64, 64);
        var dirty = new Region16();
        Assert.IsTrue(Decode(decoder, 1, firstPkt, guarded, dirty));
        Assert.IsFalse(decoder.LastFrameWasUpgradeOnly);
        Assert.IsTrue(Decode(decoder, 2, upgradePkt, guarded, dirty));
        Assert.IsTrue(decoder.LastFrameWasUpgradeOnly);

        // 2. End-to-end CPU pipeline: First -> false, Upgrade-only -> true, coalesced First+Upgrade -> false,
        //    SolidFill + Upgrade in same EndFrame -> false.
        using var compositor = new FrameCompositor(initialNativeCursorMode: true);
        using var software = new GfxSoftwareCodecProvider();
        using var pipeline = new GfxSurfacePipeline(
            compositor,
            static () => { },
            static _ => { },
            softwareCodecs: software,
            forceSoftwareRendering: true);

        Assert.IsTrue(pipeline.ResetGraphics(64, 64, 1));
        Assert.IsTrue(pipeline.CreateSurface(1, 64, 64, GfxSurfacePixelFormat.Xrgb8888));
        pipeline.MapSurfaceToOutput(1, 0, 0, 2);

        pipeline.StartFrame(100, 1);
        pipeline.WireToSurfaceSoftwareCodec(1, RdpgfxCodecIds.CaProgressive, GfxSurfacePixelFormat.Xrgb8888, new(0, 0, 64, 64), firstPkt);
        pipeline.EndFrame(1, 10);
        using (var f1 = compositor.ProduceNextFrame())
        {
            Assert.IsNotNull(f1);
            Assert.IsFalse(f1.IsRefinement);
            using var retained = f1.Retain();
            Assert.IsFalse(retained.IsRefinement);
        }

        pipeline.StartFrame(101, 2);
        pipeline.WireToSurfaceSoftwareCodec(1, RdpgfxCodecIds.CaProgressive, GfxSurfacePixelFormat.Xrgb8888, new(0, 0, 64, 64), upgradePkt);
        pipeline.EndFrame(2, 20);
        using (var f2 = compositor.ProduceNextFrame())
        {
            Assert.IsNotNull(f2);
            Assert.IsTrue(f2.IsRefinement);
            using var retained = f2.Retain();
            Assert.IsTrue(retained.IsRefinement);
        }

        // Coalescing: First followed immediately by Upgrade before consumer reads -> must report new content (IsRefinement == false).
        pipeline.StartFrame(102, 3);
        pipeline.WireToSurfaceSoftwareCodec(1, RdpgfxCodecIds.CaProgressive, GfxSurfacePixelFormat.Xrgb8888, new(0, 0, 64, 64), firstPkt);
        pipeline.EndFrame(3, 30);
        pipeline.StartFrame(103, 4);
        pipeline.WireToSurfaceSoftwareCodec(1, RdpgfxCodecIds.CaProgressive, GfxSurfacePixelFormat.Xrgb8888, new(0, 0, 64, 64), upgradePkt);
        pipeline.EndFrame(4, 40);
        using (var fCoalesced = compositor.ProduceNextFrame())
        {
            Assert.IsNotNull(fCoalesced);
            Assert.IsFalse(fCoalesced.IsRefinement);
        }

        // Mixed commands in one EndFrame (SolidFill + Upgrade) -> new content (IsRefinement == false).
        pipeline.StartFrame(104, 5);
        pipeline.SolidFill(1, 10, 20, 30, [new HvRdpRect(0, 0, 8, 8)]);
        pipeline.WireToSurfaceSoftwareCodec(1, RdpgfxCodecIds.CaProgressive, GfxSurfacePixelFormat.Xrgb8888, new(0, 0, 64, 64), upgradePkt);
        pipeline.EndFrame(5, 50);
        using (var fMixed = compositor.ProduceNextFrame())
        {
            Assert.IsNotNull(fMixed);
            Assert.IsFalse(fMixed.IsRefinement);
        }

        // 3. GPU frame contract packs IsRefinement cleanly into bit 48 without disturbing slot/width/height.
        using var h1 = new SafeFileHandle(0, ownsHandle: false);
        using var h2 = new SafeFileHandle(0, ownsHandle: false);
        using var gNormal = new HvRdpGpuFrame(1, 2, 3, 2, 1600, 866, h1, 10, 11);
        using var gRefinement = new HvRdpGpuFrame(1, 2, 4, 2, 1600, 866, h2, 12, 13, isRefinement: true);
        Assert.IsFalse(gNormal.IsRefinement);
        Assert.AreEqual(0UL, gNormal.PackedSlotDims & (1UL << 48));
        Assert.IsTrue(gRefinement.IsRefinement);
        Assert.AreNotEqual(0UL, gRefinement.PackedSlotDims & (1UL << 48));
        Assert.AreEqual(2UL, gRefinement.PackedSlotDims & 0xFFFFUL);
        Assert.AreEqual(1600UL, (gRefinement.PackedSlotDims >> 16) & 0xFFFFUL);
        Assert.AreEqual(866UL, (gRefinement.PackedSlotDims >> 32) & 0xFFFFUL);
    }
}
