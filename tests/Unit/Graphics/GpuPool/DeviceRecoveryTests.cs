using HvRDP.Graphics;
using HvRDP.Memory;
using static HvRDP.Tests.GpuMemory.Inspect;

namespace HvRDP.Tests.GpuMemory;

[TestClass, DoNotParallelize]
public sealed class DeviceRecoveryTests : TrackResources
{
    private const int Removed = unchecked((int)0x887A0005);
    private const int Hung = unchecked((int)0x887A0006);
    private const int Reset = unchecked((int)0x887A0007);
    private const int Driver = unchecked((int)0x887A0020);

    [TestMethod]
    [DataRow(Removed, Reset)]
    [DataRow(Reset, Removed)]
    [DataRow(Hung, Hung)]
    [DataRow(Driver, Reset)]
    public async Task TwoLossesReplaceDevicesThirdCoolsDownThenSubscriptionsResume(int first, int second)
    {
        var receiver = new GraphicsReceiveThread();
        try
        {
            await receiver.InvokeAsync(() =>
            {
                ExerciseRecovery(first, second);
                return true;
            }).WaitAsync(TimeSpan.FromSeconds(8));
        }
        finally
        {
            await receiver.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(8));
        }
    }

    // Keep exactly one external device reference while the pipeline releases
    // its ownership. This also observes the second Recreate release directly.
    private static unsafe void RecoverWithObserver(GfxSurfacePipeline pipeline, int status)
    {
        var backend = Read<D3D11Backend>(pipeline, "_backend");
        Assert.AreEqual(0, D3D11ComInterop.QueryInterface(backend.Device,
            D3D11ComInterop.IID_ID3D11Device1, out void* observer));
        try
        {
            Assert.IsTrue(pipeline.RecoverDevice(status));
        }
        finally
        {
            Assert.AreEqual(0u, D3D11ComInterop.SafeRelease(ref observer), "Stale device still referenced");
        }
    }

    private static void ExerciseRecovery(int first, int second)
    {
        using var cpu = new FrameCompositor();
        long now = 0;
        using var pipeline = new GfxSurfacePipeline(cpu, () => { }, _ => { }, nowMs: () => now);
        Assert.IsTrue(pipeline.IsHardwareD3D11, "This recovery path needs a hardware D3D11 adapter.");
        int signals = 0;
        using var sub = pipeline.SubscribeGpuFrames(() => signals++, out var reader);
        Map(pipeline);
        Paint(pipeline, 1);
        using var old = reader.TakeLatest();
        Assert.IsNotNull(old);
        Assert.IsTrue(pipeline.SurfaceToCache(1, 42, 3, new(0, 0, 4, 4)));
        Paint(pipeline, 2);
        pipeline.StartFrame(0, 9);
        long generation = pipeline.DeviceGeneration;
        pipeline.SetConfirmedCaps(123, 4);
        Assert.IsTrue(pipeline.RecoverDevice(first, generation));
        Assert.IsFalse(pipeline.RecoverDevice(second, generation), "Duplicate fault from retired device");
        Assert.AreEqual(generation + 1, pipeline.DeviceGeneration);
        Assert.AreEqual(0u, Read<uint>(pipeline, "_confirmedCapsVersion"));
        Assert.AreEqual(0u, Read<uint>(pipeline, "_confirmedCapsFlags"));
        Assert.IsTrue(pipeline.IsHardwareD3D11);
        Assert.AreEqual(0u, pipeline.DeviceRefsAfterRelease);
        Assert.AreEqual(0, pipeline.DeviceStatus);
        Assert.IsFalse(pipeline.IsInFrame);
        Assert.IsNull(reader.TakeLatest());
        Assert.IsFalse(old.TextureHandle.IsClosed);
        var store = Read<SurfaceStore>(pipeline, "_store");
        Assert.IsNull(store.FindSurfaceLocked(1));
        Assert.AreEqual(0L, Read<long>(store, "_cacheBytes"));
        pipeline.ResetConnection(true);
        Map(pipeline);
        Paint(pipeline, 3);
        using var next = reader.TakeLatest();
        Assert.IsNotNull(next);
        Assert.IsGreaterThan(old.Epoch, next.Epoch);
        Assert.IsGreaterThan(old.Sequence, next.Sequence);
        Assert.AreEqual(pipeline.AdapterLuid, next.AdapterLuid);
        Assert.AreEqual(3, signals);

        RecoverWithObserver(pipeline, second);
        Assert.IsTrue(pipeline.IsHardwareD3D11);
        Assert.AreEqual(generation + 2, pipeline.DeviceGeneration);
        RecoverWithObserver(pipeline, first);
        Assert.IsFalse(pipeline.IsHardwareD3D11);
        Assert.IsFalse(pipeline.CanDecodeH264 || pipeline.CanDecodeHevc);
        Assert.AreEqual(0L, pipeline.AdapterLuid);
        Assert.IsFalse(pipeline.RecoverDevice(first));
        pipeline.ResetConnection(true);
        Map(pipeline);
        Paint(pipeline, 4);
        Assert.AreEqual(3, signals);
        Assert.IsNull(reader.TakeLatest());
        using var frame = cpu.CaptureLatestFrame();
        Assert.IsNotNull(frame);
        Pixel(frame, 31, 23, 4);

        int joined = 0;
        using var late = pipeline.SubscribeGpuFrames(() => joined++, out var lateReader);
        Task ready = pipeline.HardwareReady!;
        now = 119_999;
        Assert.AreEqual(1, pipeline.PollDispatcher());
        Assert.IsFalse(ready.IsCompleted);
        now++;
        _ = pipeline.PollDispatcher();
        Assert.IsTrue(ready.IsCompletedSuccessfully);
        Assert.IsFalse(pipeline.IsHardwareD3D11, "CPU mappings still belong to the old connection");
        Assert.AreEqual(0L, pipeline.AdapterLuid);
        Paint(pipeline, 5);
        Assert.IsNull(lateReader.TakeLatest());
        pipeline.ResetConnection(true);
        Assert.IsTrue(pipeline.IsHardwareD3D11);
        Assert.IsNull(pipeline.HardwareReady);
        Assert.AreEqual(generation + 3, pipeline.DeviceGeneration);
        Map(pipeline);
        Paint(pipeline, 6);
        Assert.AreEqual(4, signals);
        Assert.AreEqual(1, joined);
        using var restored = lateReader.TakeLatest();
        Assert.IsNotNull(restored);
        Assert.IsGreaterThan(next.Epoch, restored.Epoch);
        Assert.IsGreaterThan(next.Sequence, restored.Sequence);
        Assert.AreEqual(pipeline.AdapterLuid, restored.AdapterLuid);
        Pixel(frame, 31, 23, 4);
        pipeline.Dispose();
        Assert.AreEqual(0u, pipeline.DeviceRefsAfterRelease);
    }

    [TestMethod]
    [DataRow(0)]
    [DataRow(1)]
    [DataRow(unchecked((int)0x887A0001))]
    [DataRow(unchecked((int)0x887A000A))]
    [DataRow(unchecked((int)0x8007000E))]
    [DataRow(unchecked((int)0x80004005))]
    public void NonLossDoesNotDiscardPendingFrameOrSpendRecoveryBudget(int status)
    {
        using var cpu = new FrameCompositor();
        using var pipeline = new GfxSurfacePipeline(cpu, () => { }, _ => { });
        Assert.IsFalse(GfxSurfacePipeline.IsDeviceLoss(status));
        long generation = pipeline.DeviceGeneration;
        Map(pipeline);
        Paint(pipeline, 42);
        pipeline.StartFrame(0, 2);
        Assert.IsFalse(pipeline.RecoverDevice(status));
        Assert.IsTrue(pipeline.IsInFrame);
        Assert.AreEqual(generation, pipeline.DeviceGeneration);
        Assert.IsNull(pipeline.HardwareReady);
        using var frame = cpu.CaptureLatestFrame();
        Assert.IsNotNull(frame);
        Pixel(frame, 0, 0, 42);
    }

    [TestMethod]
    [DataRow(Removed, Reset, Removed)]
    [DataRow(Reset, 0, Reset)]
    [DataRow(-1, Hung, Hung)]
    [DataRow(null, Driver, Driver)]
    [DataRow(null, -1, 0)]
    public void InnerDeviceStatusTakesPriorityOverWrapper(int? inner, int outer, int expected)
    {
        using var cpu = new FrameCompositor();
        using var pipeline = new GfxSurfacePipeline(cpu, () => { }, _ => { }, forceSoftwareRendering: true);
        var error = new Exception("decode", new DxgiVideoMftDecoder.VideoDecodeFailure(inner)) { HResult = outer };
        Assert.AreEqual(expected, SessionGraphics.DeviceFailureStatus(error, pipeline));
        Assert.IsFalse(pipeline.RecoverDevice(expected));
    }

    [TestMethod]
    [DataRow(unchecked((int)0xC00D36C4), -1)]
    [DataRow(unchecked((int)0x80004005), unchecked((int)0xC00D36C4))]
    [DataRow(null, unchecked((int)0x80070057))]
    public async Task DecodeFailureReopensOnceAndPreservesFirstNativeError(int? first, int second)
    {
        var session = Session();
        try
        {
            var runtime = session.Runtime;
            var graphics = runtime.Graphics.EnsurePipeline()!;
            var original = runtime.Run;
            int attempts = 0;
            var disconnected = new TaskCompletionSource<HvRdpDisconnectInfo>(TaskCreationOptions.RunContinuationsAsynchronously);
            session.Disconnected += result => disconnected.TrySetResult(result);
            // Throw before RunConnectionAsync opens a stream. Exercise the actual
            // exception filters, PrepareNextAsync and the terminal second failure.
            runtime.StartCore(() =>
            {
                int? status = Interlocked.Increment(ref attempts) == 1 ? first : second;
                using var decoder = new DxgiVideoMftDecoder();
                if (status.HasValue) decoder.ObserveResult(status.Value);
                decoder.CheckDecodeResult(-1);
                throw new InvalidOperationException("Expected decoder rejection.");
            });
            var result = await disconnected.Task.WaitAsync(TimeSpan.FromSeconds(8));
            Assert.AreEqual(HvRdpErrorCode.CodecError, result.ErrorCode);
            Assert.AreEqual(2, attempts);
            Assert.AreNotSame(original, runtime.Run);
            Assert.AreSame(graphics, runtime.Graphics.Current);
            Assert.AreEqual(first ?? second, runtime.FirstVideoDecodeHResult);
            Assert.IsFalse(graphics.CanDecodeH264 || graphics.CanDecodeHevc);
            Assert.IsFalse(graphics.DisableFailedVideoDecoders());
        }
        finally
        {
            await session.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(8));
        }
    }

    [TestMethod]
    [DataRow(Removed)]
    [DataRow(Reset)]
    public void DisposedPipelineRefusesDeviceResurrection(int hr)
    {
        using var cpu = new FrameCompositor();
        using var pipeline = new GfxSurfacePipeline(cpu, () => { }, _ => { });
        Map(pipeline);
        Paint(pipeline, 7);
        pipeline.Dispose();
        Assert.AreEqual(0u, pipeline.DeviceRefsAfterRelease);
        Assert.IsFalse(pipeline.RecoverDevice(hr));
        Assert.IsFalse(pipeline.ResetGraphics(32, 32, 50));
        Assert.IsFalse(pipeline.SyncGpuToCpuIfNeeded(50));
        int notified = 0;
        using var sub = pipeline.SubscribeGpuFrames(() => notified++, out var reader);
        Assert.AreEqual(0UL, reader.RequestCpu());
        Assert.IsNull(reader.TakeLatest());
        Assert.AreEqual(0, notified);
    }
}
