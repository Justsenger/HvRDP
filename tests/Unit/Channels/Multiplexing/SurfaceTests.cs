using HvRDP.Graphics;
using static System.Buffers.Binary.BinaryPrimitives;
using static HvRDP.Graphics.GfxSurfacePixelFormat;
using static HvRDP.Tests.MultiplexingGfx.Check;
using static HvRDP.Tests.MultiplexingGfx.GfxPdu;

namespace HvRDP.Tests.MultiplexingGfx;

[TestClass]
public sealed class SurfaceTests
{
    [TestMethod]
    [DataRow(1, 1, true)]
    [DataRow(8192, 1, true)]
    [DataRow(1, 8192, true)]
    [DataRow(0, 1, false)]
    [DataRow(1, 0, false)]
    [DataRow(-1, 1, false)]
    [DataRow(8193, 1, false)]
    [DataRow(1, 8193, false)]
    [DataRow(4096, 4096, false)]
    [DataRow(8192, 8192, false)]
    [DataRow(int.MaxValue, int.MaxValue, false)]
    public void DimensionsAndAreaMustBothFit(int w, int h, bool valid)
    {
        using var rig = new GraphicsRig();
        Assert.AreEqual(valid, rig.Pipeline.CreateSurface(ushort.MaxValue, w, h, Xrgb8888));
        if (valid)
        {
            var s = rig.Surface(ushort.MaxValue);
            Assert.AreEqual(w * 4, s.CpuStride);
            Assert.AreEqual(w * h * 4, s.CpuMirror!.Length);
            Assert.AreEqual(0xFF000000u, ReadUInt32LittleEndian(s.CpuMirror.AsSpan(s.CpuMirror.Length - 4)));
        }
        else Assert.IsNull(rig.Store.FindSurfaceLocked(ushort.MaxValue));
    }

    [TestMethod, DoNotParallelize]
    public void RealCombinedBudgetIncludesCacheAndCreditsReplacedBytes()
    {
        using var rig = new GraphicsRig();
        var pipe = rig.Pipeline;
        // (4096 - 4) * (4096 + 4) * 4 = 64 MiB - 64. Eight such surfaces
        // leave exactly 128 pixels for a smaller surface and the cache together.
        long allocated = 0;
        for (ushort id = 1; id <= 8; id++)
        {
            int bytes = rig.Create(id, 4092, 4100).CpuMirror!.Length;
            Assert.AreEqual(HvRdpLimits.MaxFrameBufferBytes, bytes);
            allocated += bytes;
        }
        var last = rig.Create(9, 128, 1);
        Assert.AreEqual(HvRdpLimits.MaxTotalSurfaceBytes, allocated + last.CpuMirror!.Length);
        Assert.IsFalse(pipe.CreateSurface(10, 1, 1, Xrgb8888));
        Assert.IsFalse(pipe.CreateSurface(9, 129, 1, Xrgb8888));
        Assert.AreSame(last, rig.Surface(9));
        Assert.IsFalse(pipe.SurfaceToCache(9, 1, 0, new(0, 0, 1, 1)));

        rig.Create(9, 127, 1);
        Assert.IsTrue(pipe.SurfaceToCache(9, 1, 0, new(0, 0, 1, 1)));
        Assert.IsFalse(pipe.SurfaceToCache(9, 2, 0, new(0, 0, 2, 1)));
        Assert.IsFalse(pipe.CreateSurface(9, 128, 1, Xrgb8888));
        pipe.EvictCacheEntry(0);
        rig.Create(9, 128, 1);
        Assert.IsFalse(pipe.CreateSurface(10, 1, 1, Xrgb8888));
    }

    [TestMethod]
    public void SurfaceCountLimitAllowsSameIdReplacementAndReleasesOneOnDelete()
    {
        using var rig = new GraphicsRig();
        const int count = HvRdpLimits.MaxGfxSurfaces;
        for (ushort i = 0; i < count; i++) rig.Create(i, 1, 1);
        Assert.IsFalse(rig.Pipeline.CreateSurface(count, 1, 1, Xrgb8888));
        rig.Create(0, 2, 2);
        Assert.IsFalse(rig.Pipeline.CreateSurface(count, 1, 1, Xrgb8888));
        rig.Pipeline.DeleteSurface(1);
        rig.Pipeline.DeleteSurface(1);
        rig.Create(count, 1, 1);
        Assert.IsFalse(rig.Pipeline.CreateSurface(count + 1, 1, 1, Xrgb8888));
    }

    [TestMethod]
    [DataRow(64, 64)]
    [DataRow(2, 3)]
    public void DuplicateIdReplacesPixelsContextAndMapping(int w, int h)
    {
        using var rig = new GraphicsRig(codecs: true);
        rig.Confirm();
        rig.Receive(CreateSurface(1, 64, 64), Start(5), ScaledOutput(0, 0, 64, 64), Progressive(1, 9));
        var old = rig.Surface(1);
        Assert.IsTrue(old.HasContent);
        Assert.AreEqual(1, rig.Codecs!.ProgressiveContexts);
        rig.Receive(CreateSurface(1, (ushort)w, (ushort)h));
        var fresh = rig.Surface(1);
        Assert.AreNotSame(old, fresh);
        Assert.IsNull(old.CpuMirror);
        Assert.IsFalse(rig.Store.HasMappedSurface);
        Assert.AreEqual(0, rig.Codecs.ProgressiveContexts);
        Assert.IsFalse(fresh.HasContent);
        Assert.AreEqual((w, h), (fresh.Width, fresh.Height));
        Assert.AreEqual(0xFF000000u, ReadUInt32LittleEndian(fresh.CpuMirror));
    }

    [TestMethod]
    [DataRow(0, 1, HvRdpErrorCode.ProtocolViolation)]
    [DataRow(1, 8193, HvRdpErrorCode.ProtocolViolation)]
    [DataRow(4096, 4096, HvRdpErrorCode.QuotaExceeded)]
    public void RejectedReplacementPreservesActiveMapping(int w, int h, HvRdpErrorCode code)
    {
        using var rig = new GraphicsRig();
        rig.Confirm();
        var original = rig.Create(1, 2, 2);
        rig.Receive(ScaledOutput(0, 0, 2, 2));
        Reject(() => rig.Receive(CreateSurface(1, (ushort)w, (ushort)h)), code);
        Assert.AreSame(original, rig.Surface(1));
        Assert.AreSame(original, rig.Store.Mappings.Single());
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void DeleteCurrentMappingRetainsAndRepaintsRemainingSurface(bool window)
    {
        using var rig = new GraphicsRig();
        rig.Confirm();
        rig.Receive(Reset(4, 2), Start(9), CreateSurface(1, 2, 2), CreateSurface(2, 2, 2));
        if (window) rig.Receive(Window(1, 7, 2, 2), Window(2, 8, 2, 2));
        else
        {
            rig.Pipeline.MapSurfaceToOutput(1, 0, 0, 1);
            rig.Pipeline.MapSurfaceToOutput(2, 2, 0, 1);
        }
        var keep = rig.Surface(1);
        var drop = rig.Surface(2);
        rig.Pipeline.SolidFill(1, 11, 12, 13, [new(0, 0, 2, 2)]);
        rig.Pipeline.SolidFill(2, 21, 22, 23, [new(0, 0, 2, 2)]);
        Assert.AreSame(drop, rig.Store.GetActiveMappingLocked());
        rig.Receive(End(9));
        using var initial = rig.Compositor.ProduceNextFrame();
        Assert.IsNotNull(initial);
        Assert.AreEqual((byte)21, initial.Pixels[window ? 0 : 8]);
        rig.Receive(Start(10), Command(10, [2, 0]));
        Assert.IsNull(drop.CpuMirror);
        Assert.AreSame(keep, rig.Store.GetActiveMappingLocked());
        Assert.IsTrue(keep.FrameDirtyFull);
        rig.Receive(End(10));
        using var frame = rig.Compositor.ProduceNextFrame();
        Assert.IsNotNull(frame);
        Assert.AreEqual((byte)11, frame.Pixels[0]);
        if (!window) Assert.AreEqual(0xFF000000u, ReadUInt32LittleEndian(frame.Pixels[8..]));
        rig.Receive(Command(10, [1, 0]));
        Assert.IsFalse(rig.Store.HasMappedSurface);
    }

    [TestMethod]
    [DataRow(1, 0)]
    [DataRow(-1, 0)]
    [DataRow(0, 1)]
    [DataRow(0, -1)]
    [DataRow(1, 1)]
    [DataRow(-1, -1)]
    [DataRow(0, 0)]
    [DataRow(3, 2)]
    public void SelfCopyUsesImmutableSourceIncludingClippedEdges(int dx, int dy)
    {
        using var rig = new GraphicsRig();
        var s = rig.Create(1, 7, 6);
        var pixels = Pattern(7 * 6 * 4);
        for (int i = 3; i < pixels.Length; i += 4) pixels[i] = 0xFF;
        rig.Pipeline.WireToSurfaceUncompressed(1, Xrgb8888, new(0, 0, 7, 6), pixels);
        s.FrameDirtyCount = 0;
        HvRdpRect src = new(1, 1, 6, 5);
        rig.Pipeline.SurfaceToSurface(1, 1, src, [(1 + dx, 1 + dy)]);

        byte[] expected = pixels.ToArray();
        for (int y = 0; y < 6; y++)
        for (int x = 0; x < 7; x++)
        {
            int sx = x - dx, sy = y - dy;
            if (sx is >= 1 and < 6 && sy is >= 1 and < 5)
                Array.Copy(pixels, (sy * 7 + sx) * 4, expected, (y * 7 + x) * 4, 4);
        }
        CollectionAssert.AreEqual(expected, s.CpuMirror);
        Assert.AreEqual(1, s.FrameDirtyCount);
        Assert.AreEqual(new HvRdpRect(1 + dx, 1 + dy, Math.Min(7, 6 + dx), Math.Min(6, 5 + dy)), s.FrameDirty[0]);
    }

    [TestMethod]
    public void MultipleDestinationsShareTheOriginalSnapshot()
    {
        using var rig = new GraphicsRig();
        var s = rig.Create(1, 7, 1);
        for (byte i = 0; i < 7; i++) rig.Pipeline.SolidFill(1, i, 0, 0, [new(i, 0, i + 1, 1)]);
        rig.Pipeline.SurfaceToSurface(1, 1, new(0, 0, 3, 1), [(1, 0), (4, 0)]);
        byte[] expected = [0, 0, 1, 2, 0, 1, 2];
        for (int i = 0; i < 7; i++) Assert.AreEqual(expected[i], s.CpuMirror![4 * i]);
    }

    [TestMethod]
    [DataRow(63, false)]
    [DataRow(64, false)]
    [DataRow(65, true)]
    public void DirtyTrackingPromotesOnlyAfterCapacity(int count, bool full)
    {
        using var surface = new GfxSurface { Width = 65, Height = 1 };
        for (int i = 0; i < count; i++) surface.RecordDirty(new(i, 0, i + 1, 1));
        surface.RecordDirty(new(0, 0, 1, 1));
        Assert.AreEqual(full, surface.FrameDirtyFull);
        Assert.AreEqual(Math.Min(count, 64), surface.FrameDirtyCount);
        Assert.AreEqual((0, 0, count, 1),
            (surface.PaintMinX, surface.PaintMinY, surface.PaintMaxX, surface.PaintMaxY));
    }

    [TestMethod]
    public void DirtyRegionClipsBeforeContainmentAndUnion()
    {
        using var surface = new GfxSurface { Width = 5, Height = 4 };
        surface.RecordDirty(new(5, 1, 7, 4));
        Assert.IsFalse(surface.HasContent);
        surface.RecordDirty(new(1, 1, 2, 3));
        surface.RecordDirty(new(-1, -1, 6, 5));
        surface.RecordDirty(new(2, 2, 3, 3));
        Assert.AreEqual(1, surface.FrameDirtyCount);
        Assert.AreEqual(new HvRdpRect(0, 0, 5, 4), surface.FrameDirty[0]);
        surface.MarkGpuAhead(default);
        Assert.IsFalse(surface.GpuAheadValid);
        surface.MarkGpuAhead(new(1, 2, 5, 4));
        surface.MarkGpuAhead(new(0, 0, 1, 1));
        Assert.AreEqual(surface.FrameDirty[0], surface.GpuAheadBox);
    }
}
