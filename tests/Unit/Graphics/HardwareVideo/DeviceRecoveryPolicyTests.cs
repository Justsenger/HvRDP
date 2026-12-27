using System.Collections.Concurrent;
using HvRDP.Graphics;
using HvRDP.Memory;
using HvRDP.Tests.AudioAndLifecycle;
using HvRDP.Tests.GpuMemory;
using static HvRDP.Tests.GpuMemory.Inspect;

namespace HvRDP.Tests;

[TestClass, DoNotParallelize]
public sealed class DeviceRecoveryPolicyTests : TrackResources
{
    private const int Removed = unchecked((int)0x887A0005);
    private const int Reset = unchecked((int)0x887A0007);
    private const int MediaTypeError = unchecked((int)0xC00D36C4);

    [TestMethod]
    public void ThirdLossUsesSlidingWindowWithAnExclusiveSixtySecondBoundary()
    {
        long now = 0;
        var policy = new D3D11Backend.RecoveryPolicy(() => now);
        Assert.AreEqual(Timeout.Infinite, policy.RetryDelayMs);
        Assert.IsTrue(policy.AllowRebuild());
        now = 40_000;
        Assert.IsTrue(policy.AllowRebuild());
        now = 60_000;
        Assert.IsTrue(policy.AllowRebuild());
        now = 65_000;
        Assert.IsFalse(policy.AllowRebuild());
        Assert.AreEqual(120_000, policy.RetryDelayMs);
        now += 119_999;
        Assert.IsFalse(policy.AllowRebuild());
        Assert.AreEqual(1, policy.RetryDelayMs);
        now++;
        Assert.AreEqual(0, policy.RetryDelayMs);
    }

    [TestMethod]
    public void RepeatedStormsAndFailedProbesBackOffThenStableHardwareRestoresInitialBudget()
    {
        long now = 1;
        var policy = new D3D11Backend.RecoveryPolicy(() => now);
        foreach (int expected in new[] { 120_000, 240_000, 480_000, 900_000, 900_000 })
        {
            Assert.IsTrue(policy.AllowRebuild());
            Assert.IsTrue(policy.AllowRebuild());
            Assert.IsFalse(policy.AllowRebuild());
            Assert.AreEqual(expected, policy.RetryDelayMs);
            now += expected;
            Assert.AreEqual(0, policy.RetryDelayMs);
            policy.Restored();
        }

        now += 60_000;
        Assert.IsTrue(policy.AllowRebuild());
        policy.BackOff(); // Failed immediate rebuild, followed by a failed timed probe.
        Assert.AreEqual(120_000, policy.RetryDelayMs);
        now += 120_000;
        policy.BackOff();
        Assert.AreEqual(240_000, policy.RetryDelayMs);
        now += 3_600_000;
        Assert.AreEqual(0, policy.RetryDelayMs);
        policy.Restored();
        for (int i = 0; i < 100; i++)
        {
            Assert.IsTrue(policy.AllowRebuild());
            Assert.IsTrue(policy.AllowRebuild());
            now += 3_600_000;
        }
    }

    [TestMethod]
    [DataRow(unchecked((int)0x80041000), true)]
    [DataRow(unchecked((int)0x80041001), true)]
    [DataRow(unchecked((int)0x800401E6), false)]
    [DataRow(unchecked((int)0x8007000E), false)]
    [DataRow(unchecked((int)0x887A0001), false)]
    public void ClassifiesDxgiMediaDeviceFailures(int status, bool loss)
        => Assert.AreEqual(loss, GfxSurfacePipeline.IsDeviceLoss(status));

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public void CodecMaskOnlyDisablesNewBitsAcrossGenerations(bool hevc)
    {
        using var cpu = new FrameCompositor();
        using var gfx = new GfxSurfacePipeline(cpu, () => { }, _ => { });
        bool avcAvailable = gfx.CanDecodeH264;
        bool hevcAvailable = gfx.CanDecodeHevc;
        var bit = hevc ? VideoCodecMask.Hevc : VideoCodecMask.H264;
        Assert.IsFalse(gfx.DisableFailedVideoDecoders(VideoCodecMask.None));
        Assert.IsFalse(gfx.DisableFailedVideoDecoders((VideoCodecMask)0x80));
        int transitions = 0;
        Parallel.For(0, 32, _ =>
        {
            if (gfx.DisableFailedVideoDecoders(bit)) Interlocked.Increment(ref transitions);
        });
        Assert.AreEqual(1, transitions);
        Assert.AreEqual(hevc && avcAvailable, gfx.CanDecodeH264);
        Assert.AreEqual(!hevc && hevcAvailable, gfx.CanDecodeHevc);
        Assert.IsTrue(gfx.RecoverDevice(Reset));
        Assert.IsFalse(gfx.DisableFailedVideoDecoders(bit));
        Assert.AreEqual(hevc && avcAvailable, gfx.CanDecodeH264);
        Assert.AreEqual(!hevc && hevcAvailable, gfx.CanDecodeHevc);
        Assert.IsTrue(gfx.DisableFailedVideoDecoders());
        Assert.IsFalse(gfx.DisableFailedVideoDecoders(VideoCodecMask.All));
        Assert.IsFalse(gfx.CanDecodeH264 || gfx.CanDecodeHevc);
    }

    [TestMethod]
    public async Task SessionReopensForHevcThenH264AndStopsOnDuplicateFailure()
    {
        await using var session = Session();
        var runtime = session.Runtime;
        var events = new ConcurrentQueue<HvRdpDiagnosticEvent>();
        session.DiagnosticReported += d => events.Enqueue(d);
        var gfx = runtime.Graphics.EnsurePipeline()!;
        bool avc = gfx.CanDecodeH264;
        var capabilities = new List<(bool Avc, bool Hevc)>();
        var done = new TaskCompletionSource<HvRdpDisconnectInfo>(TaskCreationOptions.RunContinuationsAsynchronously);
        session.Disconnected += result => done.TrySetResult(result);
        runtime.StartCore(() =>
        {
            capabilities.Add((gfx.CanDecodeH264, gfx.CanDecodeHevc));
            bool first = capabilities.Count == 1;
            var failure = new DxgiVideoMftDecoder.VideoDecodeFailure(first ? MediaTypeError : -1,
                first ? VideoCodecMask.Hevc : VideoCodecMask.H264);
            throw new HvRdpProtocolException(HvRdpErrorCode.CodecError, failure.Message, failure);
        });
        var result = await done.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.AreEqual(HvRdpErrorCode.CodecError, result.ErrorCode);
        Assert.AreEqual(3, capabilities.Count);
        Assert.AreEqual((avc, false), capabilities[1]);
        Assert.AreEqual((false, false), capabilities[2]);
        Assert.AreEqual(MediaTypeError, runtime.FirstVideoDecodeHResult);
        Assert.IsFalse(gfx.DisableFailedVideoDecoders());
        var reconnects = events.Where(e => e.Kind == HvRdpDiagnosticKind.SessionReconnecting).ToArray();
        Assert.AreEqual(2, reconnects.Length);
        Assert.IsTrue(reconnects.All(e => e.State == (long)ReconnectReason.VideoDecoderFailed));
        Assert.AreEqual(MediaTypeError, reconnects[0].HResult);
        Assert.AreEqual(-1, reconnects[1].HResult);
    }

    [TestMethod]
    public async Task FirstDeviceFaultOutlivesSiblingFailureAndWorkerRemainsOwnedWhileCooling()
    {
        var session = Session();
        var graphics = session.Runtime.Graphics;
        try
        {
            var events = new ConcurrentQueue<HvRdpDiagnosticEvent>();
            session.DiagnosticReported += d => events.Enqueue(d);
            var gfx = graphics.EnsurePipeline()!;
            var worker = graphics.GetWorker();
            var done = new TaskCompletionSource<HvRdpDisconnectInfo>(TaskCreationOptions.RunContinuationsAsynchronously);
            session.Disconnected += result => done.TrySetResult(result);
            int attempts = 0;
            session.Runtime.StartCore(() =>
            {
                switch (++attempts)
                {
                    case 1:
                        gfx.ObserveDeviceLoss(Removed);
                        gfx.ObserveDeviceLoss(Reset);
                        throw new IOException("Sibling stopped");
                    case 2:
                        var failure = new DxgiVideoMftDecoder.VideoDecodeFailure(
                            D3D11ComInterop.MF_E_DXGI_NEW_VIDEO_DEVICE, VideoCodecMask.Hevc);
                        throw new HvRdpProtocolException(HvRdpErrorCode.CodecError, failure.Message, failure);
                    case 3:
                        throw new Exception("Reset") { HResult = Reset };
                    default:
                        throw new HvRdpProtocolException(HvRdpErrorCode.CodecError, "End of script");
                }
            });
            var result = await done.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.AreEqual(HvRdpErrorCode.CodecError, result.ErrorCode);
            Assert.AreEqual(4, attempts);
            Assert.AreEqual(D3D11ComInterop.MF_E_DXGI_NEW_VIDEO_DEVICE, session.Runtime.FirstVideoDecodeHResult);
            var losses = events.Where(e => e.Kind == HvRdpDiagnosticKind.GraphicsDeviceLost).ToArray();
            CollectionAssert.AreEqual(new[] { Removed, D3D11ComInterop.MF_E_DXGI_NEW_VIDEO_DEVICE, Reset },
                losses.Select(e => e.HResult).ToArray());
            CollectionAssert.AreEqual(new long[] { 1, 1, 0 }, losses.Select(e => e.State).ToArray());
            Assert.AreEqual(3, events.Count(e => e.Kind == HvRdpDiagnosticKind.GraphicsDeviceInitialized));
            Assert.IsTrue(graphics.NeedsWorker);
            Assert.AreSame(worker, graphics.GetWorker());
            Assert.IsNull(graphics.ReceiverFor(2, 2));
            Assert.IsTrue(await graphics.PollAsync() > 0);
            Assert.AreEqual(0, gfx.FirstDeviceLoss);
            Assert.IsTrue(gfx.DisableFailedVideoDecoders(VideoCodecMask.Hevc));
            using var sub = session.SubscribeGpuFrames(() => { }, out var reader);
            Assert.IsGreaterThan(0UL, reader.RequestCpu());
        }
        finally
        {
            await session.DisposeAsync();
        }
        Assert.IsTrue(graphics.HadWorker);
    }

    private sealed class Recorder : IHvRdpDiagnosticSink
    {
        internal readonly List<HvRdpDiagnosticEvent> Events = [];
        public void OnDiagnostic(in HvRdpDiagnosticEvent diagnostic) => Events.Add(diagnostic);
    }

    [TestMethod]
    public void LateCandidateFailureReleasesEveryResourceAndDefersAnotherFailedProbe()
    {
        long now = 0;
        int status = 0, queries = 0;
        var recorder = new Recorder();
        var backend = new D3D11Backend(new object(), false, false, false, recorder,
            () => now, () => { queries++; return status; });
        try
        {
            Assert.IsTrue(backend.IsHardwareD3D11);
            Assert.AreEqual(1L, backend.DeviceGeneration);
            status = Removed;
            backend.Suspend();
            Assert.IsFalse(backend.Recreate());
            Assert.IsFalse(backend.IsHardwareD3D11);
            Assert.AreEqual(120_000, backend.RetryDelayMs);
            Assert.AreEqual(0u, backend.DeviceRefsAfterRelease);
            Assert.IsFalse(Read<bool>(backend, "_mfStarted"));
            Assert.IsFalse(Read<bool>(backend, "_canDxgiMft"));
            Assert.AreEqual(0u, Read<uint>(backend, "_resetToken"));
            foreach (string field in new[] { "_dev", "_ctx", "_dxgiMgr", "_vsQuad", "_psAvc420", "_rsNone",
                "_samplingCb", "_paramsCb", "_psScaleBgra", "_psAvc444ToBgra" })
                Assert.AreEqual((nint)0, PointerValue(backend, field), field);
            Assert.AreEqual(2, recorder.Events.Count);
            var failed = recorder.Events[1];
            Assert.AreEqual(HvRdpDiagnosticKind.GraphicsDeviceInitialized, failed.Kind);
            Assert.AreEqual(0L, failed.State);
            Assert.AreEqual(Removed, failed.HResult);

            int before = queries;
            now = 119_999;
            Assert.IsFalse(backend.TryStageDevice());
            Assert.AreEqual(before, queries);
            now++;
            Assert.IsFalse(backend.TryStageDevice());
            Assert.AreEqual(240_000, backend.RetryDelayMs);
            Assert.IsGreaterThan(before, queries);
            status = 0;
            now += 240_000;
            Assert.IsTrue(backend.TryStageDevice());
            Assert.IsFalse(backend.IsHardwareD3D11);
            backend.Resume();
            Assert.AreEqual(2L, backend.DeviceGeneration);
            Assert.IsTrue(backend.IsHardwareD3D11);
            Assert.AreEqual(4, recorder.Events.Count);
            Assert.AreEqual(1L, recorder.Events[^1].State & 1);
            Assert.AreEqual(0, recorder.Events[^1].HResult);
        }
        finally
        {
            backend.ReleaseD3D11Objects();
        }
        Assert.AreEqual(0u, backend.DeviceRefsAfterRelease);
    }

    [TestMethod]
    public async Task ActiveGraphicsChannelsRecoverThroughCpuAndProbeWithoutFurtherInput()
    {
        using var gpu = new SemaphoreSlim(0);
        using var cpu = new SemaphoreSlim(0);
        using var second = new OfflinePeer();
        using var third = new OfflinePeer();
        using var fourth = new OfflinePeer();
        using var fifth = new OfflinePeer();
        await using var run = new OfflineSession(OfflineSession.Options with { ForceSoftwareRendering = false });
        var session = run.Session;
        var runtime = session.Runtime;
        long now = 0;
        var gfx = runtime.Graphics.EnsurePipeline(() => Volatile.Read(ref now))!;
        var dispatcher = Read<SemaphoreSlim>(runtime, "_dispatcherSignal");
        var closedAtRecovery = new ConcurrentQueue<bool>();
        session.DiagnosticReported += e =>
        {
            if (e.Kind == HvRdpDiagnosticKind.GraphicsDeviceLost)
                closedAtRecovery.Enqueue(Read<bool>(runtime.Run, "_closed"));
        };
        using var sub = session.SubscribeGpuFrames(() => gpu.Release(), out var reader);
        session.FrameReceived += frame => { if (frame.Pixels[0] == 4) cpu.Release(); };
        var peers = new[] { run.Peer, second, third, fourth, fifth };
        var deadline = TimeSpan.FromSeconds(8);
        run.Start(n =>
        {
            var peer = peers[n - 1];
            peer.Activate();
            peer.OpenGraphics();
            peer.Frame((byte)n);
            return (peer, Stream.Null);
        });
        run.Peer.OpenGraphics();
        run.Peer.Frame(1);

        ulong epoch = 0;
        for (int i = 1; i <= 3; i++)
        {
            Assert.IsTrue(await gpu.WaitAsync(deadline), $"GPU frame {i}");
            using var frame = reader.TakeLatest();
            Assert.IsNotNull(frame);
            Assert.IsGreaterThan(epoch, frame.Epoch);
            epoch = frame.Epoch;
            Assert.AreEqual(i, run.Opens);
            Assert.IsTrue(gfx.IsHardwareD3D11);
            gfx.ObserveDeviceLoss(i == 2 ? Reset : Removed);
            dispatcher.Release();
        }
        Assert.IsTrue(await cpu.WaitAsync(deadline), "CPU frame during cooldown");
        Assert.IsFalse(gfx.IsHardwareD3D11);
        Assert.AreEqual(4, run.Opens);
        Assert.IsNull(runtime.Graphics.ReceiverFor(1004, 1004));
        Assert.IsNull(reader.TakeLatest());
        Volatile.Write(ref now, 120_000);
        dispatcher.Release();
        Assert.IsTrue(await gpu.WaitAsync(deadline), "Automatic hardware recovery on a static desktop");
        using var recovered = reader.TakeLatest();
        Assert.IsNotNull(recovered);
        Assert.IsGreaterThan(epoch, recovered.Epoch);
        Assert.AreEqual(5, run.Opens);
        Assert.AreEqual(0, run.Disconnects);
        Assert.AreEqual(4L, gfx.DeviceGeneration);
        CollectionAssert.AreEqual(new[] { false, false, false }, closedAtRecovery.ToArray());
        Assert.AreSame(runtime.Graphics.GetWorker(), runtime.Graphics.ReceiverFor(1004, 1004));
        await run.Stop();
        Assert.AreEqual(1, run.Disconnects);
    }

    [TestMethod]
    public void ExplicitCpuRequestSurvivesStagedDeviceActivation()
    {
        using var cpu = new FrameCompositor();
        long now = 0;
        using var gfx = new GfxSurfacePipeline(cpu, () => { }, _ => { }, nowMs: () => now);
        int signals = 0;
        using var sub = gfx.SubscribeGpuFrames(() => signals++, out var reader);
        for (int i = 0; i < 3; i++) Assert.IsTrue(gfx.RecoverDevice(Reset));
        Assert.IsFalse(gfx.IsHardwareD3D11);
        Assert.IsGreaterThan(0UL, reader.RequestCpu());
        now += 3_600_000;
        gfx.ResetConnection(true);
        Assert.IsTrue(gfx.IsHardwareD3D11);
        Map(gfx);
        Paint(gfx, 87);
        Assert.IsNull(reader.TakeLatest());
        Assert.AreEqual(0, signals);
        using var frame = cpu.CaptureLatestFrame();
        Assert.IsNotNull(frame);
        Pixel(frame, 0, 0, 87);
    }

    [TestMethod]
    public void RejectedRegionSubmissionLeavesDirtyRectAndSequenceIntact()
    {
        using var cpu = new FrameCompositor();
        int signals = 0;
        using var gfx = new GfxSurfacePipeline(cpu, () => signals++, _ => { }, forceSoftwareRendering: true);
        Map(gfx);
        Paint(gfx, 12);
        var publisher = Read<FramePublisher>(gfx, "_publisher");
        var pool = Read<SharedTexturePool>(publisher, "_pool");
        long seq = pool.CurrentSequence;
        cpu.Dispose();
        Paint(gfx, 33, 40, new(2, 3, 5, 6));
        var surface = Read<SurfaceStore>(gfx, "_store").FindSurfaceLocked(1)!;
        Assert.IsFalse(surface.FrameDirtyFull);
        Assert.AreEqual(1, surface.FrameDirtyCount);
        Assert.AreEqual(seq, pool.CurrentSequence);
        Assert.AreEqual(seq, Read<long>(publisher, "_syncedCpuSeq"));
        Assert.AreEqual(1, signals);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void BusyPoolRetriesTheLastDesktopWithoutNewInputUnlessCpuRequested(bool requestCpu)
    {
        using var cpu = new FrameCompositor();
        long now = 20;
        using var gfx = new GfxSurfacePipeline(cpu, () => { }, _ => { }, nowMs: () => now);
        var gate = Read<object>(gfx, "_lock");
        int signals = 0;
        bool underLock = false;
        using var sub = gfx.SubscribeGpuFrames(() =>
        {
            underLock |= Monitor.IsEntered(gate);
            signals++;
        }, out var reader);
        Map(gfx);
        for (byte i = 1; i <= HvRdpLimits.GpuTexturePoolSlots; i++)
        {
            Paint(gfx, i, 10);
            using var lease = reader.TakeLatest();
            Assert.IsNotNull(lease);
        }
        Paint(gfx, 99, 20);
        Assert.IsNull(reader.TakeLatest());
        using var snapshot = cpu.CaptureLatestFrame();
        Assert.IsNotNull(snapshot);
        Pixel(snapshot, 31, 23, 99);
        if (requestCpu) _ = reader.RequestCpu();
        foreach (long tick in new long[] { 120, 320, 720 })
        {
            now = tick;
            _ = gfx.PollDispatcher();
        }
        using var restored = reader.TakeLatest();
        Assert.AreEqual(!requestCpu, restored != null);
        Assert.AreEqual(HvRdpLimits.GpuTexturePoolSlots + (requestCpu ? 0 : 1), signals);
        Assert.IsFalse(underLock);
        Assert.IsFalse(gfx.SyncGpuToCpuIfNeeded(800));
    }
}
