using System.Runtime.InteropServices;
using HvRDP.Codecs;
using HvRDP.Graphics;
using HvRDP.Memory;
using static HvRDP.Graphics.D3D11ComInterop;
using static HvRDP.Graphics.GfxSurfacePixelFormat;
using static HvRDP.Tests.GpuMemory.Inspect;

namespace HvRDP.Tests.GpuMemory;

[TestClass, DoNotParallelize]
public sealed class MirrorPipelineTests : TrackResources
{
    private static readonly HvRdpRect Full = new(0, 0, 64, 64);

    private static object Slot(SurfaceStore store, int index) => Read<Array>(store, "_cache").GetValue(index)!;

    // Independent test-only readback. Do not flush the engine's uploads, alter
    // its mirrors, or include validation work in HardwareReadbackCount.
    internal static unsafe uint[] Snapshot(D3D11Backend backend, GfxSurface s)
    {
        var desc = new D3D11_TEXTURE2D_DESC
        {
            Width = (uint)s.Width, Height = (uint)s.Height, MipLevels = 1, ArraySize = 1,
            Format = DXGI_FORMAT_B8G8R8A8_UNORM, SampleDesc = new() { Count = 1 },
            Usage = D3D11_USAGE_STAGING, CPUAccessFlags = D3D11_CPU_ACCESS_READ
        };
        Assert.AreEqual(S_OK, Device_CreateTexture2D(backend.Device, desc, out var texture));
        try
        {
            Context_CopyResource(backend.Context, texture, s.TexBgra);
            Assert.AreEqual(S_OK, Context_Map(backend.Context, texture, 0, D3D11_MAP_READ, 0, out var map));
            try
            {
                var pixels = new uint[s.Width * s.Height];
                Assert.IsTrue(D3D11Backend.CanReadMappedRows(map, s.Width * 4, s.Height));
                for (int y = 0; y < s.Height; y++)
                    new ReadOnlySpan<uint>((byte*)map.pData + y * map.RowPitch, s.Width).CopyTo(pixels.AsSpan(y * s.Width));
                return pixels;
            }
            finally { Context_Unmap(backend.Context, texture, 0); }
        }
        finally { SafeRelease(ref texture); }
    }

    private static void Check(uint[] expected, ReadOnlySpan<uint> actual)
    {
        Assert.AreEqual(expected.Length, actual.Length);
        for (int i = 0; i < expected.Length; i++)
            if (expected[i] != actual[i])
                Assert.Fail($"Pixel {i} expected 0x{expected[i]:X8}, got 0x{actual[i]:X8}");
    }

    private static void Fill(uint[] pixels, HvRdpRect r, uint color)
    {
        for (int y = r.Top; y < r.Bottom; y++)
            pixels.AsSpan(y * 64 + r.Left, r.Width).Fill(color);
    }

    private static void Copy(uint[] source, HvRdpRect r, uint[] dest, params (int X, int Y)[] points)
    {
        var before = source.ToArray();
        foreach (var (dx, dy) in points)
            for (int y = 0; y < r.Height && y + dy < 64; y++)
                for (int x = 0; x < r.Width && x + dx < 64; x++)
                    dest[(dy + y) * 64 + dx + x] = before[(r.Top + y) * 64 + r.Left + x];
    }

    [TestMethod]
    public void SoftwareCompositionPreservesSnapshotsClippingAndAlpha() => Compose(hardware: false);

    [TestMethod, TestCategory("HardwareGpu")]
    public void SoftwareCodecsAndMirrorCommandsUseNoHardwareReadbacks() => Compose(hardware: true);

    private static void Compose(bool hardware)
    {
        using var cpu = new FrameCompositor();
        using var gfx = new GfxSurfacePipeline(cpu, () => { }, _ => { },
            softwareCodecs: new GfxSoftwareCodecProvider(), forceSoftwareRendering: !hardware);
        Assert.AreEqual(hardware, gfx.IsHardwareD3D11);
        using var subscription = gfx.SubscribeDirectGpuFrames(() => { }, out var reader);
        Map(gfx, 64, 64);
        Assert.IsTrue(gfx.CreateSurface(2, 64, 64, Argb8888));
        Assert.IsTrue(gfx.CreateSurface(3, 64, 64, Argb8888));
        var store = Read<SurfaceStore>(gfx, "_store");
        var backend = Read<D3D11Backend>(gfx, "_backend");
        var s = store.FindSurfaceLocked(1)!;
        var other = store.FindSurfaceLocked(2)!;
        var cached = store.FindSurfaceLocked(3)!;
        uint[] image = Enumerable.Range(0, 4096).Select(i => (uint)i * 1789).ToArray();
        uint[] expected = image.Select(c => c | 0xFF000000u).ToArray();
        uint[] cross = Enumerable.Repeat(0xFF000000u, 4096).ToArray();
        uint[] fromCache = cross.ToArray();

        gfx.StartFrame(0, 1);
        gfx.WireToSurfaceUncompressed(1, Xrgb8888, Full, MemoryMarshal.AsBytes(image.AsSpan()));
        gfx.SolidFill(1, 17, 34, 51, [new(-1, -1, 5, 4), new(63, 62, 80, 90)]);
        Fill(expected, new(0, 0, 5, 4), 0xFF332211);
        Fill(expected, new(63, 62, 64, 64), 0xFF332211);
        HvRdpRect move = new(1, 1, 12, 9);
        gfx.SurfaceToSurface(1, 1, move, [(3, 3), (25, 4)]);
        Copy(expected, move, expected, (3, 3), (25, 4));
        gfx.SurfaceToSurface(1, 1, move, [(0, 0)]);
        Copy(expected, move, expected, (0, 0));
        gfx.SurfaceToSurface(1, 1, move, [(40, 25)]);
        Copy(expected, move, expected, (40, 25));
        gfx.SurfaceToSurface(1, 2, move, [(-1, 4), (64, 0)]);
        if (hardware) Assert.IsNull(other.CpuMirror);
        gfx.SurfaceToSurface(1, 2, move, [(-1, 4), (7, 12), (58, 59)]);
        Copy(expected, move, cross, (7, 12), (58, 59));
        Assert.IsTrue(gfx.SurfaceToCache(1, 1, 0, move));
        var storage = Read<byte[]>(Slot(store, 0), "CpuPixels");
        Assert.AreEqual((nint)0, PointerValue(Slot(store, 0), "Texture"));
        Assert.IsTrue(gfx.SurfaceToCache(1, 2, 0, move));
        Assert.AreSame(storage, Read<byte[]>(Slot(store, 0), "CpuPixels"));
        uint[] saved = expected.ToArray();
        gfx.SolidFill(1, 90, 23, 45, [move]);
        Fill(expected, move, 0xFF2D175A);
        gfx.CacheToSurface(0, 3, [(0, -1), (0, 64)]);
        if (hardware) Assert.IsNull(cached.CpuMirror);
        gfx.CacheToSurface(0, 3, [(4, 4)]);
        Copy(saved, move, fromCache, (4, 4));
        gfx.CacheToSurface(0, 1, [(45, 49), (60, 60)]);
        Copy(saved, move, expected, (45, 49), (60, 60));

        if (hardware)
        {
            Assert.IsFalse(s.GpuAheadValid || other.GpuAheadValid || cached.GpuAheadValid);
            Assert.AreEqual((nint)0, PointerValue(s, "TexMoveScratch"));
            Assert.IsTrue(s.PendingUpload is { Count: 1 } && other.PendingUpload is { Count: > 0 } &&
                cached.PendingUpload is { Count: > 0 });
            Assert.IsFalse(backend.SurfaceLooksTransitionalBlackLocked(s));
            Assert.AreEqual((nint)0, PointerValue(backend, "_probeTex"));
            Assert.IsFalse(Snapshot(backend, s).AsSpan().ContainsAnyExcept(0xFF000000u));
        }
        gfx.WireToSurfaceSoftwareCodec(1, RdpgfxCodecIds.ClearCodec, Xrgb8888,
            new(3, 12, 6, 18), ClearCodecResetTests.Band(0, 3));
        for (int y = 0; y < 6; y++) Fill(expected, new(3, 12 + y, 6, 13 + y), 0xFF966432u + (uint)y);
        gfx.SurfaceToSurface(1, 1, new(3, 12, 6, 18), [(3, 13)]);
        Copy(expected, new(3, 12, 6, 18), expected, (3, 13));
        HvRdpRect clip = new(8, 32, 40, 54);
        var packet = ProgressiveTestEncoder.EncodeSimpleFrame(Enumerable.Repeat((byte)128, 16384).ToArray(), [clip], 1);
        gfx.WireToSurfaceSoftwareCodec(1, RdpgfxCodecIds.CaProgressive, Xrgb8888, Full, packet);
        Fill(expected, clip, 0xFF808080);
        gfx.EndFrame(1, 10);
        if (hardware)
        {
            Assert.IsTrue(reader.TryPeekLatest(out _));
            Assert.IsTrue(gfx.SyncGpuToCpuIfNeeded(11));
            Check(expected, Snapshot(backend, s));
            Check(cross, Snapshot(backend, other));
            Check(fromCache, Snapshot(backend, cached));
            Assert.AreEqual((nint)0, PointerValue(backend, "_stagingTex"));
        }
        Check(expected, MemoryMarshal.Cast<byte, uint>(s.CpuMirror));
        Check(cross, MemoryMarshal.Cast<byte, uint>(other.CpuMirror));
        Check(fromCache, MemoryMarshal.Cast<byte, uint>(cached.CpuMirror));
        using var frame = cpu.CaptureLatestFrame();
        Assert.IsNotNull(frame);
        Check(expected, MemoryMarshal.Cast<byte, uint>(frame.Pixels));
        Assert.AreEqual(0, backend.HardwareReadbackCount);
    }

    [TestMethod, TestCategory("HardwareGpu")]
    [DataRow(false)]
    [DataRow(true)]
    public void NativeVideoFillMoveAndCacheStayOnDevice(bool hevc)
    {
        using var cpu = new FrameCompositor();
        using var gfx = new GfxSurfacePipeline(cpu, () => { }, _ => { });
        Assert.IsTrue(hevc ? gfx.CanDecodeHevc : gfx.CanDecodeH264);
        using var sub = gfx.SubscribeDirectGpuFrames(() => { }, out var reader);
        Map(gfx, 64, 64);
        Assert.IsTrue(gfx.CreateSurface(2, 64, 64, Xrgb8888));
        var store = Read<SurfaceStore>(gfx, "_store");
        var backend = Read<D3D11Backend>(gfx, "_backend");
        var s = store.FindSurfaceLocked(1)!;
        var dst = store.FindSurfaceLocked(2)!;
        Paint(gfx, 23, 1, Full);
        Assert.IsTrue(reader.TryPeekLatest(out _));
        gfx.StartFrame(0, 1);
        Assert.IsTrue(reader.TryPeekLatest(out _));
        if (hevc) gfx.WireToSurfaceHevc420(1, [Full], NativeVideoTests.HevcBlue());
        else gfx.WireToSurfaceAvc420(1, [Full], D3D11AndRdpgfxPipelineTests.H264Idr1);
        Assert.IsFalse(reader.TryPeekLatest(out _));
        gfx.EndFrame(1, 2);
        Assert.IsTrue(reader.TryPeekLatest(out var video));
        Assert.IsNull(s.CpuMirror);
        // Preserve the actual decoder's conversion rounding for untouched pixels.
        uint[] expected = Snapshot(backend, s);
        Assert.IsTrue((expected[32 * 64 + 32] & 255) > 190);
        uint[] second = Enumerable.Repeat(0xFF000000u, 4096).ToArray();
        gfx.StartFrame(0, 2);
        gfx.SolidFill(1, 0x11, 0x22, 0x33, [new(3, 3, 10, 10)]);
        Assert.IsFalse(reader.TryPeekLatest(out _));
        Fill(expected, new(3, 3, 10, 10), 0xFF332211);
        HvRdpRect source = new(2, 2, 14, 14);
        gfx.SurfaceToSurface(1, 1, source, [(5, 5), (30, 10)]);
        Copy(expected, source, expected, (5, 5), (30, 10));
        gfx.SurfaceToSurface(1, 2, source, [(10, 10)]);
        Copy(expected, source, second, (10, 10));
        Assert.IsTrue(gfx.SurfaceToCache(1, 42, 0, source));
        Assert.IsNull(Read<byte[]?>(Slot(store, 0), "CpuPixels"));
        Assert.AreNotEqual((nint)0, PointerValue(Slot(store, 0), "Texture"));
        gfx.CacheToSurface(0, 2, [(0, 0), (59, 61)]);
        Copy(expected, source, second, (0, 0), (59, 61));
        gfx.CacheToSurface(0, 1, [(50, 50)]);
        Copy(expected, source, expected, (50, 50));
        gfx.EndFrame(2, 3);
        Assert.IsTrue(reader.TryPeekLatest(out var final));
        Assert.IsGreaterThan(video.Sequence, final.Sequence);
        Assert.IsNull(s.CpuMirror);
        Assert.IsNull(dst.CpuMirror);
        Assert.IsTrue(s.GpuAheadValid && dst.GpuAheadValid);
        Check(expected, Snapshot(backend, s));
        Check(second, Snapshot(backend, dst));
        Assert.AreEqual(0, backend.HardwareReadbackCount);
    }

    [TestMethod, TestCategory("HardwareGpu")]
    public void MixedCacheCopiesKeepAlphaAndSynchronizeOnlyOnTheNextSoftwareRead()
    {
        using var cpu = new FrameCompositor();
        using var gfx = new GfxSurfacePipeline(cpu, () => { }, _ => { }, softwareCodecs: new GfxSoftwareCodecProvider());
        Assert.IsTrue(gfx.IsHardwareD3D11);
        using var sub = gfx.SubscribeDirectGpuFrames(() => { }, out _);
        Map(gfx, 64, 64);
        Assert.IsTrue(gfx.CreateSurface(2, 4, 3, Argb8888));
        Assert.IsTrue(gfx.CreateSurface(3, 64, 64, Xrgb8888));
        Assert.IsTrue(gfx.CreateSurface(4, 4, 3, Argb8888));
        var store = Read<SurfaceStore>(gfx, "_store");
        var backend = Read<D3D11Backend>(gfx, "_backend");
        var dst = store.FindSurfaceLocked(1)!;
        var source = store.FindSurfaceLocked(2)!;
        var video = store.FindSurfaceLocked(3)!;
        var replay = store.FindSurfaceLocked(4)!;
        uint[] colors = Enumerable.Range(1, 12).Select(i => 0x01020304u * (uint)i).ToArray();
        uint[] videoExpected = Enumerable.Repeat(0xFF2D174Du, 4096).ToArray();
        uint[] expected = Enumerable.Repeat(0xFF000000u, 4096).ToArray();
        void Stamp(uint[] pixels, int dx, int dy)
        {
            for (int y = 0; y < 3 && dy + y < 64; y++)
                for (int x = 0; x < 4 && dx + x < 64; x++)
                    pixels[(dy + y) * 64 + dx + x] = colors[y * 4 + x] | 0xFF000000u;
        }

        gfx.StartFrame(0, 1);
        gfx.SolidFill(3, 77, 23, 45, [Full]);
        HvRdpRect patch = new(0, 0, 4, 3);
        Assert.IsTrue(gfx.SurfaceToCache(3, 1, 5, patch));
        gfx.WireToSurfaceUncompressed(2, Argb8888, patch, MemoryMarshal.AsBytes(colors.AsSpan()));
        Assert.IsTrue(gfx.SurfaceToCache(2, 2, 0, patch));
        Assert.IsNotNull(source.PendingUpload);
        Assert.IsNotEmpty(source.PendingUpload);

        // CPU cache to a GPU-only destination, including a clipped row stride.
        gfx.CacheToSurface(0, 3, [(61, 62), (5, 10)]);
        Stamp(videoExpected, 61, 62);
        Stamp(videoExpected, 5, 10);
        Assert.IsNull(video.CpuMirror);
        Assert.IsEmpty(source.PendingUpload);
        gfx.CacheToSurface(0, 4, [(0, 0)]);
        Check(colors, MemoryMarshal.Cast<byte, uint>(replay.CpuMirror));
        Assert.IsFalse(replay.GpuAheadValid);

        // A GPU cache paste must flush prior commands, then invalidate that region.
        gfx.SurfaceToSurface(2, 1, patch, [(0, 0)]);
        Stamp(expected, 0, 0);
        Assert.IsNotNull(dst.PendingUpload);
        Assert.IsNotEmpty(dst.PendingUpload);
        gfx.CacheToSurface(5, 1, [(14, 14)]);
        Fill(expected, new(14, 14, 18, 17), 0xFF2D174D);
        Assert.IsEmpty(dst.PendingUpload);
        Assert.IsTrue(dst.GpuAheadValid);
        gfx.CacheToSurface(0, 1, [(2, 12), (62, 63)]);
        Stamp(expected, 2, 12);
        Stamp(expected, 62, 63);
        gfx.SolidFill(1, 17, 34, 51, [new(31, 1, 35, 3)]);
        Fill(expected, new(31, 1, 35, 3), 0xFF332211);
        gfx.SurfaceToSurface(1, 1, new(2, 12, 6, 15), [(26, 20)]);
        Copy(expected, new(2, 12, 6, 15), expected, (26, 20));
        gfx.EndFrame(1, 2);
        Check(colors, MemoryMarshal.Cast<byte, uint>(Read<byte[]>(Slot(store, 0), "CpuPixels")));
        Check(colors, Snapshot(backend, replay));
        Check(videoExpected, Snapshot(backend, video));
        Check(expected, Snapshot(backend, dst));
        Assert.AreEqual(0, backend.HardwareReadbackCount);
        Assert.IsTrue(dst.GpuAheadValid);

        // One necessary synchronization recovers all GPU-only changes. Further
        // software commands must not repeat the synchronization.
        gfx.StartFrame(0, 2);
        HvRdpRect clip = new(45, 7, 60, 23);
        var packet = ProgressiveTestEncoder.EncodeSimpleFrame(Enumerable.Repeat((byte)128, 16384).ToArray(), [clip], 2);
        gfx.WireToSurfaceSoftwareCodec(1, RdpgfxCodecIds.CaProgressive, Xrgb8888, Full, packet);
        Fill(expected, clip, 0xFF808080);
        Assert.AreEqual(1, backend.HardwareReadbackCount);
        Assert.IsFalse(dst.GpuAheadValid);
        gfx.SurfaceToSurface(1, 1, new(2, 12, 6, 15), [(32, 32)]);
        Copy(expected, new(2, 12, 6, 15), expected, (32, 32));
        gfx.EndFrame(2, 3);
        Check(expected, Snapshot(backend, dst));
        Check(expected, MemoryMarshal.Cast<byte, uint>(dst.CpuMirror));
        Assert.AreEqual(1, backend.HardwareReadbackCount);
    }

    [TestMethod, TestCategory("HardwareGpu")]
    public void SmallCacheChargesEachSlotOnceAcrossStorageChangesAndEviction()
    {
        using var cpu = new FrameCompositor();
        using var gfx = new GfxSurfacePipeline(cpu, () => { }, _ => { });
        Assert.IsTrue(gfx.IsHardwareD3D11);
        var store = Read<SurfaceStore>(gfx, "_store");
        var backend = Read<D3D11Backend>(gfx, "_backend");
        store.SmallCache = true;
        Assert.IsTrue(gfx.CreateSurface(1, 1024, 1024, Xrgb8888));
        Assert.IsTrue(gfx.CreateSurface(2, 1024, 1024, Xrgb8888));
        Assert.IsTrue(gfx.CreateSurface(3, 1, 1, Xrgb8888));
        HvRdpRect whole = new(0, 0, 1024, 1024), pixel = new(0, 0, 1, 1);
        gfx.WireToSurfaceUncompressed(1, Xrgb8888, pixel, [9, 8, 7, 0]);
        gfx.SolidFill(2, 1, 2, 3, [whole]);
        for (ushort i = 0; i < 4; i++)
            Assert.IsTrue(gfx.SurfaceToCache((ushort)(1 + i % 2), i, i, whole));

        const long limit = 16L * 1024 * 1024;
        Assert.AreEqual(limit, Read<long>(store, "_cacheBytes"));
        Assert.IsFalse(gfx.SurfaceToCache(1, 90, 4, pixel));
        Assert.IsFalse(gfx.SurfaceToCache(2, 90, 4, pixel));
        Assert.IsTrue(gfx.SurfaceToCache(2, 11, 0, whole));
        Assert.AreEqual(limit, Read<long>(store, "_cacheBytes"));
        Assert.IsNull(Read<byte[]?>(Slot(store, 0), "CpuPixels"));
        Assert.AreNotEqual((nint)0, PointerValue(Slot(store, 0), "Texture"));
        gfx.CacheToSurface(0, 3, [(0, 0)]);
        var target = store.FindSurfaceLocked(3)!;
        Check([0xFF030201], Snapshot(backend, target));
        Assert.IsTrue(gfx.SurfaceToCache(1, 12, 0, whole));
        Assert.AreEqual(limit, Read<long>(store, "_cacheBytes"));
        Assert.IsNotNull(Read<byte[]?>(Slot(store, 0), "CpuPixels"));
        Assert.AreEqual((nint)0, PointerValue(Slot(store, 0), "Texture"));
        gfx.CacheToSurface(0, 3, [(0, 0)]);
        Check([0xFF070809], Snapshot(backend, target));
        gfx.EvictCacheEntry(0);
        gfx.EvictCacheEntry(0);
        Assert.AreEqual(limit * 3 / 4, Read<long>(store, "_cacheBytes"));
        Assert.IsTrue(gfx.SurfaceToCache(2, 13, 4, whole));
        for (ushort i = 1; i <= 4; i++) gfx.EvictCacheEntry(i);
        Assert.AreEqual(0L, Read<long>(store, "_cacheBytes"));
        Assert.AreEqual(0, backend.HardwareReadbackCount);
    }

    [TestMethod, TestCategory("HardwareGpu")]
    public void ResizeGateSamplesTheCurrentMirrorEvenBeforeUpload()
    {
        using var cpu = new FrameCompositor();
        using var gfx = new GfxSurfacePipeline(cpu, () => { }, _ => { });
        Assert.IsTrue(gfx.IsHardwareD3D11);
        using var sub = gfx.SubscribeDirectGpuFrames(() => { }, out var reader);
        var backend = Read<D3D11Backend>(gfx, "_backend");
        Map(gfx);
        Paint(gfx, 55);
        Map(gfx, 64, 64, 20);
        gfx.StartFrame(0, 2);
        gfx.WireToSurfaceUncompressed(1, Xrgb8888, Full, new byte[16384]);
        gfx.EndFrame(2, 25);
        Assert.IsTrue(gfx.IsResizeDeferredPending);
        Assert.IsFalse(reader.TryPeekLatest(out _));
        gfx.StartFrame(0, 3);
        gfx.SolidFill(1, 6, 0, 0, [Full]);
        var s = Read<SurfaceStore>(gfx, "_store").FindSurfaceLocked(1)!;
        Assert.IsFalse(backend.SurfaceLooksTransitionalBlackLocked(s));
        Assert.IsTrue(s.PendingUpload is { Count: 1 });
        gfx.EndFrame(3, 30);
        Assert.IsFalse(gfx.IsResizeGateActive);
        Assert.IsTrue(reader.TryPeekLatest(out _));
        Assert.AreEqual((nint)0, PointerValue(backend, "_probeTex"));
        Assert.AreEqual(0, backend.HardwareReadbackCount);
        Assert.IsFalse(Snapshot(backend, s).AsSpan().ContainsAnyExcept(0xFF000006u));
    }

    [TestMethod]
    public void WarmSelfAndCrossSurfaceMovesAndCacheHitsDoNotAllocate()
    {
        using var cpu = new FrameCompositor();
        using var gfx = new GfxSurfacePipeline(cpu, () => { }, _ => { }, forceSoftwareRendering: true);
        Assert.IsTrue(gfx.CreateSurface(1, 64, 64, Xrgb8888));
        Assert.IsTrue(gfx.CreateSurface(2, 64, 64, Argb8888));
        gfx.SolidFill(1, 20, 40, 60, [Full]);
        HvRdpRect r = new(0, 0, 16, 16);
        void Moves()
        {
            gfx.SurfaceToSurface(1, 1, r, [(32, 32)]);
            gfx.SurfaceToSurface(1, 1, r, [(1, 1), (32, 0)]);
            gfx.SurfaceToSurface(1, 2, r, [(0, 0)]);
            gfx.SurfaceToCache(1, 1, 1, r);
            gfx.CacheToSurface(1, 2, [(16, 16)]);
        }
        for (int i = 0; i < 8; i++) Moves();
        long start = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 64; i++) Moves();
        long allocated = GC.GetAllocatedBytesForCurrentThread() - start;
        Assert.AreEqual(0L, allocated);
        var surface = Read<SurfaceStore>(gfx, "_store").FindSurfaceLocked(2)!;
        Assert.AreEqual(0xFF3C2814u, MemoryMarshal.Cast<byte, uint>(surface.CpuMirror)[16 * 64 + 16]);
    }
}
