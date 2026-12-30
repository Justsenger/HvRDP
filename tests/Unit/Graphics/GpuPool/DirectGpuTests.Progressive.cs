using HvRDP.Codecs;
using HvRDP.Graphics;
using HvRDP.Memory;
using HvRDP.Tests.CodecsConformance;
using static HvRDP.Graphics.GfxSurfacePixelFormat;
using static HvRDP.Tests.GpuMemory.Inspect;

namespace HvRDP.Tests.GpuMemory;

public sealed partial class DirectGpuTests
{
    [TestMethod, TestCategory("HardwareGpu")]
    public async Task DirectCopyDuringParallelDecodeSeesOnlyPreviousSequenceAndNeverFlushesPendingDamage()
    {
        using var cpu = new FrameCompositor();
        using var provider = new GfxSoftwareCodecProvider();
        using var gfx = new GfxSurfacePipeline(cpu, () => { }, _ => { }, softwareCodecs: provider);
        using var sub = gfx.SubscribeDirectGpuFrames(() => { }, out var reader);
        using var lease = reader.AcquireDevice();
        Assert.IsNotNull(lease);
        using var target = Texture(lease, 256, 128);
        nint destination = PointerValue(target, "TexBgra");
        Map(gfx, 256, 128);
        var s = Read<SurfaceStore>(gfx, "_store").FindSurfaceLocked(1)!;
        var backend = Read<D3D11Backend>(gfx, "_backend");
        var decoder = provider.Progressive;
        HvRdpRect full = new(0, 0, 256, 128);
        gfx.StartFrame(0, 1);
        gfx.WireToSurfaceSoftwareCodec(1, RdpgfxCodecIds.CaProgressive, Xrgb8888,
            full, ProgressivePassTests.Grid(120));
        gfx.EndFrame(1, 10);
        Assert.IsTrue(decoder.UsedParallelWorkers);
        var workerGate = Read<object>(Read<object>(decoder, "_workers"), "_sync");
        var decoderGate = Read<object>(decoder, "_gate");
        var pipelineGate = Read<object>(gfx, "_lock");

        for (uint frame = 2; frame <= 25; frame++)
        {
            uint[] expected = MirrorPipelineTests.Snapshot(backend, s);
            Assert.IsTrue(reader.TryPeekLatest(out var prior));
            gfx.StartFrame(0, frame);
            gfx.WireToSurfaceUncompressed(1, Argb8888, new(0, 0, 1, 1), [5, 3, 1, 0]);
            Assert.IsFalse(s.CpuMirrorNeedsAlphaFix);
            Assert.AreEqual((byte)255, s.CpuMirror![3]);
            var next = ProgressivePassTests.Grid(120 + (int)frame);
            Task decode;
            // Stop the real receive-side transaction at worker dispatch. No timing
            // assumptions about how quickly eight tiles decode on this machine.
            lock (workerGate)
            {
                decode = Task.Run(() => gfx.WireToSurfaceSoftwareCodec(1,
                    RdpgfxCodecIds.CaProgressiveV2, Xrgb8888, full, next));
                Assert.IsTrue(SpinWait.SpinUntil(() =>
                {
                    if (!Monitor.TryEnter(decoderGate)) return true;
                    Monitor.Exit(decoderGate);
                    return false;
                }, TimeSpan.FromSeconds(5)));
                Assert.IsTrue(Monitor.TryEnter(pipelineGate, TimeSpan.FromSeconds(2)));
                Monitor.Exit(pipelineGate);
                Assert.IsTrue(reader.TryPeekLatest(out var mid));
                Assert.AreEqual(prior, mid);
                Assert.IsTrue(reader.TryCopyLatestTo(destination, lease.DeviceGeneration, out var copied));
                Assert.AreEqual(prior, copied);
                Assert.IsNotEmpty(s.PendingUpload!);
                Assert.IsFalse(gfx.SyncGpuToCpuIfNeeded(frame));
                CollectionAssert.AreEqual(expected, MirrorPipelineTests.Snapshot(backend, target));
            }
            await decode.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.IsNotEmpty(s.PendingUpload!);
            Assert.IsFalse(s.CpuMirrorNeedsAlphaFix);
            gfx.EndFrame(frame, 10 + frame);
            Assert.IsTrue(reader.TryPeekLatest(out var published));
            Assert.IsGreaterThan(prior.Sequence, published.Sequence);
            var pixels = MirrorPipelineTests.Snapshot(backend, s);
            for (int i = 0; i < pixels.Length; i++)
            {
                uint gray = 120 + frame + (uint)(i % 256 / 64 + i / (64 * 256) * 4);
                if (pixels[i] != (0xFF000000u | gray * 0x010101u)) Assert.Fail($"Frame {frame}, pixel {i}");
            }
        }
        Assert.AreEqual(0, backend.HardwareReadbackCount);
        Assert.AreEqual(0, SharedTexturePool.LiveSlots);
    }

    [TestMethod, TestCategory("HardwareGpu")]
    public void OnlyWritesToPublishedTextureBlockDirectRead()
    {
        using var cpu = new FrameCompositor();
        using var gfx = new GfxSurfacePipeline(cpu, () => { }, _ => { });
        using var sub = gfx.SubscribeDirectGpuFrames(() => { }, out var reader);
        Map(gfx);
        Assert.IsTrue(gfx.CreateSurface(2, 32, 24, Xrgb8888));
        HvRdpRect all = new(0, 0, 32, 24);
        Paint(gfx, 1);
        gfx.StartFrame(0, 2);
        gfx.SolidFill(2, 31, 71, 99, [all]);
        Assert.IsTrue(gfx.SurfaceToCache(2, 1, 1, all));
        Assert.IsTrue(reader.TryPeekLatest(out _));
        gfx.SurfaceToSurface(2, 1, all, [(0, 0)]);
        Assert.IsFalse(reader.TryPeekLatest(out _));
        gfx.EndFrame(2, 20);
        gfx.StartFrame(0, 3);
        Assert.IsTrue(reader.TryPeekLatest(out _));
        gfx.CacheToSurface(1, 1, [(0, 0)]);
        Assert.IsFalse(reader.TryPeekLatest(out _));
        gfx.EndFrame(3, 30);
        gfx.StartFrame(0, 4);
        gfx.WireToSurfaceUncompressed(1, Xrgb8888, all, new byte[32 * 24 * 4]);
        Assert.IsTrue(reader.TryPeekLatest(out _));
        var backend = Read<D3D11Backend>(gfx, "_backend");
        lock (Read<object>(gfx, "_lock")) backend.FlushUploadsLocked();
        Assert.IsFalse(reader.TryPeekLatest(out _));
        gfx.EndFrame(4, 40);
        Assert.IsTrue(reader.TryPeekLatest(out _));
    }
}
