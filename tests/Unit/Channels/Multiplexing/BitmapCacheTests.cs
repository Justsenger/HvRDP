using HvRDP.Graphics;
using static System.Buffers.Binary.BinaryPrimitives;
using static HvRDP.Tests.MultiplexingGfx.GfxPdu;
using static HvRDP.Tests.MultiplexingGfx.Check;

namespace HvRDP.Tests.MultiplexingGfx;

[TestClass]
public sealed class BitmapCacheTests
{
    private static readonly HvRdpRect Pixel = new(0, 0, 1, 1);

    [TestMethod]
    [DataRow(4096, 0)]
    [DataRow(4096, 4095)]
    [DataRow(40960, 40959)]
    public void FullPopulationRetainsAllOtherSlotsAcrossReplacement(int count, int replaced)
    {
        using var rig = new GraphicsRig();
        const int width = 256;
        int height = count / width;
        rig.Create(1, width, height);
        var target = rig.Create(2, width, height);
        var pipe = rig.Pipeline;
        byte[] expected = new byte[count * 4];
        for (int i = 0; i < count; i++)
            WriteUInt32LittleEndian(expected.AsSpan(i * 4), 0xFF100000u + (uint)i);
        pipe.WireToSurfaceUncompressed(1, GfxSurfacePixelFormat.Xrgb8888, new(0, 0, width, height), expected);
        for (ushort i = 0; i < count; i++)
        {
            int x = i % width, y = i / width;
            Assert.IsTrue(pipe.SurfaceToCache(1, i, i, new(x, y, x + 1, y + 1)));
        }
        pipe.SolidFill(1, 0x99, 0x88, 0x77, [Pixel]);
        Assert.IsTrue(pipe.SurfaceToCache(1, ulong.MaxValue, (ushort)replaced, Pixel));
        WriteUInt32LittleEndian(expected.AsSpan(replaced * 4), 0xFF778899u);
        pipe.DeleteSurface(1);
        for (ushort i = 0; i < count; i++)
            pipe.CacheToSurface(i, 2, [(i % width, i / width)]);
        Assert.IsTrue(expected.AsSpan().SequenceEqual(target.CpuMirror));
        Assert.IsTrue(target.FrameDirtyFull);
    }

    [TestMethod]
    [DataRow(63)]
    [DataRow(64)]
    [DataRow(4096)]
    [DataRow(32768)]
    [DataRow(40959)]
    public void SparseAllocationAndResizeReplaceSlotDimensions(int slot)
    {
        using var rig = new GraphicsRig();
        var pipe = rig.Pipeline;
        rig.Create(1, 3, 3);
        var target = rig.Create(2, 4, 4);
        pipe.SolidFill(1, 7, 8, 9, [new(0, 0, 3, 3)]);
        Assert.IsTrue(pipe.SurfaceToCache(1, 1, (ushort)slot, new(0, 0, 3, 3)));
        pipe.SolidFill(1, 1, 2, 3, [new(0, 0, 1, 2)]);
        Assert.IsTrue(pipe.SurfaceToCache(1, 2, (ushort)slot, new(0, 0, 1, 2)));
        pipe.CacheToSurface((ushort)slot, 2, [(1, 1)]);
        Assert.AreEqual(new HvRdpRect(1, 1, 2, 3), target.FrameDirty[0]);
        for (int y = 0; y < 4; y++)
        for (int x = 0; x < 4; x++)
        {
            uint expected = x == 1 && y is 1 or 2 ? 0xFF030201u : 0xFF000000u;
            Assert.AreEqual(expected, ReadUInt32LittleEndian(target.CpuMirror.AsSpan(y * 16 + x * 4)));
        }
    }

    [TestMethod]
    [DataRow(40960)]
    [DataRow(65535)]
    public void InvalidSlotRejectedOnStoreAndIgnoredOnRead(int slot)
    {
        using var rig = new GraphicsRig();
        var surface = rig.Create(1, 1, 1);
        Assert.IsFalse(rig.Pipeline.SurfaceToCache(1, 11, (ushort)slot, Pixel));
        rig.Pipeline.CacheToSurface((ushort)slot, 1, [(0, 0)]);
        rig.Pipeline.EvictCacheEntry((ushort)slot);
        Assert.IsFalse(surface.HasContent);
    }

    [TestMethod]
    [DataRow(-1, 0)]
    [DataRow(0, -1)]
    [DataRow(3, 0)]
    [DataRow(0, 2)]
    public void InvalidDestinationDoesNotHideLaterValidPoint(int x, int y)
    {
        using var rig = new GraphicsRig();
        rig.Create(1, 1, 1);
        var target = rig.Create(2, 3, 2);
        rig.Pipeline.SolidFill(1, 14, 15, 16, [Pixel]);
        Assert.IsTrue(rig.Pipeline.SurfaceToCache(1, 77, 0, Pixel));
        rig.Pipeline.CacheToSurface(0, 2, [(x, y), (2, 1)]);
        Assert.AreEqual(1, target.FrameDirtyCount);
        Assert.AreEqual(new HvRdpRect(2, 1, 3, 2), target.FrameDirty[0]);
        Assert.AreEqual(0xFF100F0Eu, ReadUInt32LittleEndian(target.CpuMirror.AsSpan(20)));
    }

    [TestMethod]
    [DataRow(0, 0, 3, 2)]
    [DataRow(1, 0, 2, 2)]
    [DataRow(0, 1, 3, 1)]
    [DataRow(2, 1, 1, 1)]
    public void ClippedCacheCopyKeepsOriginalRowStride(int dx, int dy, int w, int h)
    {
        using var rig = new GraphicsRig();
        var pipe = rig.Pipeline;
        rig.Create(1, 5, 3);
        var target = rig.Create(2, 3, 2);
        var pixels = Pattern(5 * 3 * 4);
        for (int i = 3; i < pixels.Length; i += 4) pixels[i] = 255;
        pipe.WireToSurfaceUncompressed(1, GfxSurfacePixelFormat.Xrgb8888, new(0, 0, 5, 3), pixels);
        Assert.IsTrue(pipe.SurfaceToCache(1, 0, 1, new(1, 1, 6, 4)));
        pipe.CacheToSurface(1, 2, [(dx, dy)]);
        Assert.AreEqual(new HvRdpRect(dx, dy, dx + w, dy + h), target.FrameDirty[0]);
        for (int y = 0; y < 2; y++)
        for (int x = 0; x < 3; x++)
        {
            uint expected = x < dx || y < dy ? 0xFF000000u :
                ReadUInt32LittleEndian(pixels.AsSpan(((1 + y - dy) * 5 + 1 + x - dx) * 4));
            Assert.AreEqual(expected, ReadUInt32LittleEndian(target.CpuMirror.AsSpan(y * 12 + x * 4)));
        }
    }

    [TestMethod, DoNotParallelize]
    [DataRow(true, 16)]
    [DataRow(false, 100)]
    public void OnePixelOverCacheBudgetPreservesOldEntryUntilEviction(bool small, int mib)
    {
        using var rig = new GraphicsRig();
        rig.Confirm(small ? RdpgfxCapVersions.V81 : RdpgfxCapVersions.V115,
            small ? RdpgfxCapsFlags.SmallCache : RdpgfxCapsFlags.AvcDisabled);
        var pipe = rig.Pipeline;
        var source = rig.Create(1, 1024, 1024);
        var target = rig.Create(2, 2, 1);
        pipe.SolidFill(1, 0x45, 1, 2, [Pixel]);
        HvRdpRect whole = new(0, 0, 1024, 1024);
        ushort slots = (ushort)(mib / 4);
        for (ushort i = 0; i < slots; i++)
            Assert.IsTrue(pipe.SurfaceToCache(1, i, i, whole));
        Assert.IsFalse(pipe.SurfaceToCache(1, slots, slots, Pixel));
        Assert.IsTrue(pipe.SurfaceToCache(1, 123, 0, whole));
        pipe.EvictCacheEntry(0);
        pipe.EvictCacheEntry(0);
        Assert.IsTrue(pipe.SurfaceToCache(1, 0, 0, new(0, 0, 1024, 1023)));
        Assert.IsTrue(pipe.SurfaceToCache(1, 1, slots, new(0, 0, 1023, 1)));
        Assert.IsTrue(pipe.SurfaceToCache(1, 2, (ushort)(slots + 1), Pixel));
        pipe.SolidFill(1, 0x77, 0, 0, [Pixel]);
        Assert.AreEqual((byte)0x77, source.CpuMirror![0]);
        Assert.IsFalse(pipe.SurfaceToCache(1, 3, (ushort)(slots + 1), new(0, 0, 2, 1)));
        pipe.CacheToSurface((ushort)(slots + 1), 2, [(0, 0)]);
        Assert.AreEqual((byte)0x45, target.CpuMirror![0]);
        Assert.AreEqual((byte)0, target.CpuMirror[4]);
        pipe.EvictCacheEntry(slots);
        Assert.IsTrue(pipe.SurfaceToCache(1, 3, (ushort)(slots + 1), new(0, 0, 2, 1)));
    }

    [TestMethod]
    public void BatchedWireCacheCopyAndEvictionUseTheFullSlotId()
    {
        using var rig = new GraphicsRig();
        rig.Confirm();
        rig.Receive(CreateSurface(1, 2, 1), Start(1), Wire(RdpgfxCodecIds.Uncompressed, 1, 1, [12, 34, 56, 255]));
        var body = new byte[20];
        body[0] = 1;
        WriteUInt64LittleEndian(body.AsSpan(2), 1UL << 48);
        WriteUInt16LittleEndian(body.AsSpan(10), 4095);
        body[16] = body[18] = 1;
        byte[] copy = Command(7, [255, 15, 1, 0, 1, 0, 1, 0, 0, 0]);
        rig.Receive(Command(6, body), copy, Command(8, [255, 15]));
        var surface = rig.Surface(1);
        Assert.AreEqual(0xFF38220Cu, ReadUInt32LittleEndian(surface.CpuMirror.AsSpan(4)));
        rig.Pipeline.SolidFill(1, 0, 0, 0, [new(1, 0, 2, 1)]);
        rig.Receive(copy, End(1));
        Assert.AreEqual(0xFF000000u, ReadUInt32LittleEndian(surface.CpuMirror.AsSpan(4)));
        WriteUInt16LittleEndian(body.AsSpan(10), 40960);
        Reject(() => rig.Receive(Command(6, body)), HvRdpErrorCode.QuotaExceeded);
    }

    [TestMethod]
    public async Task ParallelIndependentSlotReplacementKeepsEachSnapshot()
    {
        using var rig = new GraphicsRig();
        var pipe = rig.Pipeline;
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task Writer(ushort id)
        {
            await start.Task.WaitAsync(TimeSpan.FromSeconds(5));
            for (byte i = 1; i <= 32; i++)
            {
                Assert.IsTrue(pipe.CreateSurface(id, 2, 2, GfxSurfacePixelFormat.Xrgb8888));
                pipe.SolidFill(id, (byte)id, i, 0, [new(0, 0, 2, 2)]);
                Assert.IsTrue(pipe.SurfaceToCache(id, i, id, new(0, 0, 1 + i % 2, 1)));
                pipe.DeleteSurface(id);
            }
        }

        var tasks = Enumerable.Range(1, 8).Select(i => Writer((ushort)i)).ToArray();
        start.SetResult();
        await Task.WhenAll(tasks).WaitAsync(TimeSpan.FromSeconds(5));
        var target = rig.Create(10, 8, 1);
        for (ushort i = 1; i <= 8; i++)
        {
            pipe.CacheToSurface(i, 10, [(i - 1, 0)]);
            Assert.AreEqual(0xFF002000u + i, ReadUInt32LittleEndian(target.CpuMirror.AsSpan((i - 1) * 4)));
        }
    }
}
