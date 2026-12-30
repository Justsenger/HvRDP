using HvRDP.Codecs;
using HvRDP.Graphics;
using HvRDP.Memory;
using static HvRDP.Tests.GpuMemory.Inspect;

namespace HvRDP.Tests.GpuMemory;

[TestClass, DoNotParallelize]
public sealed class SurfaceUploadTests : TrackResources
{
    [TestMethod]
    [DataRow(12, 1, false)]
    [DataRow(13, 4, true)]
    [DataRow(13, 5, true)]
    [DataRow(13, 6, false)]
    public void ClusterBudgetCountsOnlyGapsInsideTheFourBoxes(int count, int firstGap, bool merge)
    {
        // Four distant groups. For 13 strips, 208 dirty pixels allow 13 extra
        // pixels: eight one-pixel gaps plus a first gap of at most five.
        var strips = new HvRdpRect[count];
        int x = 0;
        for (int i = 0; i < count; i++)
        {
            if (i > 0) x += i switch { 1 => firstGap, 3 or 6 or 9 => 128, _ => 1 };
            strips[i] = new(x, 0, x + 16, 1);
            x += 16;
        }
        var boxes = new HvRdpRect[4];
        Assert.AreEqual(merge, D3D11Backend.TryCluster(strips, boxes));
        if (!merge) return;
        Assert.AreEqual(208 + 8 + firstGap, boxes.Sum(b => b.Width * b.Height));
        foreach (var strip in strips) Assert.IsTrue(boxes.Any(b => b.Contains(strip)));
    }

    [TestMethod]
    public void ClustersStayWithinOneSixteenthExtraAreaAndCoverEveryDirtyPixel()
    {
        var random = new Random(1234);
        var boxes = new HvRdpRect[4];
        var region = new Region16();
        for (int i = 0; i < 250; i++)
        {
            var rects = Enumerable.Range(0, random.Next(5, 48)).Select(_ =>
            {
                int x = random.Next(32), y = random.Next(32);
                return new HvRdpRect(x, y, x + random.Next(1, 14), y + random.Next(1, 14));
            }).ToArray();
            region.SetUnion(rects);
            if (!D3D11Backend.TryCluster(region.Rectangles, boxes)) continue;
            long source = 0;
            foreach (var rect in region.Rectangles)
            {
                source += rect.Width * rect.Height;
                Assert.IsTrue(boxes.Any(b => b.Contains(rect)));
            }
            Assert.IsGreaterThan(12, region.Count);
            Assert.IsTrue(boxes.Sum(b => (long)b.Width * b.Height) <= source + source / 16);
        }
    }

    [TestMethod]
    public void OpaqueAlphaMatchesScalarOnOddOffsetsPartialRowsTailsAndTightFrames()
    {
        foreach (int w in new[] { 1, 3, 4, 5, 7, 8, 9, 15, 16, 17, 65 })
        foreach (int padding in new[] { 0, 1, 3, 9 })
        {
            int left = padding == 0 ? 0 : 1;
            int stride = (left + w) * 4 + padding;
            byte[] pixels = new byte[6 * stride];
            new Random(w + padding).NextBytes(pixels);
            var expected = pixels.ToArray();
            for (int y = 1; y < 5; y++)
                for (int x = left; x < left + w; x++)
                    expected[y * stride + 4 * x + 3] = 255;
            D3D11Backend.ForceOpaqueAlpha(pixels, stride, new(left, 1, left + w, 5));
            D3D11Backend.ForceOpaqueAlpha(pixels, stride, new(0, 5, w, 7));
            Assert.IsTrue(expected.AsSpan().SequenceEqual(pixels), $"Width {w}, padding {padding}");
        }
    }

    [TestMethod]
    [DataRow(12, 11, false, false)]
    [DataRow(13, 12, false, true)]
    [DataRow(13, 13, false, true)]
    [DataRow(13, 14, false, false)]
    [DataRow(13, 13, true, false)]
    public void CoalescingUsesDisjointAreaAndExactThresholds(int count, int gaps, bool ahead, bool merge)
    {
        var region = new Region16();
        for (int i = 0; i < count; i++)
        {
            int x = 16 * i + (i == count - 1 ? gaps : i);
            region.UnionRect(new(x, 0, x + 16, 1));
            region.UnionRect(new(x, 0, x + 16, 1));
        }
        Assert.AreEqual(count, region.Count);
        Assert.AreEqual(merge, D3D11Backend.UseUploadBounds(region, ahead));
    }

    [TestMethod, TestCategory("HardwareGpu")]
    public void XrgbRepairsOnlyUncertainAlphaIncludingCopiesBeforeDeferredUpload()
    {
        using var cpu = new FrameCompositor();
        using var gfx = new GfxSurfacePipeline(cpu, () => { }, _ => { }, softwareCodecs: new GfxSoftwareCodecProvider());
        using var direct = gfx.SubscribeDirectGpuFrames(() => { }, out _);
        Map(gfx);
        Assert.IsTrue(gfx.CreateSurface(2, 32, 24, GfxSurfacePixelFormat.Xrgb8888));
        var backend = Read<D3D11Backend>(gfx, "_backend");
        var store = Read<SurfaceStore>(gfx, "_store");
        var s = store.FindSurfaceLocked(1)!;
        var second = store.FindSurfaceLocked(2)!;
        var packet = CodecsConformance.Samples.NsPacket(1, false, [31, 32, 33, 34],
            new byte[4], new byte[4], [0, 1, 2, 3]);
        HvRdpRect rect = new(0, 0, 2, 2);
        gfx.StartFrame(0, 1);
        gfx.WireToSurfaceSoftwareCodec(1, RdpgfxCodecIds.NsCodec, GfxSurfacePixelFormat.Argb8888, rect, packet);
        Assert.IsTrue(s.CpuMirrorNeedsAlphaFix);
        gfx.SurfaceToSurface(1, 2, rect, [(0, 0)]);
        Assert.IsFalse(second.CpuMirrorNeedsAlphaFix);
        gfx.EndFrame(1, 10);
        Assert.IsFalse(s.CpuMirrorNeedsAlphaFix);
        uint[] expected = Enumerable.Repeat(0xFF000000u, 32 * 24).ToArray();
        expected[0] = 0xFF1F1F1F;
        expected[1] = 0xFF202020;
        expected[32] = 0xFF212121;
        expected[33] = 0xFF222222;
        CollectionAssert.AreEqual(expected, MirrorPipelineTests.Snapshot(backend, s));
        CollectionAssert.AreEqual(expected, MirrorPipelineTests.Snapshot(backend, second));
        gfx.StartFrame(0, 2);
        gfx.WireToSurfaceSoftwareCodec(1, RdpgfxCodecIds.NsCodec, GfxSurfacePixelFormat.Xrgb8888, rect, packet);
        Assert.IsFalse(s.CpuMirrorNeedsAlphaFix);
        gfx.EndFrame(2, 12);
        CollectionAssert.AreEqual(expected, MirrorPipelineTests.Snapshot(backend, s));
        Assert.AreEqual(0, backend.HardwareReadbackCount);
    }

    [TestMethod, TestCategory("HardwareGpu")]
    [DataRow(false, 2, 9)]
    [DataRow(true, 2, 9)]
    [DataRow(false, 3, 9)]
    public void BatchedUpdatesPreserveGpuOnlyGaps(bool gpuAhead, int step, int expectedRegions)
    {
        using var cpu = new FrameCompositor();
        using var gfx = new GfxSurfacePipeline(cpu, () => { }, _ => { });
        Assert.IsTrue(gfx.IsHardwareD3D11);
        using var sub = gfx.SubscribeDirectGpuFrames(() => { }, out _);
        Map(gfx);
        var s = Read<SurfaceStore>(gfx, "_store").FindSurfaceLocked(1)!;
        var backend = Read<D3D11Backend>(gfx, "_backend");
        gfx.StartFrame(0, 1);
        if (gpuAhead) gfx.SolidFill(1, 77, 23, 45, [new(0, 0, 32, 24)]);
        for (int i = 0; i < 9; i++)
        {
            int x = i * step + 1;
            gfx.WireToSurfaceUncompressed(1, GfxSurfacePixelFormat.Xrgb8888,
                new(x, 3, x + 1, 4), [(byte)(10 + i), 23, 45, 0]);
        }
        Assert.AreEqual(gpuAhead, s.GpuAheadValid);
        Assert.AreEqual(9, s.PendingUpload!.Count);
        gfx.EndFrame(1, 10);
        Assert.AreEqual(expectedRegions, Read<Region16>(backend, "_uploadRegion").Count);
        Assert.IsTrue(backend.ReadbackRectToCpuLocked(s, new(0, 0, 32, 24)));
        for (int y = 0; y < 24; y++)
        for (int x = 0; x < 32; x++)
        {
            bool written = y == 3 && x >= 1 && (x - 1) % step == 0 && (x - 1) / step < 9;
            int offset = y * s.CpuStride + x * 4;
            Assert.AreEqual((byte)(written ? 10 + (x - 1) / step : gpuAhead ? 77 : 0), s.CpuMirror![offset]);
            Assert.AreEqual((byte)255, s.CpuMirror[offset + 3]);
        }
    }

    [TestMethod]
    [DataRow(20, 12, 2, 1, 18, 10, true)]
    [DataRow(20, 12, 0, 0, 20, 6, false)]
    [DataRow(20, 12, 0, 0, 20, 7, true)]
    [DataRow(1600, 900, 0, 0, 1600, 860, true)]
    public void ExclusiveDeltaCopiesSmallerSideAndRestoresBothCursorPositions(
        int w, int h, int left, int top, int right, int bottom, bool swap)
    {
        using var cpu = new FrameCompositor(initialNativeCursorMode: false);
        var r = new HvRdpRect(left, top, right, bottom);
        int stride = w * 4;
        byte[] old = new byte[stride * h], delta = new byte[old.Length];
        new Random(43).NextBytes(old);
        new Random(95).NextBytes(delta);
        Assert.IsTrue(cpu.SetCursorShape([1, 2, 3, 255], 1, 1, 0, 0, out _));
        cpu.SetCursorPosition(w - 1, h - 1);
        Assert.IsTrue(cpu.SubmitFrame(old, w, h, stride, false));
        using (var initial = cpu.ProduceNextFrame())
        {
            Assert.IsNotNull(initial);
            Pixel(initial, w - 1, h - 1, 1, 2, 3);
        }
        var previous = Read<FrameBufferSlot>(cpu, "_front");
        var pending = Read<FrameBufferSlot>(cpu, "_pending");
        Assert.AreEqual(1, previous.RefCount);
        cpu.SetCursorPosition(4, 3);
        Assert.IsTrue(cpu.SubmitFrameRegions(delta, w, h, stride, false, [r], false, true));
        for (int y = top; y < bottom; y++)
            delta.AsSpan(stride * y + left * 4, r.Width * 4).CopyTo(old.AsSpan(stride * y + left * 4));
        for (int i = 3; i < old.Length; i += 4) old[i] = 255;
        using var updated = cpu.ProduceNextFrame();
        Assert.IsNotNull(updated);
        Assert.IsTrue(updated.IsRefinement);
        Assert.AreEqual(HvRdpFrameUpdateKind.Delta, updated.UpdateKind);
        Assert.AreSame(swap ? pending : previous, Read<FrameBufferSlot>(cpu, "_front"));
        Assert.AreSame(swap ? previous : pending, Read<FrameBufferSlot>(cpu, "_pending"));
        if (swap)
            Assert.AreEqual((0UL, 0, 0, 0, 0), (previous.ValidPixelSeq, previous.ValidWidth, previous.ValidHeight,
                previous.UnderlayWidth, previous.UnderlayHeight));
        byte[] withCursor = old.ToArray();
        new byte[] { 1, 2, 3, 255 }.CopyTo(withCursor, stride * 3 + 16);
        Assert.IsTrue(updated.Pixels.SequenceEqual(withCursor));
        cpu.NativeCursorMode = true;
        using var clean = cpu.ProduceNextFrame();
        Assert.IsNotNull(clean);
        Assert.IsTrue(clean.Pixels.SequenceEqual(old));
        Assert.IsTrue(updated.Pixels.SequenceEqual(withCursor));
    }
}
