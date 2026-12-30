using HvRDP.Graphics;
using HvRDP.Memory;
using static HvRDP.Graphics.D3D11ComInterop;
using static HvRDP.Tests.GpuMemory.Inspect;

namespace HvRDP.Tests.GpuMemory;

[TestClass, DoNotParallelize]
public sealed partial class DirectGpuTests : TrackResources
{
    private const int Removed = unchecked((int)0x887A0005);

    private static unsafe GfxSurface Texture(HvRdpDirectGpuDeviceLease lease,
        int w = 32, int h = 24, uint format = DXGI_FORMAT_B8G8R8A8_UNORM, uint slices = 1)
    {
        var s = new GfxSurface { Width = w, Height = h, CpuStride = w * 4, CpuMirror = new byte[w * h * 4] };
        D3D11_TEXTURE2D_DESC desc = new()
        {
            Width = (uint)w, Height = (uint)h, MipLevels = 1, ArraySize = slices, Format = format,
            SampleDesc = new() { Count = 1 }, Usage = D3D11_USAGE_DEFAULT, BindFlags = D3D11_BIND_RENDER_TARGET
        };
        Assert.AreEqual(S_OK, Device_CreateTexture2D((void*)lease.D3D11Device, desc, out s.TexBgra));
        return s;
    }

    private static unsafe void CheckProtection(HvRdpDirectGpuDeviceLease lease)
    {
        Assert.AreEqual(S_OK, QueryInterface((void*)lease.D3D11Device, IID_ID3D10Multithread, out var mt));
        try { Assert.IsTrue(Multithread_GetProtected(mt)); }
        finally { SafeRelease(ref mt); }
    }

    [TestMethod]
    public async Task SoftwareReaderIsInertAndRejectsNullCallback()
    {
        await using var session = Session(software: true);
        Assert.ThrowsExactly<ArgumentNullException>(() => session.SubscribeDirectGpuFrames(null!, out _));
        using var subscription = session.SubscribeDirectGpuFrames(() => Assert.Fail(), out var reader);
        Assert.IsNull(reader.AcquireDevice());
        Assert.IsFalse(reader.TryPeekLatest(out _));
        Assert.IsFalse(reader.TryCopyLatestTo(0, 0, out _));
        Assert.AreEqual(0UL, reader.RequestCpu());
        reader.Dispose();
    }

    [TestMethod, TestCategory("HardwareGpu")]
    public async Task SessionUsesLeasedDeviceWithoutSharedSlotsAndCaptureDoesNotConsume()
    {
        var session = Session();
        GfxSurfacePipeline? gfx = null;
        try
        {
            int signals = 0;
            bool underLock = false;
            using var subscription = session.SubscribeDirectGpuFrames(() =>
            {
                signals++;
                underLock |= Monitor.IsEntered(Read<object>(session.Runtime.Graphics.Current!, "_lock"));
            }, out var reader);
            gfx = session.Runtime.Graphics.Current!;
            Set(session.Runtime, "_connected", 1);
            Assert.IsFalse(reader.TryPeekLatest(out _));
            using var lease = reader.AcquireDevice();
            Assert.IsNotNull(lease);
            CheckProtection(lease);
            var backend = Read<D3D11Backend>(gfx, "_backend");
            Assert.AreEqual(PointerValue(backend, "_dev"), lease.D3D11Device);
            Assert.AreEqual(PointerValue(backend, "_ctx"), lease.D3D11Context);
            Assert.AreNotEqual((nint)0, lease.D3D11Context);
            Assert.AreEqual(gfx.AdapterLuid, lease.AdapterLuid);
            Assert.AreEqual(gfx.DeviceGeneration, lease.DeviceGeneration);
            using var target = Texture(lease);
            var destination = PointerValue(target, "TexBgra");
            Map(gfx);
            var pixels = new byte[32 * 24 * 4];
            new Random(443).NextBytes(pixels);
            await session.Runtime.Graphics.GetWorker().InvokeAsync(() =>
            {
                gfx.StartFrame(0, 1);
                gfx.WireToSurfaceUncompressed(1, GfxSurfacePixelFormat.Xrgb8888, new(0, 0, 32, 24), pixels);
                return gfx.EndFrame(1, 12);
            });
            for (int i = 3; i < pixels.Length; i += 4) pixels[i] = 255;
            Assert.AreEqual(1, signals);
            Assert.IsFalse(underLock);
            Assert.IsTrue(reader.TryPeekLatest(out var first));
            Assert.AreEqual((32, 24, 1L, false), (first.Width, first.Height, first.Sequence, first.IsRefinement));
            Assert.AreEqual(lease.AdapterLuid, first.AdapterLuid);
            Assert.AreEqual(lease.DeviceGeneration, first.DeviceGeneration);
            Assert.AreEqual(0, SharedTexturePool.LiveSlots);
            using (var capture = session.CaptureFrame())
            {
                Assert.IsNotNull(capture);
                Assert.IsTrue(capture.Pixels.SequenceEqual(pixels));
            }
            Assert.IsTrue(reader.TryCopyLatestTo(destination, first.DeviceGeneration, out var copied));
            Assert.AreEqual(first, copied);
            Assert.IsFalse(reader.TryPeekLatest(out _));
            Assert.IsFalse(reader.TryCopyLatestTo(destination, first.DeviceGeneration, out _));
            Assert.IsTrue(backend.ReadbackRectToCpuLocked(target, new(0, 0, 32, 24)));
            Assert.IsTrue(pixels.AsSpan().SequenceEqual(target.CpuMirror));
            Paint(gfx, 99);
            Assert.IsTrue(reader.TryPeekLatest(out var second));
            Assert.AreEqual(first.Sequence + 1, second.Sequence);
            Assert.IsGreaterThan(second.Epoch, reader.RequestCpu());
            Assert.IsFalse(reader.TryPeekLatest(out _));
            using (var capture = session.CaptureFrame())
            {
                Assert.IsNotNull(capture);
                Pixel(capture, 31, 23, 99);
            }
            Paint(gfx, 101);
            Assert.AreEqual(2, signals);
            using var cpu = session.CaptureFrame();
            Assert.IsNotNull(cpu);
            Pixel(cpu, 0, 0, 101);
            reader.Dispose();
            Assert.IsNull(reader.AcquireDevice());
            Assert.AreEqual(0UL, reader.RequestCpu());
            Assert.AreEqual(0, SharedTexturePool.LiveSlots);
        }
        finally
        {
            await session.DisposeAsync();
        }
        Assert.AreEqual(0u, gfx.DeviceRefsAfterRelease);
    }

    [TestMethod, TestCategory("HardwareGpu")]
    public unsafe void BadDestinationOrStaleGenerationKeepsLatestPending()
    {
        using var cpu = new FrameCompositor();
        using var gfx = new GfxSurfacePipeline(cpu, () => { }, _ => { });
        using var sub = gfx.SubscribeDirectGpuFrames(() => { }, out var reader);
        using var lease = reader.AcquireDevice();
        Assert.IsNotNull(lease);
        Map(gfx);
        Paint(gfx, 1);
        Assert.IsTrue(reader.TryPeekLatest(out var info));
        using var smaller = Texture(lease, w: 31);
        using var taller = Texture(lease, h: 25);
        using var wrongFormat = Texture(lease, format: DXGI_FORMAT_R8_UNORM);
        using var array = Texture(lease, slices: 2);
        using var valid = Texture(lease);
        using var other = new GfxSurfacePipeline(cpu, () => { }, _ => { });
        using var another = other.SubscribeDirectGpuFrames(() => { }, out var otherReader);
        using var foreignLease = otherReader.AcquireDevice();
        Assert.IsNotNull(foreignLease);
        using var foreign = Texture(foreignLease);
        var source = Read<SurfaceStore>(gfx, "_store").FindSurfaceLocked(1)!;
        foreach (var target in new[] { smaller, taller, wrongFormat, array, source, foreign })
            Assert.IsFalse(reader.TryCopyLatestTo((nint)target.TexBgra, info.DeviceGeneration, out _));
        Assert.IsFalse(reader.TryCopyLatestTo(0, info.DeviceGeneration, out _));
        Assert.IsFalse(reader.TryCopyLatestTo(lease.D3D11Device, info.DeviceGeneration, out _));
        Assert.IsFalse(reader.TryCopyLatestTo((nint)valid.TexBgra, info.DeviceGeneration + 1, out _));
        Assert.IsTrue(reader.TryPeekLatest(out var retry));
        Assert.AreEqual(info, retry);
        Assert.IsTrue(reader.TryCopyLatestTo((nint)valid.TexBgra, info.DeviceGeneration, out _));
        Assert.AreEqual(S_OK, gfx.DeviceStatus);
    }

    [TestMethod, TestCategory("HardwareGpu")]
    public unsafe void RebuildSignalsOutsideLockAndOldLeaseRemainsValidUntilReleased()
    {
        using var cpu = new FrameCompositor();
        using var gfx = new GfxSurfacePipeline(cpu, () => { }, _ => { });
        bool held = false;
        int calls = 0;
        using var subscription = gfx.SubscribeDirectGpuFrames(() =>
        {
            held |= Monitor.IsEntered(Read<object>(gfx, "_lock"));
            calls++;
        }, out var reader);
        using var old = reader.AcquireDevice();
        Assert.IsNotNull(old);
        using var stale = Texture(old);
        Map(gfx);
        Paint(gfx, 11);
        Assert.IsTrue(reader.TryPeekLatest(out var first));
        Assert.IsTrue(gfx.RecoverDevice(Removed));
        Assert.AreEqual(2, calls);
        Assert.IsFalse(held);
        Assert.IsFalse(reader.TryPeekLatest(out _));
        CheckProtection(old);
        using var current = reader.AcquireDevice();
        Assert.IsNotNull(current);
        CheckProtection(current);
        Assert.AreEqual(first.DeviceGeneration + 1, current.DeviceGeneration);
        Assert.AreNotEqual(old.D3D11Device, current.D3D11Device);
        Map(gfx);
        Paint(gfx, 12);
        Assert.AreEqual(3, calls);
        Assert.IsTrue(reader.TryPeekLatest(out var next));
        Assert.IsGreaterThan(first.Epoch, next.Epoch);
        Assert.IsGreaterThan(first.Sequence, next.Sequence);
        Assert.IsFalse(reader.TryCopyLatestTo((nint)stale.TexBgra, old.DeviceGeneration, out _));
        Assert.IsFalse(reader.TryCopyLatestTo((nint)stale.TexBgra, current.DeviceGeneration, out _));
        using (var fresh = Texture(current))
            Assert.IsTrue(reader.TryCopyLatestTo((nint)fresh.TexBgra, current.DeviceGeneration, out _));
        Parallel.For(0, 16, _ => current.Dispose());
        Assert.AreEqual((nint)0, current.D3D11Device);
        Assert.AreEqual((nint)0, current.D3D11Context);
        Assert.IsTrue(gfx.RecoverDevice(Removed));
        Assert.AreEqual(0u, gfx.DeviceRefsAfterRelease);
        Assert.IsTrue(gfx.RecoverDevice(Removed));
        Assert.IsNull(reader.AcquireDevice());
        using var late = gfx.SubscribeDirectGpuFrames(() => { }, out var lateReader);
        Assert.IsNull(lateReader.AcquireDevice());
        Map(gfx);
        Paint(gfx, 77);
        using var cpuFrame = cpu.CaptureLatestFrame();
        Assert.IsNotNull(cpuFrame);
        Pixel(cpuFrame, 0, 0, 77);
        gfx.Dispose();
        Assert.AreEqual(0u, gfx.DeviceRefsAfterRelease);
        Assert.AreEqual(0, SharedTexturePool.LiveSlots);
        Assert.AreEqual(0UL, reader.RequestCpu());
        Assert.IsNull(reader.AcquireDevice());
    }

    [TestMethod, TestCategory("HardwareGpu")]
    public unsafe void DirectReadersConsumeIndependentlyAlongsideSharedSubscriber()
    {
        using var cpu = new FrameCompositor();
        using var gfx = new GfxSurfacePipeline(cpu, () => { }, _ => { });
        using var shared = gfx.SubscribeGpuFrames(() => { }, out var legacy);
        using var one = gfx.SubscribeDirectGpuFrames(() => { }, out var a);
        using var device = a.AcquireDevice();
        Assert.IsNotNull(device);
        using var target = Texture(device);
        Map(gfx);
        Paint(gfx, 1);
        using var slot = legacy.TakeLatest();
        Assert.IsNotNull(slot);
        Assert.AreEqual(4, SharedTexturePool.LiveSlots);
        using var two = gfx.SubscribeDirectGpuFrames(() => { }, out var b);
        Assert.IsTrue(a.TryCopyLatestTo((nint)target.TexBgra, device.DeviceGeneration, out var first));
        Assert.AreEqual(slot.Sequence, first.Sequence);
        Assert.IsTrue(b.TryPeekLatest(out var replay));
        Assert.AreEqual(first, replay);
        Assert.IsNull(legacy.TakeLatest());
        shared.Dispose();
        Assert.AreEqual(0, SharedTexturePool.LiveSlots);
        gfx.StartFrame(0, 2);
        gfx.SolidFill(1, 33, 23, 45, [new(0, 0, 32, 24)]);
        Assert.IsFalse(b.TryCopyLatestTo((nint)target.TexBgra, device.DeviceGeneration, out _));
        Set(gfx, "_frameHasNewContent", false);
        Set(gfx, "_frameHasProgressiveUpgrade", true);
        gfx.EndFrame(2, 12);
        Assert.IsTrue(a.TryCopyLatestTo((nint)target.TexBgra, device.DeviceGeneration, out var refined));
        Assert.IsTrue(refined.IsRefinement);
        Assert.IsTrue(b.TryCopyLatestTo((nint)target.TexBgra, device.DeviceGeneration, out var combined));
        Assert.AreEqual(refined.Sequence, combined.Sequence);
        Assert.IsFalse(combined.IsRefinement);
        Assert.AreEqual(0, SharedTexturePool.LiveSlots);
        one.Dispose();
        Assert.IsNull(a.AcquireDevice());
        Assert.IsGreaterThan(combined.Epoch, b.RequestCpu());
        using var cpuFrame = cpu.CaptureLatestFrame();
        Assert.IsNotNull(cpuFrame);
        Pixel(cpuFrame, 0, 0, 33);
    }

    [TestMethod, TestCategory("HardwareGpu")]
    public void MidFrameCaptureAndFallbackDoNotReadHalfDecodedOutput()
    {
        using var cpu = new FrameCompositor();
        using var gfx = new GfxSurfacePipeline(cpu, () => { }, _ => { });
        using var sub = gfx.SubscribeDirectGpuFrames(() => { }, out var reader);
        Map(gfx);
        Paint(gfx, 7);
        Assert.IsTrue(gfx.SyncGpuToCpuIfNeeded(11));
        Paint(gfx, 9, 12);
        gfx.StartFrame(0, 3);
        gfx.SolidFill(1, 21, 23, 45, [new(0, 0, 16, 24)]);
        Assert.IsFalse(gfx.SyncGpuToCpuIfNeeded(13));
        Assert.IsGreaterThan(0UL, reader.RequestCpu());
        using var previous = cpu.CaptureLatestFrame();
        Assert.IsNotNull(previous);
        Pixel(previous, 0, 0, 7);
        gfx.SolidFill(1, 22, 23, 45, [new(16, 0, 32, 24)]);
        gfx.EndFrame(3, 14);
        using var output = cpu.CaptureLatestFrame();
        Assert.IsNotNull(output);
        Pixel(output, 0, 0, 21);
        Pixel(output, 31, 23, 22);
        Assert.IsFalse(reader.TryPeekLatest(out _));
        Assert.AreEqual(0, SharedTexturePool.LiveSlots);
    }

    [TestMethod, TestCategory("HardwareGpu")]
    public unsafe void ScaledCanvasRespectsResizeAndRejectsPartialFrames()
    {
        using var cpu = new FrameCompositor();
        using var gfx = new GfxSurfacePipeline(cpu, () => { }, _ => { });
        Map(gfx);
        gfx.StartFrame(0, 1);
        gfx.SolidFill(1, 39, 23, 45, [new(0, 0, 32, 24)]);
        int calls = 0;
        using var sub = gfx.SubscribeDirectGpuFrames(() => calls++, out var reader);
        Assert.AreEqual(0, calls);
        gfx.EndFrame(1, 15);
        Assert.IsTrue(reader.TryPeekLatest(out var first));
        gfx.StartFrame(0, 2);
        Assert.IsTrue(reader.TryPeekLatest(out var unchanged));
        Assert.AreEqual(first, unchanged);
        gfx.EndFrame(2, 18);
        Assert.AreEqual(1, calls);
        Assert.IsTrue(reader.TryPeekLatest(out var still));
        Assert.AreEqual(first, still);
        Assert.IsTrue(gfx.ResetGraphics(16, 12, 20));
        Assert.IsFalse(reader.TryPeekLatest(out _));
        Assert.IsTrue(gfx.CreateSurface(1, 32, 24, GfxSurfacePixelFormat.Xrgb8888));
        gfx.MapSurfaceToScaledOutput(1, 0, 0, 16, 12, 21);
        Paint(gfx, 51, 23);
        using var device = reader.AcquireDevice();
        Assert.IsNotNull(device);
        using var target = Texture(device, 16, 12);
        Assert.IsTrue(reader.TryCopyLatestTo((nint)target.TexBgra, device.DeviceGeneration, out var latest));
        Assert.AreEqual((16, 12), (latest.Width, latest.Height));
        Assert.IsGreaterThan(first.Epoch, latest.Epoch);
        var backend = Read<D3D11Backend>(gfx, "_backend");
        Assert.IsTrue(backend.ReadbackRectToCpuLocked(target, new(0, 0, 16, 12)));
        ReadOnlySpan<byte> expected = [51, 23, 45, 255];
        for (int i = 0; i < target.CpuMirror!.Length; i += 4)
            Assert.IsTrue(target.CpuMirror.AsSpan(i, 4).SequenceEqual(expected));
    }
}
