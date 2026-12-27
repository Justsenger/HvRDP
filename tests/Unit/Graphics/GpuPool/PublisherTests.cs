using HvRDP.Graphics;
using HvRDP.Memory;
using static HvRDP.Tests.GpuMemory.Inspect;

namespace HvRDP.Tests.GpuMemory;

[TestClass, DoNotParallelize, TestCategory("HardwareGpu")]
public sealed class PublisherTests : TrackResources
{
    [TestMethod]
    [DataRow(1, 1)]
    [DataRow(4, 2)]
    [DataRow(5, 4)]
    [DataRow(33, 8)]
    public async Task GpuOnlySubscriptionDefersCpuUntilConcurrentCapture(int count, int callers)
    {
        var session = Session();
        try
        {
            int signals = 0;
            using var sub = session.SubscribeGpuFrames(() => signals++, out var reader);
            var runtime = session.Runtime;
            var pipeline = runtime.Graphics.Current!;
            var compositor = Read<FrameCompositor>(runtime, "_compositor");
            var receiver = runtime.Graphics.GetWorker();
            var producer = await receiver.InvokeAsync(() =>
            {
                Map(pipeline);
                for (byte i = 1; i <= count; i++) Paint(pipeline, i);
                return Thread.CurrentThread;
            }).WaitAsync(TimeSpan.FromSeconds(8));
            Assert.AreEqual(count, signals);
            var surface = Read<SurfaceStore>(pipeline, "_store").FindSurfaceLocked(1)!;
            Assert.IsTrue(surface.GpuAheadValid);
            Assert.IsNull(surface.CpuMirror);
            Assert.IsNull(compositor.CaptureLatestFrame());
            Assert.IsNull(session.CaptureFrame());
            // Only open the runtime's capture gate. No transport is started.
            Set(runtime, "_connected", 1);
            var tasks = Enumerable.Range(0, callers).Select(_ => Task.Run(() =>
            {
                Assert.AreNotSame(producer, Thread.CurrentThread);
                using var snapshot = session.CaptureFrame();
                Assert.IsNotNull(snapshot);
                Pixel(snapshot, 0, 0, count);
                Pixel(snapshot, 31, 23, count);
                return (snapshot.Sequence, snapshot.PixelPointer);
            })).ToArray();
            var captures = await Task.WhenAll(tasks).WaitAsync(TimeSpan.FromSeconds(8));
            Assert.AreEqual(1, captures.Distinct().Count());
            Assert.IsFalse(surface.GpuAheadValid);
            Assert.IsNotNull(surface.CpuMirror);
            Assert.IsFalse(pipeline.SyncGpuToCpuIfNeeded(300));
            using var gpu = reader.TakeLatest();
            Assert.IsNotNull(gpu);
            Assert.AreEqual((long)count, gpu.Sequence);
            using var held = session.CaptureFrame();
            Assert.IsNotNull(held);
            await receiver.InvokeAsync(() => { Paint(pipeline, 87); return true; }).WaitAsync(TimeSpan.FromSeconds(8));
            using var next = session.CaptureFrame();
            Assert.IsNotNull(next);
            Assert.AreEqual(held.Sequence + 1, next.Sequence);
            Pixel(held, 31, 23, count);
            Pixel(next, 31, 23, 87);
        }
        finally
        {
            await session.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(8));
        }
    }

    [TestMethod]
    [DataRow(3, false)]
    [DataRow(4, false)]
    [DataRow(3, true)]
    [DataRow(4, true)]
    public async Task PendingReadbackSurvivesSlotPressureAndLatestPublicationWins(int count, bool requestCpu)
    {
        var session = Session();
        var held = new List<HvRdpFrame>();
        try
        {
            using var subscription = session.SubscribeGpuFrames(() => { }, out var reader);
            var gfx = session.Runtime.Graphics.Current!;
            Set(session.Runtime, "_connected", 1);
            Map(gfx);
            for (byte i = 1; i <= 3; i++)
            {
                Paint(gfx, i);
                using var captured = await Task.Run(session.CaptureFrame).WaitAsync(TimeSpan.FromSeconds(8));
                Assert.IsNotNull(captured);
                Assert.AreEqual((long)i, captured.Sequence);
                held.Add(captured.Retain());
            }
            if (count == 4) held.Add(held[0].Retain());
            Paint(gfx, 4);
            using (var blocked = session.CaptureFrame())
            {
                Assert.IsNotNull(blocked);
                Assert.AreEqual(held[2].PixelPointer, blocked.PixelPointer);
                Pixel(blocked, 0, 0, 3);
            }
            Paint(gfx, 5);
            if (requestCpu) Assert.IsGreaterThan(0UL, reader.RequestCpu());
            else Assert.IsTrue(gfx.SyncGpuToCpuIfNeeded(90));
            held[1].Dispose();
            using var latest = await Task.Run(session.CaptureFrame).WaitAsync(TimeSpan.FromSeconds(8));
            Assert.IsNotNull(latest);
            Assert.AreEqual(4L, latest.Sequence);
            Pixel(latest, 31, 23, 5);
            Pixel(held[0], 0, 0, 1);
            Pixel(held[2], 31, 23, 3);
            if (count == 4) Pixel(held[3], 0, 0, 1);
        }
        finally
        {
            foreach (var lease in held) lease.Dispose();
            await session.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(8));
        }
    }

    [TestMethod]
    [DataRow(49, 800)]
    [DataRow(50, 800)]
    [DataRow(51, 799)]
    [DataRow(849, 1)]
    [DataRow(850, -1)]
    [DataRow(851, -1)]
    public void ReadbackHoldsPreviousLitFrameUntilResizeDeadline(int now, int remaining)
    {
        using var cpu = new FrameCompositor();
        using var gfx = new GfxSurfacePipeline(cpu, () => { }, _ => { });
        using var sub = gfx.SubscribeGpuFrames(() => { }, out var reader);
        Map(gfx);
        Paint(gfx, 91);
        Assert.IsTrue(gfx.SyncGpuToCpuIfNeeded(15));
        using var old = reader.TakeLatest();
        Assert.IsNotNull(old);
        Map(gfx, 36, 24, 50);
        Paint(gfx, 72, 60, new(0, 0, 4, 4));
        Assert.IsTrue(gfx.IsResizeDeferredPending);
        Assert.AreEqual(remaining, gfx.GetResizeGateWaitTimeoutMs((ulong)now));
        bool ready = remaining < 0;
        Assert.AreEqual(ready, gfx.SyncGpuToCpuIfNeeded((ulong)now));
        Assert.AreEqual(!ready, gfx.IsResizeGateActive);
        using var snapshot = cpu.CaptureLatestFrame();
        Assert.IsNotNull(snapshot);
        Assert.AreEqual(ready ? 36 : 32, snapshot.Width);
        Pixel(snapshot, 0, 0, ready ? 72 : 91);
        using var latest = reader.TakeLatest();
        Assert.AreEqual(ready, latest != null);
        if (ready) Assert.IsGreaterThan(old.Epoch, latest!.Epoch);
    }

    [TestMethod]
    [DataRow(4, 0, 0, true)]
    [DataRow(5, 0, 0, false)]
    [DataRow(0, 5, 0, false)]
    [DataRow(0, 0, 5, false)]
    [DataRow(0, 0, 0, true)]
    public void HardwareBlackProbeUsesColorThresholdAcrossQuadrants(int b, int g, int r, bool deferred)
    {
        using var cpu = new FrameCompositor();
        using var gfx = new GfxSurfacePipeline(cpu, () => { }, _ => { });
        Assert.IsTrue(gfx.IsHardwareD3D11);
        Map(gfx);
        Paint(gfx, 91);
        Map(gfx, now: 40);
        gfx.SolidFill(1, (byte)b, (byte)g, (byte)r, [new(0, 0, 32, 24)]);
        gfx.EndFrame(1, 41);
        Assert.AreEqual(deferred, gfx.IsResizeDeferredPending);
        if (deferred)
        {
            gfx.SolidFill(1, 12, 0, 0, [new(0, 0, 16, 12)]);
            gfx.EndFrame(2, 42);
            Assert.IsTrue(gfx.IsResizeGateActive);
            Paint(gfx, 7, 43);
            Assert.IsFalse(gfx.IsResizeGateActive);
        }
        using var next = cpu.CaptureLatestFrame();
        Assert.IsNotNull(next);
        if (deferred) Pixel(next, 0, 0, 7);
        else Pixel(next, 31, 23, b, g, r);
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public void LastReaderExitOrCpuRequestKeepsUnchangedGpuPixels(bool explicitFallback)
    {
        using var cpu = new FrameCompositor();
        int signals = 0;
        using var gfx = new GfxSurfacePipeline(cpu, () => signals++, _ => { });
        using var sub = gfx.SubscribeGpuFrames(() => { }, out var reader);
        Map(gfx);
        Paint(gfx, 12);
        Assert.AreEqual(0, signals);
        if (explicitFallback)
        {
            Assert.IsGreaterThan(0UL, reader.RequestCpu());
            using var first = cpu.ProduceNextFrame();
            Assert.IsNotNull(first);
            Pixel(first, 0, 0, 12);
        }
        else sub.Dispose();
        Paint(gfx, 85, 50, new(2, 3, 7, 9));
        Assert.IsNull(reader.TakeLatest());
        Assert.AreEqual(explicitFallback ? 2 : 1, signals);
        using var snapshot = cpu.ProduceNextFrame();
        Assert.IsNotNull(snapshot);
        Pixel(snapshot, 2, 3, 85);
        Pixel(snapshot, 7, 8, 12);
        Assert.AreEqual(!explicitFallback, snapshot.IsFullFrame);
        sub.Dispose();
        sub.Dispose();
        Assert.AreEqual(0UL, reader.RequestCpu());
    }

    [TestMethod]
    public void FaultingCallbackCannotSuppressReentrantReader()
    {
        using var cpu = new FrameCompositor();
        using var gfx = new GfxSurfacePipeline(cpu, () => { }, _ => { });
        using var bad = gfx.SubscribeGpuFrames(() => throw new InvalidOperationException(), out var reader);
        var gate = Read<object>(gfx, "_lock");
        bool inside = false;
        List<long> delivered = [];
        using var good = gfx.SubscribeGpuFrames(() =>
        {
            inside |= Monitor.IsEntered(gate);
            using var frame = reader.TakeLatest();
            if (frame != null) delivered.Add(frame.Sequence);
        }, out _);
        Map(gfx);
        Paint(gfx, 8);
        Paint(gfx, 9);
        Assert.IsFalse(inside);
        CollectionAssert.AreEqual(new long[] { 1, 2 }, delivered);
    }

    [TestMethod]
    [DataRow(1, 0)]
    [DataRow(0, 1)]
    [DataRow(31, 23)]
    [DataRow(29, 0)]
    [DataRow(0, 22)]
    public void OverlapCopyUsesSnapshotAndClipsAtDestination(int dx, int dy)
    {
        using var cpu = new FrameCompositor();
        using var pipeline = new GfxSurfacePipeline(cpu, () => { }, _ => { });
        Assert.IsTrue(pipeline.IsHardwareD3D11);
        Map(pipeline);
        for (int y = 0; y < 24; y++)
            pipeline.SolidFill(1, (byte)y, 23, 45, [new(0, y, 32, y + 1)]);
        for (int x = 0; x < 32; x++)
            pipeline.SolidFill(1, (byte)(32 + x), 23, 45, [new(x, 0, x + 1, 1)]);
        pipeline.SurfaceToSurface(1, 1, new(0, 0, 32, 24), [(dx, dy)]);
        pipeline.EndFrame(1, 10);
        using var frame = cpu.CaptureLatestFrame();
        Assert.IsNotNull(frame);
        for (int y = 0; y < 24; y++)
        for (int x = 0; x < 32; x++)
        {
            bool copied = x >= dx && y >= dy;
            int sy = copied ? y - dy : y;
            Pixel(frame, x, y, sy == 0 ? 32 + (copied ? x - dx : x) : sy);
        }
        pipeline.Dispose();
        Assert.AreEqual(0u, pipeline.DeviceRefsAfterRelease);
    }
}
