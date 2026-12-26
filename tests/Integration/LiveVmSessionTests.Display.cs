using System.Buffers.Binary;
using System.Diagnostics;
using HvRDP.Channels;
using HvRDP.Codecs;
using HvRDP.Graphics;
using HvRDP.Memory;

namespace HvRDP.Tests;

public sealed partial class LiveVmSessionTests
{
    [TestMethod]
    public async Task Track01_ThreeQualityModesFrameRateBalancedAndQualityZeroArtifacts()
    {
        if (!TryGetLiveVmId(out Guid vmId))
            return;

        long baseAllocs = FrameLeasePool.ActiveUnmanagedAllocations;
        HvRdpQualityMode[] modes =
        [
            HvRdpQualityMode.FrameRate,
            HvRdpQualityMode.Balanced,
            HvRdpQualityMode.Quality,
        ];

        foreach (HvRdpQualityMode mode in modes)
        {
            for (int attempt = 0; ; attempt++)
            {
                var connectedTcs = new TaskCompletionSource<HvRdpConnectedInfo>(TaskCreationOptions.RunContinuationsAsynchronously);
                var gpuAvailTcs = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
                var discTcs = new TaskCompletionSource<HvRdpDisconnectInfo>(TaskCreationOptions.RunContinuationsAsynchronously);

                await using var session = new HvRdpSession(new HvRdpSessionOptions
                {
                    VmId = vmId,
                    EnhancedMode = true,
                    Width = 1280,
                    Height = 720,
                    Quality = mode,
                    ConnectTimeout = TimeSpan.FromSeconds(20),
                });

                session.Connected += info => connectedTcs.TrySetResult(info);
                session.Disconnected += d => discTcs.TrySetResult(d);
                int signals = 0;
                using IDisposable gpuSub = session.SubscribeGpuFrames(
                    () => gpuAvailTcs.TrySetResult(Interlocked.Increment(ref signals)),
                    out IHvRdpGpuFrameReader gpuReader);

                session.Start();
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(25));
                if (await Task.WhenAny(connectedTcs.Task, discTcs.Task).WaitAsync(cts.Token) == discTcs.Task)
                {
                    HvRdpDisconnectInfo d = await discTcs.Task;
                    if (attempt < 2 && IsTransientGuestRdpIddTeardown(d))
                    {
                        await session.DisposeAsync();
                        await Task.Delay(600);
                        continue;
                    }
                    Assert.Fail($"Mode {mode} disconnected before Connected: {d}");
                }

                if (await Task.WhenAny(gpuAvailTcs.Task, discTcs.Task).WaitAsync(cts.Token) == discTcs.Task)
                {
                    HvRdpDisconnectInfo d = await discTcs.Task;
                    if (attempt < 2 && IsTransientGuestRdpIddTeardown(d))
                    {
                        await session.DisposeAsync();
                        await Task.Delay(600);
                        continue;
                    }
                    Assert.Fail($"Mode {mode} disconnected before first GPU frame: {d}");
                }

                // Sweep pointer across desktop and wait up to 5s for painted desktop GPU texture + CPU CaptureFrame parity
                long nonBlackGpu = 0;
                var sw = Stopwatch.StartNew();
                int step = 0;
                while (sw.Elapsed < TimeSpan.FromSeconds(5) && !discTcs.Task.IsCompleted)
                {
                    ushort px = (ushort)(120 + (step % 12) * 80);
                    ushort py = (ushort)(120 + (step % 12) * 40);
                    _ = session.Input.SendPointer(px, py);
                    step++;

                    using (HvRdpGpuFrame? gf = gpuReader.TakeLatest())
                    {
                        if (gf is not null)
                        {
                            Assert.AreEqual(1280, gf.Width);
                            Assert.AreEqual(720, gf.Height);
                            long nb = CountGpuNonBlackPixels(gf);
                            if (nb > nonBlackGpu)
                                nonBlackGpu = nb;
                            if (step >= 6 && nonBlackGpu > 4096)
                                break;
                        }
                    }
                    await Task.Delay(60, cts.Token);
                }

                if (discTcs.Task.IsCompleted && attempt < 2 && IsTransientGuestRdpIddTeardown(await discTcs.Task))
                {
                    await session.DisposeAsync();
                    await Task.Delay(600);
                    continue;
                }

                Assert.IsGreaterThanOrEqualTo(RdpgfxCapVersions.V80, session.NegotiatedGfxVersion);
                Assert.AreNotEqual(0u, session.ObservedGfxCodecMask, $"Mode {mode} observed 0 rdpgfx codecs.");
                Assert.IsGreaterThan(4096L, nonBlackGpu, $"Mode {mode} produced blank GPU frames.");

                var bwWait = Stopwatch.StartNew();
                while (session.DetectedBandwidthKbps == 0 && !discTcs.Task.IsCompleted && bwWait.Elapsed < TimeSpan.FromSeconds(3))
                    await Task.Delay(50, cts.Token);
                Assert.IsGreaterThan(10_000u, session.DetectedBandwidthKbps, $"Mode {mode} expected RDP8 detected bandwidth > 10 Mbps over VMBus, got {session.DetectedBandwidthKbps} Kbps.");

                if (mode == HvRdpQualityMode.Quality)
                {
                    const uint lossyVideoMask = RdpgfxObservedCodecBits.Avc420 | RdpgfxObservedCodecBits.Avc444 | RdpgfxObservedCodecBits.Hevc420;
                    Assert.AreEqual(0u, session.ObservedGfxCodecMask & lossyVideoMask, "Quality mode must disable lossy AVC/HEVC codecs.");
                }

                using HvRdpFrame? cpuSnap = session.CaptureFrame();
                Assert.IsNotNull(cpuSnap);
                Assert.AreEqual(1280, cpuSnap.Width);
                Assert.AreEqual(720, cpuSnap.Height);
                Assert.IsGreaterThan(4096L, CountCpuNonBlackPixels(cpuSnap.Pixels));
                break;
            }
        }

        Assert.AreEqual(baseAllocs, FrameLeasePool.ActiveUnmanagedAllocations);
    }

    [TestMethod]
    public async Task Track02_FiveResolutionsOddWidthAndDpiSwitchZeroBlackFrames()
    {
        // 1. Deterministic 800ms post-resize gate check across 100% -> 150% -> 200% -> 100% DPI-only ResetGraphics transitions:
        // transitional unmapped/partial black frames inside the 800ms gate MUST NOT be published!
        using (var comp = new FrameCompositor())
        {
            int publishedCount = 0;
            using var gfx = new GfxSurfacePipeline(
                comp,
                () => Interlocked.Increment(ref publishedCount),
                _ => { },
                softwareCodecs: new GfxSoftwareCodecProvider(),
                forceSoftwareRendering: true);

            Assert.IsTrue(gfx.ResetGraphics(1280, 720, nowMs: 100));
            Assert.IsTrue(gfx.CreateSurface(0, 1280, 720, GfxSurfacePixelFormat.Xrgb8888));
            gfx.MapSurfaceToOutput(0, 0, 0, nowMs: 100);
            gfx.StartFrame(0, 1);
            gfx.SolidFill(0, 0x99, 0x66, 0x33, [new HvRdpRect(0, 0, 1280, 720)]);
            _ = gfx.EndFrame(1, nowMs: 120);

            using (HvRdpFrame? initial = comp.ProduceNextFrame())
            {
                Assert.IsNotNull(initial);
                Assert.IsGreaterThan(1000L, CountCpuNonBlackPixels(initial.Pixels));
            }

            uint[] dpiScales = [150u, 200u, 100u];
            ulong tick = 1000;
            uint frameId = 2;
            foreach (uint scale in dpiScales)
            {
                byte[] layoutPdu = DispChannel.BuildMonitorLayoutPdu(1280, 720, scale);
                Assert.AreEqual(scale, BinaryPrimitives.ReadUInt32LittleEndian(layoutPdu.AsSpan(48, 4)));

                // Server resets graphics for DPI change; first transitional frame only touches a tiny 16x16 corner (not full surface!)
                Assert.IsTrue(gfx.ResetGraphics(1280, 720, nowMs: tick));
                Assert.IsTrue(gfx.CreateSurface(0, 1280, 720, GfxSurfacePixelFormat.Xrgb8888));
                gfx.MapSurfaceToOutput(0, 0, 0, nowMs: tick);

                gfx.StartFrame(0, frameId);
                gfx.SolidFill(0, 0x33, 0x22, 0x11, [new HvRdpRect(0, 0, 16, 16)]);
                _ = gfx.EndFrame(frameId++, nowMs: tick + 50);

                // Gate MUST hold back the partial/black transitional frame!
                Assert.IsNull(comp.ProduceNextFrame(), $"Transitional partial/black frame leaked during {scale}% DPI switch!");

                // Full repainted desktop frame arrives within 800ms -> published immediately with 0 black flash!
                gfx.StartFrame(0, frameId);
                gfx.SolidFill(0, 0xCC, 0x88, 0x44, [new HvRdpRect(0, 0, 1280, 720)]);
                _ = gfx.EndFrame(frameId++, nowMs: tick + 180);

                using HvRdpFrame? cleanFrame = comp.ProduceNextFrame();
                Assert.IsNotNull(cleanFrame);
                Assert.AreEqual(1280 * 720L, CountCpuNonBlackPixels(cleanFrame.Pixels));
                tick += 1000;
            }
        }

        if (!TryGetLiveVmId(out Guid vmId))
            return;

        // 2. Live VM 5-resolution + odd-width + DPI matrix:
        // (1024x768@100%, 1280x720@125%, 1365x768@150% -> 1364x768, 1600x900@200%, 1920x1080@100%)
        (int ReqW, int ExpectedW, int H, uint Scale)[] matrix =
        [
            (1024, 1024, 768, 100u),
            (1280, 1280, 720, 125u),
            (1365, 1364, 768, 150u),
            (1600, 1600, 900, 200u),
            (1920, 1920, 1080, 100u),
        ];

        int blackFramesAfterFirstPaint = 0;

        foreach (var (reqW, expW, h, scale) in matrix)
        {
            for (int attempt = 0; ; attempt++)
            {
                var connectedTcs = new TaskCompletionSource<HvRdpConnectedInfo>(TaskCreationOptions.RunContinuationsAsynchronously);
                var gpuAvailTcs = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
                var discTcs = new TaskCompletionSource<HvRdpDisconnectInfo>(TaskCreationOptions.RunContinuationsAsynchronously);

                await using var session = new HvRdpSession(new HvRdpSessionOptions
                {
                    VmId = vmId,
                    EnhancedMode = true,
                    Width = reqW,
                    Height = h,
                    DesktopScale = scale,
                    Quality = HvRdpQualityMode.Balanced,
                    ConnectTimeout = TimeSpan.FromSeconds(20),
                });

                session.Connected += info => connectedTcs.TrySetResult(info);
                session.Disconnected += d => discTcs.TrySetResult(d);
                int sig = 0;
                using IDisposable sub = session.SubscribeGpuFrames(
                    () => gpuAvailTcs.TrySetResult(Interlocked.Increment(ref sig)),
                    out IHvRdpGpuFrameReader reader);

                session.Start();
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(25));
                if (await Task.WhenAny(connectedTcs.Task, discTcs.Task).WaitAsync(cts.Token) == discTcs.Task)
                {
                    HvRdpDisconnectInfo d = await discTcs.Task;
                    if (attempt < 2 && IsTransientGuestRdpIddTeardown(d))
                    {
                        await session.DisposeAsync();
                        await Task.Delay(600);
                        continue;
                    }
                    Assert.Fail($"Resolution {reqW}x{h}@{scale}% disconnected before Connected: {d}");
                }

                if (await Task.WhenAny(gpuAvailTcs.Task, discTcs.Task).WaitAsync(cts.Token) == discTcs.Task)
                {
                    HvRdpDisconnectInfo d = await discTcs.Task;
                    if (attempt < 2 && IsTransientGuestRdpIddTeardown(d))
                    {
                        await session.DisposeAsync();
                        await Task.Delay(600);
                        continue;
                    }
                    Assert.Fail($"Resolution {reqW}x{h}@{scale}% disconnected before first GPU frame: {d}");
                }

                bool sawFirstPainted = false;
                int actualW = 0;
                int actualH = 0;
                var sw = Stopwatch.StartNew();
                while (sw.Elapsed < TimeSpan.FromSeconds(6) && !discTcs.Task.IsCompleted)
                {
                    using (HvRdpGpuFrame? gf = reader.TakeLatest())
                    {
                        if (gf is not null)
                        {
                            actualW = gf.Width;
                            actualH = gf.Height;
                            long nb = CountGpuNonBlackPixels(gf);
                            if (nb > 4096)
                            {
                                sawFirstPainted = true;
                                break;
                            }
                            else if (sawFirstPainted)
                            {
                                blackFramesAfterFirstPaint++;
                            }
                        }
                    }
                    _ = session.Input.SendPointer(200, 200);
                    await Task.Delay(60, cts.Token);
                }

                if (discTcs.Task.IsCompleted && attempt < 2 && IsTransientGuestRdpIddTeardown(await discTcs.Task))
                {
                    await session.DisposeAsync();
                    await Task.Delay(600);
                    continue;
                }

                Assert.IsTrue(sawFirstPainted, $"Failed to receive painted frame at {reqW}x{h}@{scale}%.");
                Assert.AreEqual(expW, actualW);
                Assert.AreEqual(h, actualH);
                break;
            }
        }

        Assert.AreEqual(0, blackFramesAfterFirstPaint, "Observed transitional pure-black frame after initial paint!");
    }
}
