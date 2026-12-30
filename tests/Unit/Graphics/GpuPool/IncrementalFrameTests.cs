using HvRDP.Codecs;
using HvRDP.Graphics;
using HvRDP.Memory;
using static HvRDP.Tests.GpuMemory.Inspect;

namespace HvRDP.Tests.GpuMemory;

[TestClass, DoNotParallelize]
public sealed class IncrementalFrameTests : TrackResources
{
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void OpaqueCopyHandlesUnalignedPaddedRowsAndRetainedDeltas(bool bottomUp)
    {
        using var compositor = new FrameCompositor();
        foreach (int w in new[] { 1, 3, 4, 5, 7, 8, 9, 15, 16, 17, 33, 65 })
        {
            int stride = w * 4 + 7;
            const int height = 5;
            byte[] storage = new byte[stride * height + 1];
            for (int i = 0; i < storage.Length; i++) storage[i] = (byte)(i * 37);
            var pixels = storage.AsSpan(1);
            Assert.IsTrue(compositor.SubmitFrame(pixels, w, height, stride, bottomUp));
            using var before = compositor.ProduceNextFrame();
            Assert.IsNotNull(before);
            var r = new HvRdpRect(w > 1 ? 1 : 0, 1, w, 4);
            byte[] changed = Enumerable.Repeat((byte)0x55, storage.Length).ToArray();
            Assert.IsTrue(compositor.SubmitFrameRegions(changed, w, height, stride, bottomUp, [r], false));
            using var after = compositor.ProduceNextFrame();
            Assert.IsNotNull(after);
            for (int y = 0; y < height; y++)
            for (int x = 0; x < w; x++)
            for (int c = 0; c < 4; c++)
            {
                int offset = y * before.Stride + 4 * x + c;
                byte original = c == 3 ? (byte)255 : pixels[(bottomUp ? height - 1 - y : y) * stride + 4 * x + c];
                Assert.AreEqual(original, before.Pixels[offset]);
                bool inside = r.Contains(new(x, y, x + 1, y + 1));
                Assert.AreEqual(inside && c != 3 ? (byte)0x55 : original, after.Pixels[offset]);
            }
        }
    }

    [TestMethod, TestCategory("HardwareGpu")]
    public unsafe void RotatingGpuTexturesRemainIdenticalAcrossDelayedReturnsAndResize()
    {
        using var rig = new TextureRig();
        var source = Read<GfxSurface>(rig, "_source");
        uint[] expected = Enumerable.Repeat(0xff112233u, 32 * 24).ToArray();
        using var held = rig.Next(1);
        using var slowReader = rig.Open(held);
        bool caughtUp = false;
        for (int version = 2; version <= 24; version++)
        {
            if (version == 12) slowReader.Dispose();
            if (version == 18) rig.Resize();
            int x = version * 7 % 31, y = version * 3 % 24;
            HvRdpRect r = new(x, y, x + 2, y + 1);
            uint color = 0xff002000u + (uint)version;
            expected[y * 32 + x] = expected[y * 32 + x + 1] = color;
            rig.Backend.Fill(source, color, [r]);
            Assert.IsTrue(rig.Pool.TryPublish(rig.Backend.Context, source.TexBgra, 32, 24, 0, 0,
                32, 24, (ulong)version, out _));
            using var frame = rig.Pool.TakeLatest();
            Assert.IsNotNull(frame);
            if (frame.Slot == held.Slot && version < 18) caughtUp = true;
            using var reader = rig.Open(frame);
            rig.VerifyPixels(reader, expected);
        }
        Assert.IsTrue(caughtUp);
    }

    [TestMethod, TestCategory("HardwareGpu")]
    public void OverlappingFailedBandCannotReplaceAnEarlierDeferredWrite()
    {
        using var cpu = new FrameCompositor();
        using var gfx = new GfxSurfacePipeline(cpu, () => { }, _ => { }, softwareCodecs: new GfxSoftwareCodecProvider());
        Assert.IsTrue(gfx.IsHardwareD3D11);
        Map(gfx);
        gfx.StartFrame(0, 1);
        gfx.WireToSurfaceUncompressed(1, GfxSurfacePixelFormat.Xrgb8888, new(0, 0, 1, 1), [17, 23, 45, 0]);
        var broken = ClearCodecResetTests.Band(0, 2);
        // First column is complete. The second declares more rows than remain.
        broken[46] = 7;
        gfx.WireToSurfaceSoftwareCodec(1, RdpgfxCodecIds.ClearCodec, GfxSurfacePixelFormat.Xrgb8888,
            new(0, 0, 2, 6), broken);
        Assert.IsTrue(Read<SurfaceStore>(gfx, "_store").FindSurfaceLocked(1)!.GpuAheadValid);
        gfx.EndFrame(1, 3);
        using var frame = cpu.ProduceNextFrame();
        Assert.IsNotNull(frame);
        Pixel(frame, 0, 0, 17);
    }

    [TestMethod, TestCategory("HardwareGpu")]
    public void CurrentSoftwareMirrorNeedsNoStagingForFullOrIncrementalDelivery()
    {
        using var cpu = new FrameCompositor();
        using var gfx = new GfxSurfacePipeline(cpu, () => { }, _ => { });
        Assert.IsTrue(gfx.IsHardwareD3D11);
        Map(gfx);
        var backend = Read<D3D11Backend>(gfx, "_backend");
        for (byte b = 1; b <= 3; b++)
        {
            gfx.StartFrame(0, b);
            gfx.WireToSurfaceUncompressed(1, GfxSurfacePixelFormat.Xrgb8888, new(b, 0, b + 1, 1), [b, 23, 45, 0]);
            gfx.EndFrame(b, b);
            using var frame = cpu.ProduceNextFrame();
            Assert.IsNotNull(frame);
            Pixel(frame, b, 0, b);
            Pixel(frame, 1, 0, 1);
            Assert.AreEqual((nint)0, PointerValue(backend, "_stagingTex"));
        }
    }

    [TestMethod, TestCategory("HardwareGpu")]
    public void DeferredUploadsRespectGapsCacheMovesReadbackAndFrameBoundaries()
    {
        using var cpu = new FrameCompositor();
        using var gfx = new GfxSurfacePipeline(cpu, () => { }, _ => { });
        Assert.IsTrue(gfx.IsHardwareD3D11);
        Map(gfx);
        var s = Read<SurfaceStore>(gfx, "_store").FindSurfaceLocked(1)!;
        var backend = Read<D3D11Backend>(gfx, "_backend");
        void Put(int x, byte b) => gfx.WireToSurfaceUncompressed(1, GfxSurfacePixelFormat.Xrgb8888,
            new(x, 2, x + 1, 3), [b, 23, 45, 0]);

        gfx.StartFrame(0, 1);
        gfx.SolidFill(1, 90, 23, 45, [new(0, 0, 32, 24)]);
        Put(1, 10);
        Put(2, 11);
        Put(8, 12);
        Assert.AreEqual(3, s.PendingUpload!.Count);
        Assert.IsTrue(gfx.SurfaceToCache(1, 5, 0, new(1, 2, 3, 3)));
        Assert.IsEmpty(s.PendingUpload);
        Assert.AreEqual(new HvRdpRect(1, 2, 9, 3), Read<Region16>(backend, "_uploadRegion").Extents);
        Put(1, 25);
        gfx.CacheToSurface(0, 1, [(1, 2)]);
        Put(9, 13);
        gfx.SurfaceToSurface(1, 1, new(9, 2, 10, 3), [(11, 2)]);
        Put(8, 1);
        gfx.SolidFill(1, 44, 23, 45, [new(8, 2, 9, 3)]);
        Put(15, 20);
        Assert.IsTrue(backend.ReadbackRectToCpuLocked(s, new(15, 2, 16, 3)));
        Assert.IsEmpty(s.PendingUpload);
        Put(16, 21);
        gfx.EndFrame(1, 10);
        Assert.IsEmpty(s.PendingUpload);
        using var frame = cpu.ProduceNextFrame();
        Assert.IsNotNull(frame);
        foreach (var (x, b) in new[] { (1, 10), (2, 11), (3, 90), (8, 44), (9, 13), (11, 13), (15, 20), (16, 21) })
            Pixel(frame, x, 2, b);
        Put(10, 3);
        Assert.IsEmpty(s.PendingUpload);
        Assert.AreEqual((byte)255, s.CpuMirror![2 * s.CpuStride + 43]);
    }

    [TestMethod, TestCategory("HardwareGpu")]
    public void EmptyFrameDoesNotRepublishButAnotherSubscriberReceivesCurrentOutput()
    {
        using var cpu = new FrameCompositor();
        using var gfx = new GfxSurfacePipeline(cpu, () => { }, _ => { });
        int notifications = 0;
        using var first = gfx.SubscribeGpuFrames(() => notifications++, out var reader);
        Map(gfx);
        Paint(gfx, 88);
        using var frame = reader.TakeLatest();
        Assert.IsNotNull(frame);
        gfx.StartFrame(0, 2);
        gfx.EndFrame(2, 20);
        Assert.AreEqual(1, notifications);
        Assert.IsNull(reader.TakeLatest());
        using var second = gfx.SubscribeGpuFrames(() => { }, out var next);
        using var replay = next.TakeLatest();
        Assert.IsNotNull(replay);
        Assert.AreEqual(frame.Sequence + 1, replay.Sequence);
    }
}
